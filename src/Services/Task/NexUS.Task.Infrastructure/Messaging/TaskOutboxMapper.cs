using NexUS.BuildingBlocks.Messaging;
using NexUS.BuildingBlocks.Messaging.Contracts;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.Infrastructure.Messaging;

/// <summary>
/// Kontrak event Task Service yang dipublikasikan (NX-033, NX-034). TaskCreated/Updated/Deleted belum punya kontrak (belum ada
/// consumer-nya) dan tetap tertunda di outbox, sama seperti event milestone di Project Service.
/// </summary>
public sealed class TaskOutboxMapper : OutboxEventMapper
{
    public TaskOutboxMapper()
    {
        Map<TaskStatusChangedDomainEvent>((e, id, at) => new TaskStatusChanged(
            id, at, e.TenantId, e.TaskId, e.ProjectId, e.FromStatus.ToLowerInvariant(), e.ToStatus.ToLowerInvariant(), e.ChangedBy, e.ChangedAt));
        Map<TaskAssignedDomainEvent>((e, id, at) =>
            new TaskAssigned(id, at, e.TenantId, e.TaskId, e.ProjectId, e.UserId, e.AssignedBy, e.AssignedAt));
        Map<TaskCommentedDomainEvent>((e, id, at) =>
            new TaskCommented(id, at, e.TenantId, e.TaskId, e.ProjectId, e.CommentId, e.AuthorId, e.PostedAt));
        Map<TaskCommentEditedDomainEvent>((e, id, at) => new TaskCommentEdited(id, at, e.TenantId, e.CommentId, e.EditedBy, e.EditedAt));
        Map<TaskCommentDeletedDomainEvent>((e, id, at) => new TaskCommentDeleted(id, at, e.TenantId, e.CommentId, e.DeletedBy, e.DeletedAt));
        Map<TaskAttachmentAddedDomainEvent>((e, id, at) => new TaskAttachmentAdded(
            id, at, e.TenantId, e.TaskId, e.ProjectId, e.AttachmentId, e.FileName, e.SizeBytes, e.UploadedBy, e.UploadedAt));
        Map<TaskChecklistChangedDomainEvent>((e, id, at) =>
            new TaskChecklistChanged(id, at, e.TenantId, e.TaskId, e.ProjectId, e.ItemId, e.Action, e.ActorId, e.ChangedAt));
        Map<TaskUnassignedDomainEvent>((e, id, at) =>
            new TaskUnassigned(id, at, e.TenantId, e.TaskId, e.ProjectId, e.UserId, e.UnassignedBy, e.UnassignedAt));
    }
}
