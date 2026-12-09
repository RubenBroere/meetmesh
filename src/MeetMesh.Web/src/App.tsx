import { useCallback, useEffect, useState } from 'react';
import {
  Activity,
  Calendar,
  CalendarClock,
  Link2,
  LogIn,
  LogOut,
  Settings,
  Shield,
  Sparkles,
} from 'lucide-react';
import { api } from './api';
import { CalendarPanel } from './components/CalendarPanel';
import { FailureAlertsBanner } from './components/FailureAlertsBanner';
import { PollsPanel } from './components/PollsPanel';
import { SettingsPanel } from './components/SettingsPanel';
import type {
  AuthState,
  CalendarConnectionSummary,
  MockBusyEventDto,
  SyncedPollDto,
  UserSettingsDto,
} from './types';

type Tab = 'polls' | 'calendars' | 'settings';

export function App() {
  const [auth, setAuth] = useState<AuthState | null>(null);
  const [activeTab, setActiveTab] = useState<Tab>('polls');
  const [polls, setPolls] = useState<SyncedPollDto[]>([]);
  const [calendars, setCalendars] = useState<CalendarConnectionSummary | null>(null);
  const [settings, setSettings] = useState<UserSettingsDto | null>(null);
  const [mockEvents, setMockEvents] = useState<MockBusyEventDto[]>([]);
  const [retryingIds, setRetryingIds] = useState<Set<string>>(new Set());
  const [loadError, setLoadError] = useState<string | null>(null);

  const loadWorkspace = useCallback(async (isMock: boolean) => {
    try {
      const [pollsRes, calRes, settingsRes] = await Promise.all([
        api.getPolls(true),
        api.getCalendars(),
        api.getSettings(),
      ]);
      setPolls(pollsRes);
      setCalendars(calRes);
      setSettings(settingsRes);

      if (isMock) {
        const eventsRes = await api.getMockBusyEvents();
        setMockEvents(eventsRes);
      }
    } catch (err) {
      setLoadError(err instanceof Error ? err.message : 'Failed to load workspace data.');
    }
  }, []);

  useEffect(() => {
    let active = true;
    api
      .getMe()
      .then(async (state) => {
        if (!active) return;
        setAuth(state);
        if (state.authenticated) {
          await loadWorkspace(state.useMockProviders);
        }
      })
      .catch((err) => {
        if (!active) return;
        setLoadError(err instanceof Error ? err.message : 'Could not reach MeetMesh API.');
      });
    return () => {
      active = false;
    };
  }, [loadWorkspace]);

  // Auto-refresh while any poll is Pending or Syncing
  const hasInFlightPolls = polls.some(
    (p) => p.syncStatus === 'Pending' || p.syncStatus === 'Syncing',
  );

  useEffect(() => {
    if (!auth?.authenticated || !hasInFlightPolls) return;
    const timer = window.setInterval(() => {
      void loadWorkspace(auth.useMockProviders);
    }, 2500);
    return () => window.clearInterval(timer);
  }, [auth, hasInFlightPolls, loadWorkspace]);

  const handleRetrySync = async (pollId: string) => {
    setRetryingIds((prev) => new Set(prev).add(pollId));
    try {
      await api.retrySyncPoll(pollId);
      if (auth?.authenticated) {
        await loadWorkspace(auth.useMockProviders);
      }
    } finally {
      setRetryingIds((prev) => {
        const next = new Set(prev);
        next.delete(pollId);
        return next;
      });
    }
  };

  const handleLogout = async () => {
    await api.logout();
    window.location.href = '/';
  };

  if (loadError && !auth) {
    return (
      <div className="flex min-h-screen items-center justify-center p-6">
        <div className="max-w-md rounded-xl border border-rose-500/30 bg-slate-900 p-6 text-center">
          <h1 className="text-lg font-semibold text-white">MeetMesh Unavailable</h1>
          <p className="mt-2 text-sm text-rose-300">{loadError}</p>
        </div>
      </div>
    );
  }

  if (!auth) {
    return (
      <div className="flex min-h-screen items-center justify-center text-sm text-slate-400">
        Loading MeetMesh…
      </div>
    );
  }

  if (!auth.authenticated || !auth.user) {
    return (
      <div className="flex min-h-screen flex-col items-center justify-center bg-gradient-to-b from-slate-950 via-slate-900 to-slate-950 p-6">
        <div className="w-full max-w-md rounded-2xl border border-slate-800 bg-slate-900/80 p-8 shadow-2xl">
          <div className="mb-6 flex items-center gap-3">
            <div className="flex h-11 w-11 items-center justify-center rounded-xl bg-indigo-600/20 text-indigo-400 ring-1 ring-indigo-500/40">
              <CalendarClock className="h-6 w-6" />
            </div>
            <div>
              <h1 className="text-xl font-bold text-white">MeetMesh</h1>
              <p className="text-xs text-slate-400">Calendar & Poll Auto-Sync</p>
            </div>
          </div>

          <p className="text-sm leading-relaxed text-slate-300">
            Keep your <span className="font-medium text-white">LettuceMeet</span> and{' '}
            <span className="font-medium text-white">Datumprikker</span> availability mirrored with your Google Calendar automatically.
          </p>

          <a
            href="/api/auth/login"
            className="mt-6 flex w-full items-center justify-center gap-2 rounded-xl bg-indigo-600 px-4 py-3 text-sm font-semibold text-white transition hover:bg-indigo-500"
          >
            <LogIn className="h-4 w-4" />
            Sign in with Keycloak
          </a>

          {auth.useMockProviders && (
            <div className="mt-6 rounded-lg border border-amber-500/30 bg-amber-950/20 p-3.5 text-xs text-amber-200/90">
              <div className="font-semibold text-amber-300">Dev Mode Active (Mock Calendar & Polls)</div>
              <p className="mt-1 text-amber-200/80">
                Pre-seeded Keycloak users: <code className="text-white">alice / alice</code> (admin, Hangfire access) or{' '}
                <code className="text-white">bob / bob</code> (host user).
              </p>
            </div>
          )}
        </div>
      </div>
    );
  }

  return (
    <div className="min-h-screen bg-slate-950 text-slate-100">
      <header className="sticky top-0 z-20 border-b border-slate-800/80 bg-slate-950/90 backdrop-blur">
        <div className="mx-auto flex max-w-5xl items-center justify-between gap-4 px-4 py-3.5 sm:px-6">
          <div className="flex items-center gap-3">
            <div className="flex h-9 w-9 items-center justify-center rounded-lg bg-indigo-600/20 text-indigo-400 ring-1 ring-indigo-500/40">
              <CalendarClock className="h-5 w-5" />
            </div>
            <div>
              <div className="flex items-center gap-2">
                <span className="font-bold tracking-tight text-white">MeetMesh</span>
                {auth.useMockProviders && (
                  <span className="rounded bg-amber-500/20 px-1.5 py-0.5 text-[10px] font-semibold tracking-wider text-amber-300 uppercase">
                    Mock Mode
                  </span>
                )}
              </div>
              <p className="text-xs text-slate-400">{auth.user.email}</p>
            </div>
          </div>

          <div className="flex items-center gap-2">
            {auth.user.isAdmin && (
              <a
                href="/hangfire"
                target="_blank"
                rel="noreferrer"
                className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-900 px-3 py-1.5 text-xs font-medium text-slate-200 hover:bg-slate-800"
              >
                <Activity className="h-3.5 w-3.5 text-indigo-400" />
                Hangfire Queue
              </a>
            )}
            <span className="hidden items-center gap-1 rounded-lg bg-slate-900 px-2.5 py-1.5 text-xs text-slate-400 sm:inline-flex">
              <Shield className="h-3.5 w-3.5 text-emerald-400" />
              {auth.user.displayName}
            </span>
            <button
              type="button"
              onClick={handleLogout}
              className="inline-flex items-center gap-1 rounded-lg border border-slate-800 bg-slate-900 px-2.5 py-1.5 text-xs text-slate-300 hover:bg-slate-800 hover:text-white"
            >
              <LogOut className="h-3.5 w-3.5" />
              Sign out
            </button>
          </div>
        </div>
      </header>

      <main className="mx-auto max-w-5xl space-y-6 px-4 py-6 sm:px-6">
        <FailureAlertsBanner
          polls={polls}
          retryingIds={retryingIds}
          onRetry={handleRetrySync}
        />

        {calendars && !calendars.isConnected && (
          <div className="flex flex-col items-start justify-between gap-3 rounded-xl border border-indigo-500/30 bg-indigo-950/25 p-4 sm:flex-row sm:items-center">
            <div className="text-sm text-indigo-200">
              <strong className="text-white">Connect Google Calendar</strong> to enable automatic free/busy syncing for your LettuceMeet and Datumprikker polls.
            </div>
            <button
              type="button"
              onClick={() => setActiveTab('calendars')}
              className="shrink-0 rounded-lg bg-indigo-600 px-3.5 py-1.5 text-xs font-semibold text-white hover:bg-indigo-500"
            >
              Go to Calendars
            </button>
          </div>
        )}

        {/* Navigation Tabs */}
        <nav className="flex flex-wrap items-center justify-between gap-3 border-b border-slate-800 pb-3">
          <div className="flex flex-wrap gap-2">
            {(
              [
                ['polls', 'Synced Polls', Link2],
                ['calendars', 'Google Calendars', Calendar],
                ['settings', 'Working Hours & Alerts', Settings],
              ] as const
            ).map(([key, label, Icon]) => (
              <button
                key={key}
                type="button"
                onClick={() => setActiveTab(key)}
                className={`inline-flex items-center gap-2 rounded-lg px-3.5 py-2 text-sm font-medium transition ${
                  activeTab === key
                    ? 'bg-indigo-600 text-white shadow-sm'
                    : 'text-slate-400 hover:bg-slate-900 hover:text-slate-100'
                }`}
              >
                <Icon className="h-4 w-4" />
                {label}
              </button>
            ))}
          </div>

          <span className="inline-flex items-center gap-1.5 rounded-full border border-slate-800 bg-slate-900/70 px-3 py-1 text-xs text-slate-400">
            <Sparkles className="h-3.5 w-3.5 text-indigo-400" />
            Booking Links — Phase 3
          </span>
        </nav>

        {activeTab === 'polls' && (
          <PollsPanel
            polls={polls}
            defaultName={auth.user.displayName}
            defaultEmail={auth.user.email}
            useMockProviders={auth.useMockProviders}
            retryingIds={retryingIds}
            onRetry={handleRetrySync}
            onChanged={() => loadWorkspace(auth.useMockProviders)}
          />
        )}

        {activeTab === 'calendars' && (
          <CalendarPanel
            summary={calendars}
            useMockProviders={auth.useMockProviders}
            mockEvents={mockEvents}
            onChanged={() => loadWorkspace(auth.useMockProviders)}
          />
        )}

        {activeTab === 'settings' && settings && (
          <SettingsPanel
            settings={settings}
            onSaved={() => loadWorkspace(auth.useMockProviders)}
          />
        )}
      </main>
    </div>
  );
}
