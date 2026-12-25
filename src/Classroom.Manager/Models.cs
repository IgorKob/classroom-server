namespace Classroom.Manager;

public sealed record UserRecord(
    string Id, string Username, string DisplayName, string Role, string Status, string PasswordHash,
    long CreatedAt, long UpdatedAt, long? LastLoginAt, long? DeletedAt, int Version);

public sealed record StudentRecord(
    string Id, string Username, string DisplayName, string Status, string PasswordHash,
    long CreatedAt, long UpdatedAt, long? LastLoginAt, string? CreatedBy, long? DeletedAt, int Version);

public sealed record StudentSessionRecord(
    string Id, string StudentId, string TokenHash, long CreatedAt, long ExpiresAt, long LastSeenAt,
    long? RevokedAt, string? Ip, string? ClientVersion);

public sealed record SessionRecord(
    string Id, string UserId, string TokenHash, string? RefreshHash, long CreatedAt, long ExpiresAt,
    long? RevokedAt, long LastSeenAt, string? Ip, string? ClientVersion);

public sealed record WorkstationRecord(
    string Id, string Name, string DisplayName, string? ClassroomId, string RegistrationStatus,
    string AdminStatus, string? TokenHash, string RegistrationMethod, string? ClientVersion,
    string? OsInfo, string? IpAddress, long RegisteredAt, long? LastSeenAt, string LastAvailability,
    long CreatedAt, long UpdatedAt, long? DeletedAt, int Version);

public sealed record WorkstationModuleRecord(
    string WorkstationId, string Module, string Version, string CapabilitiesJson, long ReportedAt);

public sealed record RegistrationKeyRecord(
    string Id, string KeyHash, string ClassroomId, string CreatedBy, long ExpiresAt, int MaxUses,
    int Uses, long? RevokedAt, long CreatedAt);

public sealed record ClassroomRecord(
    string Id, string Name, string Number, double Width, double Height, string LayoutJson,
    long CreatedAt, long UpdatedAt, long? DeletedAt, int Version);

public sealed record LeaseRecord(
    string ClassroomId, string HolderId, long AcquiredAt, long RenewedAt, long ExpiresAt);

public sealed class BatchRecord
{
    public required string Id { get; set; }
    public required string InitiatorId { get; set; }
    public string Kind { get; set; } = "command";
    public required string IdempotencyKey { get; set; }
    public required string Mode { get; set; }
    public long CreatedAt { get; set; }
    public long ExpiresAt { get; set; }
    public long? CompletedAt { get; set; }
    public string Status { get; set; } = "queued";
    public string TargetJson { get; set; } = "{}";
    public int Version { get; set; } = 1;
}

public sealed class CommandRecord
{
    public required string Id { get; set; }
    public required string BatchId { get; set; }
    public required string WorkstationId { get; set; }
    public required string Module { get; set; }
    public required string Action { get; set; }
    public string ParametersJson { get; set; } = "{}";
    public required string Mode { get; set; }
    public string Status { get; set; } = "queued";
    public long IssuedAt { get; set; }
    public long ExpiresAt { get; set; }
    public long? DeliveredAt { get; set; }
    public long? AcknowledgedAt { get; set; }
    public long? StartedAt { get; set; }
    public long? CompletedAt { get; set; }
    public int Progress { get; set; }
    public string? ResultJson { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? RetryOf { get; set; }
    public int Attempt { get; set; } = 1;
    public long UpdatedAt { get; set; }
    public bool CancelRequested { get; set; }
}

public sealed record PolicyRecord(
    string Id, string Type, string Name, string Description, string AuthorId, int CurrentRevision,
    long CreatedAt, long UpdatedAt, long? DeletedAt, int Version);

public sealed record PolicyRevisionRecord(
    string Id, string PolicyId, int Revision, int SchemaVersion, string ParametersJson,
    string Sha256, string CreatedBy, long CreatedAt);

public sealed record PolicyAssignmentRecord(
    string Id, string PolicyId, string TargetType, string TargetId, int Priority, long? ValidFrom,
    long? ExpiresAt, string CreatedBy, long CreatedAt, long? RevokedAt);

public sealed record PolicyStateRecord(
    string WorkstationId, string PolicyType, string DesiredJson, string DesiredHash,
    string? ReportedJson, string? ReportedHash, string Status, string? Error,
    long DesiredAt, long? ReportedAt);

public sealed record PolicyCandidate(
    string PolicyId, string PolicyType, string TargetType, string TargetId, int Priority,
    long? ValidFrom, long? ExpiresAt, string ParametersJson, string ParametersHash, long PolicyUpdatedAt);

public sealed class FileTransferRecord
{
    public required string Id { get; set; }
    public string? BatchId { get; set; }
    public required string SenderWorkstationId { get; set; }
    public required string RecipientWorkstationId { get; set; }
    public required string SourcePath { get; set; }
    public required string TargetPath { get; set; }
    public required string FileName { get; set; }
    public long SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public required string Transport { get; set; }
    public string Status { get; set; } = "awaiting_upload";
    public long ExpiresAt { get; set; }
    public string? StorageKey { get; set; }
    public long BytesDone { get; set; }
    public string? Error { get; set; }
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
}

public sealed record EventRecord(
    long Id, string Type, long At, string? WorkstationId, string? ClassroomId, string Severity, string PayloadJson);

public sealed record AuditRecord(
    long Id, long At, string ActorType, string? ActorId, string? ActorRole, string Action,
    string? TargetType, string? TargetId, string? ClassroomId, string Result, string? Error,
    string? CorrelationId, string? Ip, string DetailsJson);

public sealed record InventoryRecord(
    string WorkstationId, long ReceivedAt, string Sha256, string HardwareJson, string SoftwareJson);

public sealed record HelpRequestRecord(
    string Id, string WorkstationId, string? ClassroomId, string Message, string Status,
    long CreatedAt, long UpdatedAt, string? AcceptedBy, long? AcceptedAt, long? CompletedAt);

public sealed record RetentionCounts(
    int PolicyRevisions, int CommandBatches, int Commands, int Events, int Diagnostics, int Audit, int FileTransfers);

public sealed class DeliveryRecord
{
    public required string Id { get; set; }
    public required string InitiatorId { get; set; }
    public required string IdempotencyKey { get; set; }
    public string Text { get; set; } = "";
    public string? FileName { get; set; }
    public long SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? StorageKey { get; set; }
    public string State { get; set; } = "draft";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public long ExpiresAt { get; set; }
    public string? RetryOf { get; set; }
}

public sealed record DeliveryTargetRecord(
    string DeliveryId, string WorkstationId, string Status, string? Error, long? DeliveredAt, long UpdatedAt,
    long BytesDone = 0);

public sealed record StaffTransferRecord(
    string Id, string SenderUserId, string RecipientUserId, string Comment, string FileName, long SizeBytes,
    string? Sha256, string StorageKey, string State, long CreatedAt, long ExpiresAt, long? DownloadedAt);
