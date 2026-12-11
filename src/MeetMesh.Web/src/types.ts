export interface AuthUser {
  id: string;
  email: string;
  displayName: string;
  isAdmin: boolean;
}

export interface AuthState {
  authenticated: boolean;
  user?: AuthUser;
}

export interface MonitoredCalendarDto {
  id: string;
  googleCalendarId: string;
  summary: string;
  isPrimary: boolean;
  isEnabled: boolean;
  webhookChannelId: string | null;
  webhookExpiresAt: string | null;
}

export interface SubscribedCalendarDto {
  id: string;
  name: string;
  feedUrl: string;
  isEnabled: boolean;
  lastSyncedAt: string | null;
  lastEventCount: number;
  lastError: string | null;
  createdAt: string;
}

export interface CalendarConnectionSummary {
  isConnected: boolean;
  googleEmail: string | null;
  connectedAt: string | null;
  calendars: MonitoredCalendarDto[];
  subscriptions: SubscribedCalendarDto[];
}

export type PollProvider = 'LettuceMeet' | 'Datumprikker' | 'Timeful';
export type PollSyncStatus = 'Pending' | 'Syncing' | 'Synced' | 'Failed' | 'ActionRequired' | 'Archived';

export interface PollAttemptSummaryDto {
  id: string;
  startedAt: string;
  completedAt: string | null;
  status: PollSyncStatus;
  slotsEvaluated: number;
  slotsMarkedAvailable: number;
  slotsMarkedMaybe: number;
  errorCode: string;
  errorMessage: string | null;
}

export interface SyncedPollDto {
  id: string;
  provider: PollProvider;
  pollUrl: string;
  externalPollId: string;
  title: string | null;
  participantName: string;
  participantEmail: string | null;
  hasProviderToken: boolean;
  respectWorkingHours: boolean;
  markBufferOverlapAsMaybe: boolean;
  isEnabled: boolean;
  syncStatus: PollSyncStatus;
  lastErrorCode: string;
  lastErrorMessage: string | null;
  consecutiveFailures: number;
  latestCandidateEndAt: string | null;
  lastSyncedAt: string | null;
  createdAt: string;
  updatedAt: string;
  latestAttempt: PollAttemptSummaryDto | null;
}

export interface DailyWorkingWindow {
  dayOfWeek: 'Monday' | 'Tuesday' | 'Wednesday' | 'Thursday' | 'Friday' | 'Saturday' | 'Sunday';
  enabled: boolean;
  startTime: string;
  endTime: string;
}

export interface UserSettingsDto {
  timeZoneId: string;
  bufferBeforeMinutes: number;
  bufferAfterMinutes: number;
  weeklyWindows: DailyWorkingWindow[];
  failureWebhookUrl: string | null;
  updatedAt: string;
}
