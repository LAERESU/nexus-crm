using Microsoft.EntityFrameworkCore;
using NexUS.BuildingBlocks.Common.Results;
using NexUS.Tasks.Application.Attachments;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.Infrastructure.Persistence;

public sealed class TaskAttachmentRepository(TaskDbContext db) : ITaskAttachmentRepository
{
    public Task<TaskAttachment?> FindAsync(Guid taskPublicId, Guid attachmentId, CancellationToken ct) =>
        db.TaskAttachments.AsNoTracking().FirstOrDefaultAsync(
            a => a.PublicId == attachmentId && db.Tasks.Any(t => t.Id == a.TaskId && t.PublicId == taskPublicId), ct);

    public async Task AddAsync(TaskAttachment attachment, CancellationToken ct) => await db.TaskAttachments.AddAsync(attachment, ct);

    public async Task<PagedResult<TaskAttachment>> ListAsync(long taskId, int page, int size, CancellationToken ct)
    {
        var query = db.TaskAttachments.AsNoTracking().Where(a => a.TaskId == taskId);
        var total = await query.LongCountAsync(ct);
        var items = await query.OrderBy(a => a.UploadedAt).ThenBy(a => a.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return new PagedResult<TaskAttachment>(items, page, size, total);
    }
}
