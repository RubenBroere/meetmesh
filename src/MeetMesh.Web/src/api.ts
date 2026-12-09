import type {
  AuthState,
  CalendarConnectionSummary,
  MockBusyEventDto,
  MonitoredCalendarDto,
  PollAttemptSummaryDto,
  SyncedPollDto,
  UserSettingsDto,
} from './types';

async function request<T>(url: string, init?: RequestInit): Promise<T> {
  const response = await fetch(url, {
    credentials: 'include',
    headers: {
      'Content-Type': 'application/json',
      ...(init?.headers ?? {}),
    },
    ...init,
  });

  if (response.status === 204) {
    return undefined as T;
  }

  const contentType = response.headers.get('content-type') ?? '';
  const body = contentType.includes('application/json')
    ? await response.json()
    : await response.text();

  if (!response.ok) {
    const message =
      typeof body === 'object' && body !== null && 'error' in body
        ? String((body as { error: unknown }).error)
        : typeof body === 'string' && body.length > 0
          ? body
          : `Request failed with HTTP ${response.status}`;
    throw new Error(message);
  }

  return body as T;
}

export const api = {
  getMe: () => request<AuthState>('/api/auth/me'),
  logout: () => request<{ signedOut?: boolean }>('/api/auth/logout', { method: 'POST' }),

  getCalendars: () => request<CalendarConnectionSummary>('/api/calendars'),
  connectMockCalendar: () => request<{ connected: boolean }>('/api/calendars/connect', { method: 'POST' }),
  refreshCalendars: () => request<MonitoredCalendarDto[]>('/api/calendars/refresh', { method: 'POST' }),
  updateCalendarSelection: (enabledCalendarIds: string[]) =>
    request<MonitoredCalendarDto[]>('/api/calendars/selection', {
      method: 'PUT',
      body: JSON.stringify({ enabledCalendarIds }),
    }),
  renewWatches: () => request<{ renewed: number }>('/api/calendars/watch/renew', { method: 'POST' }),
  disconnectCalendar: () => request<void>('/api/calendars/disconnect', { method: 'DELETE' }),

  getPolls: (includeArchived = true) =>
    request<SyncedPollDto[]>(`/api/polls?includeArchived=${includeArchived}`),
  createPoll: (payload: {
    pollUrl: string;
    participantName?: string;
    participantEmail?: string;
    respectWorkingHours: boolean;
    markBufferOverlapAsMaybe: boolean;
    providerToken?: string;
  }) =>
    request<SyncedPollDto>('/api/polls', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  updatePoll: (
    id: string,
    payload: {
      participantName?: string;
      participantEmail?: string;
      respectWorkingHours?: boolean;
      markBufferOverlapAsMaybe?: boolean;
      isEnabled?: boolean;
      providerToken?: string;
    },
  ) =>
    request<SyncedPollDto>(`/api/polls/${id}`, {
      method: 'PATCH',
      body: JSON.stringify(payload),
    }),
  retrySyncPoll: (id: string) =>
    request<{ pollId: string; jobId: string; status: string }>(`/api/polls/${id}/sync`, {
      method: 'POST',
    }),
  getPollAttempts: (id: string) => request<PollAttemptSummaryDto[]>(`/api/polls/${id}/attempts`),
  deletePoll: (id: string) => request<void>(`/api/polls/${id}`, { method: 'DELETE' }),

  getSettings: () => request<UserSettingsDto>('/api/settings'),
  updateSettings: (payload: Omit<UserSettingsDto, 'updatedAt'>) =>
    request<UserSettingsDto & { resyncedPolls: number }>('/api/settings', {
      method: 'PUT',
      body: JSON.stringify(payload),
    }),
  testWebhook: (webhookUrl?: string) =>
    request<{ success: boolean; message: string }>('/api/settings/webhook/test', {
      method: 'POST',
      body: JSON.stringify({ webhookUrl }),
    }),

  // Dev/mock endpoints
  getMockBusyEvents: () => request<MockBusyEventDto[]>('/api/dev/busy-events'),
  createMockBusyEvent: (payload: {
    calendarId: string;
    title: string;
    startIso: string;
    endIso: string;
  }) =>
    request<MockBusyEventDto>('/api/dev/busy-events', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  deleteMockBusyEvent: (id: string) => request<void>(`/api/dev/busy-events/${id}`, { method: 'DELETE' }),
  simulateCalendarWebhook: () =>
    request<{ triggeredPolls: number }>('/api/dev/webhooks/simulate', { method: 'POST' }),
};
