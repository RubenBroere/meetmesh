import { useState } from 'react';
import { Calendar, CheckCircle2, Plus, Radio, RefreshCw, Trash2, Unplug, Zap } from 'lucide-react';
import { api } from '../api';
import type { CalendarConnectionSummary, MockBusyEventDto } from '../types';

interface Props {
  summary: CalendarConnectionSummary | null;
  useMockProviders: boolean;
  mockEvents: MockBusyEventDto[];
  onChanged: () => Promise<void>;
}

export function CalendarPanel({ summary, useMockProviders, mockEvents, onChanged }: Props) {
  const [selectedIds, setSelectedIds] = useState<string[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  // Dev busy event form state
  const tomorrow = new Date(Date.now() + 86_400_000).toISOString().slice(0, 10);
  const [eventTitle, setEventTitle] = useState('Client Call');
  const [eventCalendarId, setEventCalendarId] = useState('primary');
  const [eventStart, setEventStart] = useState(`${tomorrow}T14:00:00Z`);
  const [eventEnd, setEventEnd] = useState(`${tomorrow}T15:00:00Z`);

  const effectiveSelected =
    selectedIds ?? summary?.calendars.filter((c) => c.isEnabled).map((c) => c.googleCalendarId) ?? [];

  const toggleCalendar = (calId: string) => {
    const set = new Set(effectiveSelected);
    if (set.has(calId)) set.delete(calId);
    else set.add(calId);
    setSelectedIds(Array.from(set));
  };

  const handleConnect = async () => {
    setError(null);
    setMessage(null);
    if (!useMockProviders) {
      window.location.href = '/api/calendars/connect';
      return;
    }

    setBusy(true);
    try {
      await api.connectMockCalendar();
      setSelectedIds(null);
      await onChanged();
      setMessage('Connected mock Google Calendar with sample calendars and push watch channels.');
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Failed to connect calendar.');
    } finally {
      setBusy(false);
    }
  };

  const handleSaveSelection = async () => {
    setBusy(true);
    setError(null);
    setMessage(null);
    try {
      await api.updateCalendarSelection(effectiveSelected);
      setSelectedIds(null);
      await onChanged();
      setMessage('Monitored calendars saved and active polls queued for re-sync.');
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Failed to update calendars.');
    } finally {
      setBusy(false);
    }
  };

  const handleRenewWatches = async () => {
    setBusy(true);
    setError(null);
    setMessage(null);
    try {
      const res = await api.renewWatches();
      await onChanged();
      setMessage(`Renewed ${res.renewed} Google Calendar push watch channel(s).`);
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Failed to renew watches.');
    } finally {
      setBusy(false);
    }
  };

  const handleDisconnect = async () => {
    setBusy(true);
    setError(null);
    setMessage(null);
    try {
      await api.disconnectCalendar();
      setSelectedIds(null);
      await onChanged();
      setMessage('Google Calendar disconnected.');
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Failed to disconnect.');
    } finally {
      setBusy(false);
    }
  };

  const handleAddMockEvent = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    setMessage(null);
    try {
      await api.createMockBusyEvent({
        calendarId: eventCalendarId,
        title: eventTitle,
        startIso: eventStart,
        endIso: eventEnd,
      });
      await onChanged();
      setMessage('Mock busy event added. Click "Simulate Calendar Webhook" to trigger auto-sync.');
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to add busy event.');
    } finally {
      setBusy(false);
    }
  };

  const handleDeleteMockEvent = async (id: string) => {
    setBusy(true);
    try {
      await api.deleteMockBusyEvent(id);
      await onChanged();
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to delete busy event.');
    } finally {
      setBusy(false);
    }
  };

  const handleSimulateWebhook = async () => {
    setBusy(true);
    setError(null);
    setMessage(null);
    try {
      const res = await api.simulateCalendarWebhook();
      await onChanged();
      setMessage(`Simulated Google push notification — enqueued ${res.triggeredPolls} active poll(s).`);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to simulate webhook.');
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="space-y-6">
      <section className="rounded-xl border border-slate-800 bg-slate-900/70 p-6">
        <div className="flex flex-col gap-4 sm:flex-row sm:items-center sm:justify-between">
          <div>
            <h2 className="flex items-center gap-2 text-lg font-semibold text-white">
              <Calendar className="h-5 w-5 text-indigo-400" />
              Google Calendar Connection
            </h2>
            <p className="mt-1 text-sm text-slate-400">
              Select which Google Calendars count toward busy conflicts. Enabled calendars receive push watches for instant poll re-syncs.
            </p>
          </div>

          {!summary?.isConnected ? (
            <button
              type="button"
              disabled={busy}
              onClick={handleConnect}
              className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2.5 text-sm font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
            >
              <Calendar className="h-4 w-4" />
              {useMockProviders ? 'Connect Mock Google Calendar' : 'Connect Google Calendar'}
            </button>
          ) : (
            <div className="flex flex-wrap gap-2">
              <button
                type="button"
                disabled={busy}
                onClick={handleRenewWatches}
                className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800 px-3 py-2 text-sm text-slate-200 hover:bg-slate-700 disabled:opacity-50"
              >
                <RefreshCw className="h-4 w-4" />
                Renew Watches
              </button>
              <button
                type="button"
                disabled={busy}
                onClick={handleDisconnect}
                className="inline-flex items-center gap-1.5 rounded-lg border border-rose-500/30 bg-rose-950/30 px-3 py-2 text-sm text-rose-300 hover:bg-rose-900/40 disabled:opacity-50"
              >
                <Unplug className="h-4 w-4" />
                Disconnect
              </button>
            </div>
          )}
        </div>

        {message && (
          <div className="mt-4 rounded-lg border border-emerald-500/30 bg-emerald-950/30 px-3.5 py-2.5 text-sm text-emerald-300">
            {message}
          </div>
        )}
        {error && (
          <div className="mt-4 rounded-lg border border-rose-500/30 bg-rose-950/30 px-3.5 py-2.5 text-sm text-rose-300">
            {error}
          </div>
        )}

        {summary?.isConnected && (
          <div className="mt-6 space-y-4">
            <div className="flex items-center gap-2 text-sm text-emerald-300">
              <CheckCircle2 className="h-4 w-4" />
              Connected as <span className="font-medium text-white">{summary.googleEmail}</span>
            </div>

            <div className="divide-y divide-slate-800 rounded-lg border border-slate-800 bg-slate-950/50">
              {summary.calendars.map((cal) => {
                const checked = effectiveSelected.includes(cal.googleCalendarId);
                return (
                  <label
                    key={cal.id}
                    className="flex cursor-pointer items-center justify-between gap-4 px-4 py-3 hover:bg-slate-900/50"
                  >
                    <div className="flex items-center gap-3">
                      <input
                        type="checkbox"
                        checked={checked}
                        onChange={() => toggleCalendar(cal.googleCalendarId)}
                        className="h-4 w-4 rounded border-slate-600 bg-slate-800 text-indigo-500 focus:ring-indigo-500"
                      />
                      <div>
                        <div className="flex items-center gap-2 text-sm font-medium text-slate-100">
                          {cal.summary}
                          {cal.isPrimary && (
                            <span className="rounded bg-indigo-500/20 px-1.5 py-0.5 text-[11px] font-medium text-indigo-300">
                              Primary
                            </span>
                          )}
                        </div>
                        <div className="font-mono text-xs text-slate-500">{cal.googleCalendarId}</div>
                      </div>
                    </div>

                    <div className="text-right text-xs">
                      {cal.webhookChannelId ? (
                        <span className="inline-flex items-center gap-1 text-emerald-400">
                          <Radio className="h-3.5 w-3.5" />
                          Watch active
                          {cal.webhookExpiresAt
                            ? ` (exp ${new Date(cal.webhookExpiresAt).toLocaleDateString()})`
                            : ''}
                        </span>
                      ) : (
                        <span className="text-slate-500">No push watch</span>
                      )}
                    </div>
                  </label>
                );
              })}
            </div>

            <div className="flex justify-end">
              <button
                type="button"
                disabled={busy}
                onClick={handleSaveSelection}
                className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-500 disabled:opacity-50"
              >
                Save Calendar Selection
              </button>
            </div>
          </div>
        )}
      </section>

      {useMockProviders && summary?.isConnected && (
        <section className="rounded-xl border border-amber-500/30 bg-amber-950/15 p-6">
          <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
            <div>
              <h3 className="flex items-center gap-2 text-base font-semibold text-amber-200">
                <Zap className="h-4 w-4 text-amber-400" />
                Dev Mode: Mock Calendar Busy Events & Webhook Simulator
              </h3>
              <p className="mt-1 text-xs text-amber-200/70">
                Add or remove busy blocks on your mock calendars, then trigger a simulated Google Calendar push notification.
              </p>
            </div>
            <button
              type="button"
              disabled={busy}
              onClick={handleSimulateWebhook}
              className="inline-flex items-center gap-1.5 rounded-lg bg-amber-500 px-3.5 py-2 text-sm font-semibold text-slate-950 hover:bg-amber-400 disabled:opacity-50"
            >
              <Zap className="h-4 w-4" />
              Simulate Calendar Webhook
            </button>
          </div>

          <form onSubmit={handleAddMockEvent} className="mt-4 grid gap-3 sm:grid-cols-4">
            <input
              type="text"
              value={eventTitle}
              onChange={(e) => setEventTitle(e.target.value)}
              placeholder="Event title"
              className="rounded-lg border border-slate-700 bg-slate-900 px-3 py-2 text-sm text-white"
              required
            />
            <select
              value={eventCalendarId}
              onChange={(e) => setEventCalendarId(e.target.value)}
              className="rounded-lg border border-slate-700 bg-slate-900 px-3 py-2 text-sm text-white"
            >
              {summary.calendars.map((c) => (
                <option key={c.googleCalendarId} value={c.googleCalendarId}>
                  {c.summary}
                </option>
              ))}
            </select>
            <input
              type="text"
              value={eventStart}
              onChange={(e) => setEventStart(e.target.value)}
              placeholder="Start ISO UTC"
              className="rounded-lg border border-slate-700 bg-slate-900 px-3 py-2 font-mono text-xs text-white"
              required
            />
            <div className="flex gap-2">
              <input
                type="text"
                value={eventEnd}
                onChange={(e) => setEventEnd(e.target.value)}
                placeholder="End ISO UTC"
                className="w-full rounded-lg border border-slate-700 bg-slate-900 px-3 py-2 font-mono text-xs text-white"
                required
              />
              <button
                type="submit"
                disabled={busy}
                className="inline-flex shrink-0 items-center rounded-lg bg-slate-800 px-3 py-2 text-sm text-white hover:bg-slate-700"
                title="Add busy block"
              >
                <Plus className="h-4 w-4" />
              </button>
            </div>
          </form>

          {mockEvents.length > 0 && (
            <ul className="mt-4 divide-y divide-slate-800/80 rounded-lg border border-slate-800 bg-slate-950/60">
              {mockEvents.map((ev) => (
                <li key={ev.id} className="flex items-center justify-between px-3.5 py-2.5 text-sm">
                  <div>
                    <span className="font-medium text-slate-100">{ev.title}</span>
                    <span className="ml-2 rounded bg-slate-800 px-1.5 py-0.5 font-mono text-[11px] text-slate-400">
                      {ev.calendarId}
                    </span>
                    <div className="font-mono text-xs text-slate-400">
                      {ev.start} → {ev.end}
                    </div>
                  </div>
                  <button
                    type="button"
                    onClick={() => handleDeleteMockEvent(ev.id)}
                    className="rounded p-1.5 text-slate-400 hover:bg-rose-950/50 hover:text-rose-300"
                    title="Delete busy event"
                  >
                    <Trash2 className="h-4 w-4" />
                  </button>
                </li>
              ))}
            </ul>
          )}
        </section>
      )}
    </div>
  );
}
