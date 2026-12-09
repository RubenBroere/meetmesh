using MeetMesh.Core.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace MeetMesh.SyncWorker.Connectors;

public interface IPlaywrightBrowserPool : IAsyncDisposable
{
    Task<TResult> ExecuteInIsolatedContextAsync<TResult>(
        Func<IBrowserContext, Task<TResult>> action,
        CancellationToken ct = default);
}

public sealed class PlaywrightBrowserPool : IPlaywrightBrowserPool
{
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ILogger<PlaywrightBrowserPool> _logger;

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool _disposed;

    public PlaywrightBrowserPool(
        IOptions<MeetMeshOptions> options,
        ILogger<PlaywrightBrowserPool> logger)
    {
        _logger = logger;
        var maxConcurrent = Math.Clamp(options.Value.MaxConcurrentBrowserJobs, 1, 8);
        _concurrencyGate = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    public async Task<TResult> ExecuteInIsolatedContextAsync<TResult>(
        Func<IBrowserContext, Task<TResult>> action,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _concurrencyGate.WaitAsync(ct);
        try
        {
            var browser = await EnsureBrowserAsync(ct);
            await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                Locale = "nl-NL",
                ViewportSize = new ViewportSize { Width = 1280, Height = 900 },
                UserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36"
            });

            context.SetDefaultTimeout(20_000);
            context.SetDefaultNavigationTimeout(30_000);

            return await action(context);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private async Task<IBrowser> EnsureBrowserAsync(CancellationToken ct)
    {
        if (_browser is { IsConnected: true })
        {
            return _browser;
        }

        await _initLock.WaitAsync(ct);
        try
        {
            if (_browser is { IsConnected: true })
            {
                return _browser;
            }

            if (_browser is not null)
            {
                await _browser.DisposeAsync();
                _browser = null;
            }

            _playwright ??= await Playwright.CreateAsync();
            _logger.LogInformation("Launching headless Chromium instance for MeetMesh Playwright pool...");
            _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Args =
                [
                    "--no-sandbox",
                    "--disable-setuid-sandbox",
                    "--disable-dev-shm-usage",
                    "--disable-gpu"
                ]
            });

            return _browser;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        if (_browser is not null)
        {
            await _browser.DisposeAsync();
            _browser = null;
        }

        _playwright?.Dispose();
        _playwright = null;
        _concurrencyGate.Dispose();
        _initLock.Dispose();
    }
}
