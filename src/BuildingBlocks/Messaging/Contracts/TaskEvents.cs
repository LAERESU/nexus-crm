namespace NexUS.BuildingBlocks.Messaging.Contracts;

// Event Task Service (NX-033). Status memakai nama API huruf kecil (mis. in_progress), sama dengan response API.

public sealed record TaskStatusChanged(
    Guid EventId, DateTimeOffset OccurredAt, long TenantId, Guid TaskId, Guid ProjectId, string FromStatus, string ToStatus,
    Guid ChangedBy, DateTimeOffset ChangedAt) : IIntegrationEvent;

public sealed record TaskAssigned(
    Guid EventId, DateTimeOffset OccurredAt, long TenantId, Guid TaskId, Guid ProjectId, Guid UserId, Guid AssignedBy,
    DateTimeOffset AssignedAt) : IIntegrationEvent;

/// <remarks>Tanpa isi komentar; consumer membacanya lewat API bila perlu.</remarks>
public sealed record TaskCommented(
    Guid EventId, DateTimeOffset OccurredAt, long TenantId, Guid TaskId, Guid ProjectId, Guid CommentId, Guid AuthorId,
    DateTimeOffset PostedAt) : IIntegrationEvent;

public sealed record TaskCommentEdited(Guid EventId, DateTimeOffset OccurredAt, long TenantId, Guid CommentId, Guid EditedBy, DateTimeOffset EditedAt)
    : IIntegrationEvent;

public sealed record TaskCommentDeleted(Guid EventId, DateTimeOffset OccurredAt, long TenantId, Guid CommentId, Guid DeletedBy, DateTimeOffset DeletedAt)
    : IIntegrationEvent;

public sealed record TaskAttachmentAdded(
    Guid EventId, DateTimeOffset OccurredAt, long TenantId, Guid TaskId, Guid ProjectId, Guid AttachmentId, string FileName, long SizeBytes,
    Guid UploadedBy, DateTimeOffset UploadedAt) : IIntegrationEvent;

/// <param name="Action"><c>added</c>, <c>checked</c>, <c>unchecked</c>, <c>reordered</c>, atau <c>removed</c>.</param>
public sealed record TaskChecklistChanged(
    Guid EventId, DateTimeOffset OccurredAt, long TenantId, Guid TaskId, Guid ProjectId, Guid? ItemId, string Action, Guid ActorId,
    DateTimeOffset ChangedAt) : IIntegrationEvent;

public sealed record TaskUnassigned(
    Guid EventId, DateTimeOffset OccurredAt, long TenantId, Guid TaskId, Guid ProjectId, Guid UserId, Guid UnassignedBy,
    DateTimeOffset UnassignedAt) : IIntegrationEvent;
