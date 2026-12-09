using System.Globalization;
using System.Text.RegularExpressions;
using MeetMesh.Core.Availability;
using MeetMesh.Core.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using NodaTime;

namespace MeetMesh.SyncWorker.Connectors;

public sealed partial class DatumprikkerConnector(
    IPlaywrightBrowserPool browserPool,
    IAvailabilityEngine availabilityEngine,
    NodaTime.IClock clock,
    ILogger<DatumprikkerConnector> logger) : IPollConnector
{
    private static readonly string[] AntiBotIndicators =
    [
        "iframe[src*='turnstile']",
        "iframe[src*='recaptcha']",
        "iframe[src*='hcaptcha']",
        "#challenge-running",
        ".cf-browser-verification",
        "[data-sitekey]"
    ];

    private static readonly string[] ClosedPollIndicators =
    [
        "text=/definitieve datum|afspraak is gepland|poll is closed|final date|evenement is afgelopen/i"
    ];

    private static readonly string[] CandidateOptionSelectors =
    [
        "[data-testid='date-option']",
        "[data-option-date]",
        ".date-option",
        ".dp-option-row",
        "tr[data-date]",
        "[role='group'][aria-label*='20']"
    ];

    public PollProvider Provider => PollProvider.Datumprikker;

    public async Task<PollSyncResult> SyncAsync(PollSyncContext context, CancellationToken ct = default)
    {
        try
        {
            return await browserPool.ExecuteInIsolatedContextAsync(
                browserContext => ExecuteSyncInContextAsync(browserContext, context, ct),
                ct);
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "Playwright timed out syncing Datumprikker poll {PollId}", context.Poll.Id);
            return PollSyncResult.Failure(
                PollSyncErrorCode.NetworkError,
                $"Timed out loading Datumprikker page: {ex.Message}",
                transient: true);
        }
        catch (PlaywrightException ex)
        {
            logger.LogError(ex, "Playwright error syncing Datumprikker poll {PollId}", context.Poll.Id);
            return PollSyncResult.Failure(
                PollSyncErrorCode.SelectorMismatch,
                $"Playwright automation error on Datumprikker: {ex.Message}",
                transient: false);
        }
    }

    private async Task<PollSyncResult> ExecuteSyncInContextAsync(
        IBrowserContext browserContext,
        PollSyncContext context,
        CancellationToken ct)
    {
        var page = await browserContext.NewPageAsync();
        var response = await page.GotoAsync(context.Poll.PollUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle
        });

        if (response is null)
        {
            return PollSyncResult.Failure(
                PollSyncErrorCode.NetworkError,
                "Datumprikker returned no HTTP response.",
                transient: true);
        }

        if (response.Status == 404)
        {
            return PollSyncResult.Failure(
                PollSyncErrorCode.PollNotFound,
                "Datumprikker poll returned HTTP 404 (not found).");
        }

        if (response.Status == 429)
        {
            return PollSyncResult.Failure(
                PollSyncErrorCode.RateLimited,
                "Datumprikker rate-limited the request (HTTP 429).",
                transient: true);
        }

        // Detect CAPTCHA / anti-bot / login gate — never attempt to bypass
        foreach (var indicator in AntiBotIndicators)
        {
            if (await page.Locator(indicator).CountAsync() > 0)
            {
                return PollSyncResult.ActionRequired(
                    PollSyncErrorCode.AntiBotChallenge,
                    "Datumprikker presented a CAPTCHA or bot-verification gate. Please update this poll manually or retry later.");
            }
        }

        var pageTitle = await page.TitleAsync();

        // Check if poll is already finalized/closed
        foreach (var closedSelector in ClosedPollIndicators)
        {
            if (await page.Locator(closedSelector).CountAsync() > 0)
            {
                return PollSyncResult.Archived(pageTitle, reason: "Datumprikker poll has been finalized or closed.");
            }
        }

        // Locate candidate date/time nodes
        ILocator? optionNodes = null;
        var count = 0;
        foreach (var selector in CandidateOptionSelectors)
        {
            var locator = page.Locator(selector);
            count = await locator.CountAsync();
            if (count > 0)
            {
                optionNodes = locator;
                break;
            }
        }

        if (optionNodes is null || count == 0)
        {
            return PollSyncResult.Failure(
                PollSyncErrorCode.SelectorMismatch,
                "Could not locate candidate date/time options on Datumprikker. Datumprikker may have updated its DOM layout or requires participant sign-in.");
        }

        var hostZone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(context.Settings.TimeZoneId)
            ?? DateTimeZoneProviders.Tzdb.GetZoneOrNull("Europe/Amsterdam")
            ?? DateTimeZone.Utc;

        var parsedNodes = new List<(int Index, Interval Slot)>();
        for (var i = 0; i < count; i++)
        {
            var node = optionNodes.Nth(i);
            var rawDateAttr = await node.GetAttributeAsync("data-option-date")
                ?? await node.GetAttributeAsync("data-date");
            var text = (await node.InnerTextAsync()).Trim();

            if (TryParseCandidateInterval(rawDateAttr, text, hostZone, out var interval))
            {
                parsedNodes.Add((i, interval));
            }
        }

        if (parsedNodes.Count == 0)
        {
            return PollSyncResult.Failure(
                PollSyncErrorCode.SelectorMismatch,
                $"Found {count} Datumprikker option node(s), but could not parse date/time values from their DOM attributes or text.");
        }

        var latestEnd = parsedNodes.Max(n => n.Slot.End);
        if (latestEnd <= clock.GetCurrentInstant())
        {
            return PollSyncResult.Archived(pageTitle, latestEnd, "All Datumprikker candidate dates are in the past.");
        }

        var window = new Interval(
            parsedNodes.Min(n => n.Slot.Start) - Duration.FromHours(1),
            latestEnd + Duration.FromHours(1));

        var busyIntervals = await context.FetchBusyIntervalsAsync(window, ct);
        var evaluations = availabilityEngine.EvaluateCandidateSlots(
            parsedNodes.Select(n => n.Slot).ToList(),
            busyIntervals,
            context.Settings,
            context.Poll.RespectWorkingHours);

        var availableCount = 0;
        var maybeCount = 0;

        for (var i = 0; i < parsedNodes.Count; i++)
        {
            var node = optionNodes.Nth(parsedNodes[i].Index);
            var eval = evaluations[i].Status;

            var targetChoice = eval switch
            {
                SlotEvaluationStatus.Available => DatumprikkerChoice.Yes,
                SlotEvaluationStatus.BufferConflict when context.Poll.MarkBufferOverlapAsMaybe => DatumprikkerChoice.Maybe,
                _ => DatumprikkerChoice.No
            };

            if (targetChoice == DatumprikkerChoice.Yes) availableCount++;
            else if (targetChoice == DatumprikkerChoice.Maybe) maybeCount++;

            var clicked = await SelectOptionChoiceAsync(node, targetChoice);
            if (!clicked)
            {
                return PollSyncResult.Failure(
                    PollSyncErrorCode.SelectorMismatch,
                    $"Failed to select '{targetChoice}' control for Datumprikker option #{i + 1}. DOM selectors may have changed.");
            }
        }

        // Fill participant name if an input is present and empty
        var nameInput = page.Locator("input[name*='name' i], input[placeholder*='naam' i], input[placeholder*='name' i]").First;
        if (await nameInput.CountAsync() > 0 && await nameInput.IsVisibleAsync())
        {
            var currentVal = await nameInput.InputValueAsync();
            if (string.IsNullOrWhiteSpace(currentVal))
            {
                await nameInput.FillAsync(context.Poll.ParticipantName);
            }
        }

        var submitButton = page.Locator("button[type='submit'], button:has-text('Opslaan'), button:has-text('Versturen'), button:has-text('Save'), button:has-text('Submit')").First;
        if (await submitButton.CountAsync() == 0)
        {
            return PollSyncResult.Failure(
                PollSyncErrorCode.SelectorMismatch,
                "Could not find the Datumprikker submit/save button after selecting availability.");
        }

        await submitButton.ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        return PollSyncResult.Success(
            evaluated: evaluations.Count,
            available: availableCount,
            maybe: maybeCount,
            title: pageTitle,
            latestEnd: latestEnd);
    }

    private static async Task<bool> SelectOptionChoiceAsync(ILocator optionNode, DatumprikkerChoice choice)
    {
        var selector = choice switch
        {
            DatumprikkerChoice.Yes => "button[data-choice='yes'], input[value='yes'], button[aria-label*='Beschikbaar' i], button[aria-label*='Available' i], button:has-text('Ja'), button:has-text('Yes')",
            DatumprikkerChoice.Maybe => "button[data-choice='maybe'], input[value='maybe'], button[aria-label*='Indien nodig' i], button[aria-label*='Maybe' i], button:has-text('Indien nodig'), button:has-text('Maybe')",
            _ => "button[data-choice='no'], input[value='no'], button[aria-label*='Niet beschikbaar' i], button[aria-label*='Unavailable' i], button:has-text('Nee'), button:has-text('No')"
        };

        var target = optionNode.Locator(selector).First;
        if (await target.CountAsync() == 0)
        {
            return false;
        }

        await target.ClickAsync();
        return true;
    }

    internal static bool TryParseCandidateInterval(
        string? rawDateAttr,
        string innerText,
        DateTimeZone zone,
        out Interval interval)
    {
        interval = default;
        var source = $"{rawDateAttr} {innerText}".Trim();

        // ISO date yyyy-MM-dd
        var dateMatch = IsoDateRegex().Match(source);
        if (!dateMatch.Success || !DateOnly.TryParseExact(dateMatch.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return false;
        }

        var localDate = new LocalDate(dateOnly.Year, dateOnly.Month, dateOnly.Day);
        var timeRangeMatch = TimeRangeRegex().Match(source);

        LocalTime startTime;
        LocalTime endTime;
        if (timeRangeMatch.Success)
        {
            startTime = new LocalTime(int.Parse(timeRangeMatch.Groups[1].Value), int.Parse(timeRangeMatch.Groups[2].Value));
            endTime = new LocalTime(int.Parse(timeRangeMatch.Groups[3].Value), int.Parse(timeRangeMatch.Groups[4].Value));
            if (endTime <= startTime)
            {
                endTime = startTime.PlusHours(1);
            }
        }
        else
        {
            // Whole-day option: evaluate 09:00–17:00 local window
            startTime = new LocalTime(9, 0);
            endTime = new LocalTime(17, 0);
        }

        var startInstant = zone.AtLeniently(localDate + startTime).ToInstant();
        var endInstant = zone.AtLeniently(localDate + endTime).ToInstant();
        interval = new Interval(startInstant, endInstant);
        return true;
    }

    [GeneratedRegex(@"\b(\d{4}-\d{2}-\d{2})\b")]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"\b([01]?\d|2[0-3]):([0-5]\d)\s*[-–]\s*([01]?\d|2[0-3]):([0-5]\d)\b")]
    private static partial Regex TimeRangeRegex();

    private enum DatumprikkerChoice
    {
        Yes,
        Maybe,
        No
    }
}
