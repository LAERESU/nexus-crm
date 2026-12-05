using Microsoft.EntityFrameworkCore;
using NexUS.BuildingBlocks.Common.Results;
using NexUS.Tasks.Application.Tasks;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.Infrastructure.Persistence;

public sealed class TaskCommentRepository(TaskDbContext db) : ITaskCommentRepository
{
    public Task<TaskComment?> FindAsync(Guid taskPublicId, Guid commentId, CancellationToken ct) =>
        db.TaskComments.FirstOrDefaultAsync(
            c => c.PublicId == commentId && db.Tasks.Any(t => t.Id == c.TaskId && t.PublicId == taskPublicId), ct);

    public async Task AddAsync(TaskComment comment, CancellationToken ct) => await db.TaskComments.AddAsync(comment, ct);

    public async Task<PagedResult<TaskComment>> ListAsync(long taskId, int page, int size, CancellationToken ct)
    {
        var query = db.TaskComments.AsNoTracking().Where(c => c.TaskId == taskId);
        var total = await query.LongCountAsync(ct);
        var items = await query.OrderBy(c => c.PostedAt).ThenBy(c => c.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return new PagedResult<TaskComment>(items, page, size, total);
    }
}
