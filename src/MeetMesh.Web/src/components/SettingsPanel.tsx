import { useState } from 'react';
import { Bell, Clock, Globe, Save, Send } from 'lucide-react';
import { api } from '../api';
import type { DailyWorkingWindow, UserSettingsDto } from '../types';

interface Props {
  settings: UserSettingsDto;
  onSaved: () => Promise<void>;
}

const COMMON_TIMEZONES = [
  'UTC',
  'Europe/Amsterdam',
  'Europe/London',
  'Europe/Berlin',
  'Europe/Paris',
  'America/New_York',
  'America/Chicago',
  'America/Denver',
  'America/Los_Angeles',
  'Asia/Tokyo',
  'Australia/Sydney',
];

export function SettingsPanel({ settings, onSaved }: Props) {
  const [timeZoneId, setTimeZoneId] = useState(settings.timeZoneId);
  const [bufferBefore, setBufferBefore] = useState(settings.bufferBeforeMinutes);
  const [bufferAfter, setBufferAfter] = useState(settings.bufferAfterMinutes);
  const [windows, setWindows] = useState<DailyWorkingWindow[]>(settings.weeklyWindows);
  const [webhookUrl, setWebhookUrl] = useState(settings.failureWebhookUrl ?? '');

  const [saving, setSaving] = useState(false);
  const [testing, setTesting] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  const browserTz = Intl.DateTimeFormat().resolvedOptions().timeZone;
  const tzOptions = Array.from(new Set([timeZoneId, browserTz, ...COMMON_TIMEZONES].filter(Boolean)));

  const updateWindow = (idx: number, patch: Partial<DailyWorkingWindow>) => {
    setWindows((prev) => prev.map((w, i) => (i === idx ? { ...w, ...patch } : w)));
  };

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault();
    setSaving(true);
    setError(null);
    setMessage(null);
    try {
      const res = await api.updateSettings({
        timeZoneId,
        bufferBeforeMinutes: bufferBefore,
        bufferAfterMinutes: bufferAfter,
        weeklyWindows: windows,
        failureWebhookUrl: webhookUrl.trim() || null,
      });
      await onSaved();
      setMessage(
        `Settings saved.${res.resyncedPolls > 0 ? ` Queued ${res.resyncedPolls} active poll(s) for re-sync.` : ''}`,
      );
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to save settings.');
    } finally {
      setSaving(false);
    }
  };

  const handleTestWebhook = async () => {
    setTesting(true);
    setError(null);
    setMessage(null);
    try {
      const res = await api.testWebhook(webhookUrl.trim() || undefined);
      setMessage(res.message);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Webhook test failed.');
    } finally {
      setTesting(false);
    }
  };

  return (
    <form onSubmit={handleSave} className="space-y-6">
      <section className="rounded-xl border border-slate-800 bg-slate-900/70 p-6">
        <h2 className="flex items-center gap-2 text-lg font-semibold text-white">
          <Clock className="h-5 w-5 text-indigo-400" />
          Working Hours & Buffer Times
        </h2>
        <p className="mt-1 text-sm text-slate-400">
          Used by the NodaTime availability engine to expand calendar busy blocks and filter candidate slots on polls with working hours enabled.
        </p>

        <div className="mt-5 grid gap-4 sm:grid-cols-3">
          <div>
            <label className="mb-1 flex items-center gap-1.5 text-xs font-medium text-slate-300">
              <Globe className="h-3.5 w-3.5" /> Timezone (IANA)
            </label>
            <select
              value={timeZoneId}
              onChange={(e) => setTimeZoneId(e.target.value)}
              className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-sm text-white"
            >
              {tzOptions.map((tz) => (
                <option key={tz} value={tz}>
                  {tz}
                </option>
              ))}
            </select>
          </div>

          <div>
            <label className="mb-1 block text-xs font-medium text-slate-300">Buffer Before (min)</label>
            <input
              type="number"
              min={0}
              max={180}
              value={bufferBefore}
              onChange={(e) => setBufferBefore(Number(e.target.value))}
              className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-sm text-white"
            />
          </div>

          <div>
            <label className="mb-1 block text-xs font-medium text-slate-300">Buffer After (min)</label>
            <input
              type="number"
              min={0}
              max={180}
              value={bufferAfter}
              onChange={(e) => setBufferAfter(Number(e.target.value))}
              className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-sm text-white"
            />
          </div>
        </div>

        <div className="mt-5 divide-y divide-slate-800 rounded-lg border border-slate-800 bg-slate-950/50">
          {windows.map((win, idx) => (
            <div
              key={win.dayOfWeek}
              className="flex flex-wrap items-center justify-between gap-3 px-4 py-2.5"
            >
              <label className="flex w-36 cursor-pointer items-center gap-2.5 text-sm font-medium text-slate-200">
                <input
                  type="checkbox"
                  checked={win.enabled}
                  onChange={(e) => updateWindow(idx, { enabled: e.target.checked })}
                  className="h-4 w-4 rounded border-slate-600 bg-slate-800 text-indigo-500"
                />
                {win.dayOfWeek}
              </label>

              <div className="flex items-center gap-2">
                <input
                  type="time"
                  value={win.startTime}
                  disabled={!win.enabled}
                  onChange={(e) => updateWindow(idx, { startTime: e.target.value })}
                  className="rounded-lg border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-sm text-white disabled:opacity-40"
                />
                <span className="text-slate-500">to</span>
                <input
                  type="time"
                  value={win.endTime}
                  disabled={!win.enabled}
                  onChange={(e) => updateWindow(idx, { endTime: e.target.value })}
                  className="rounded-lg border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-sm text-white disabled:opacity-40"
                />
              </div>
            </div>
          ))}
        </div>
      </section>

      <section className="rounded-xl border border-slate-800 bg-slate-900/70 p-6">
        <h2 className="flex items-center gap-2 text-lg font-semibold text-white">
          <Bell className="h-5 w-5 text-indigo-400" />
          Failure Alert Webhook <span className="text-xs font-normal text-slate-500">(optional)</span>
        </h2>
        <p className="mt-1 text-sm text-slate-400">
          Receive a JSON alert whenever a poll sync fails or requires manual action (compatible with Discord, Slack, ntfy, or custom webhooks).
        </p>

        <div className="mt-4 flex flex-col gap-3 sm:flex-row">
          <input
            type="url"
            value={webhookUrl}
            onChange={(e) => setWebhookUrl(e.target.value)}
            placeholder="https://ntfy.sh/my-meetmesh-alerts or Discord/Slack webhook URL"
            className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3.5 py-2 text-sm text-white placeholder-slate-500 focus:border-indigo-500 focus:outline-none"
          />
          <button
            type="button"
            disabled={testing || !webhookUrl.trim()}
            onClick={handleTestWebhook}
            className="inline-flex shrink-0 items-center justify-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800 px-3.5 py-2 text-sm font-medium text-slate-200 hover:bg-slate-700 disabled:opacity-40"
          >
            <Send className="h-4 w-4" />
            {testing ? 'Sending…' : 'Send Test Alert'}
          </button>
        </div>
      </section>

      {message && (
        <div className="rounded-lg border border-emerald-500/30 bg-emerald-950/30 px-4 py-2.5 text-sm text-emerald-300">
          {message}
        </div>
      )}
      {error && (
        <div className="rounded-lg border border-rose-500/30 bg-rose-950/30 px-4 py-2.5 text-sm text-rose-300">
          {error}
        </div>
      )}

      <div className="flex justify-end">
        <button
          type="submit"
          disabled={saving}
          className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-5 py-2.5 text-sm font-medium text-white hover:bg-indigo-500 disabled:opacity-50"
        >
          <Save className="h-4 w-4" />
          {saving ? 'Saving…' : 'Save Settings'}
        </button>
      </div>
    </form>
  );
}
