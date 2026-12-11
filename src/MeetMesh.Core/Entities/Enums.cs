namespace MeetMesh.Core.Entities;

public enum BookingStatus
{
    Confirmed = 0,
    Cancelled = 1
}

public enum PollProvider
{
    LettuceMeet = 0,
    Datumprikker = 1,
    Timeful = 2
}

public enum PollSyncStatus
{
    Pending = 0,
    Syncing = 1,
    Synced = 2,
    Failed = 3,
    ActionRequired = 4,
    Archived = 5
}

public enum PollSyncErrorCode
{
    None = 0,
    CalendarNotConnected = 1,
    CalendarAuthFailed = 2,
    PollNotFound = 3,
    SchemaChanged = 4,
    SelectorMismatch = 5,
    AntiBotChallenge = 6,
    AuthRequired = 7,
    RateLimited = 8,
    NetworkError = 9,
    UnexpectedError = 10
}

public enum SlotEvaluationStatus
{
    Available = 0,
    BufferConflict = 1,
    BusyConflict = 2,
    OutsideWorkingHours = 3
}
