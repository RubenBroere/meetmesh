using NodaTime;

namespace MeetMesh.Core.Entities;

public sealed class SyncedPoll
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public PollProvider Provider { get; set; }
    public required string PollUrl { get; set; }
    public required string ExternalPollId { get; set; }
    public string? Title { get; set; }
    public required string ParticipantName { get; set; }
    public string? ParticipantEmail { get; set; }
    public string? ExternalResponseId { get; set; }
    public string? EncryptedProviderToken { get; set; }

    public bool RespectWorkingHours { get; set; } = true;
    public bool MarkBufferOverlapAsMaybe { get; set; } = false;
    public bool IsEnabled { get; set; } = true;

    public PollSyncStatus SyncStatus { get; set; } = PollSyncStatus.Pending;
    public PollSyncErrorCode LastErrorCode { get; set; } = PollSyncErrorCode.None;
    public string? LastErrorMessage { get; set; }
    public int ConsecutiveFailures { get; set; }
    public Instant? LatestCandidateEndAt { get; set; }
    public Instant? LastSyncedAt { get; set; }
    public Instant CreatedAt { get; set; }
    public Instant UpdatedAt { get; set; }

    public User User { get; set; } = null!;
    public ICollection<PollSyncAttempt> Attempts { get; set; } = [];
}

public sealed class PollSyncAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SyncedPollId { get; set; }
    public Instant StartedAt { get; set; }
    public Instant? CompletedAt { get; set; }
    public PollSyncStatus Status { get; set; }
    public int SlotsEvaluated { get; set; }
    public int SlotsMarkedAvailable { get; set; }
    public int SlotsMarkedMaybe { get; set; }
    public PollSyncErrorCode ErrorCode { get; set; } = PollSyncErrorCode.None;
    public string? ErrorMessage { get; set; }

    public SyncedPoll SyncedPoll { get; set; } = null!;
}
