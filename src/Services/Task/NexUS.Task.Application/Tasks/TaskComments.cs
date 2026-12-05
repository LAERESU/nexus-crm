using FluentValidation;
using MediatR;
using NexUS.BuildingBlocks.Common.Domain;
using NexUS.BuildingBlocks.Common.Exceptions;
using NexUS.BuildingBlocks.Common.Results;
using NexUS.Tasks.Application.Abstractions;
using NexUS.Tasks.Application.Common;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.Application.Tasks;

/// <param name="Body">Teks biasa; markup HTML sudah dibuang saat disimpan.</param>
/// <param name="CanEdit">User yang meminta adalah penulis dan masih dalam 15 menit sejak dikirim.</param>
/// <param name="RowVersion">Dikirim balik klien lewat header <c>If-Match</c> saat mengubah/menghapus.</param>
public sealed record TaskCommentDto(
    Guid Id, Guid TaskId, Guid AuthorId, string Body, DateTimeOffset PostedAt, DateTimeOffset? EditedAt, bool CanEdit, long RowVersion);

public interface ITaskCommentRepository
{
    /// <summary>Komentar aktif milik tugas <paramref name="taskPublicId"/>.</summary>
    Task<TaskComment?> FindAsync(Guid taskPublicId, Guid commentId, CancellationToken ct);

    Task AddAsync(TaskComment comment, CancellationToken ct);

    /// <summary>Komentar aktif tugas (ID internal), urut waktu kirim.</summary>
    Task<PagedResult<TaskComment>> ListAsync(long taskId, int page, int size, CancellationToken ct);
}

internal static class TaskCommentMapping
{
    public static TaskCommentDto ToDto(this TaskComment c, Guid taskPublicId, Guid currentUser, DateTimeOffset now) => new(
        c.PublicId, taskPublicId, c.AuthorId, c.Body, c.PostedAt, c.EditedAt,
        c.AuthorId == currentUser && now - c.PostedAt <= TaskComment.EditWindow, c.RowVersion);
}

public sealed record ListTaskCommentsQuery(Guid TaskId, int Page = 1, int Size = PagedResult<TaskCommentDto>.DefaultSize)
    : IRequest<PagedResult<TaskCommentDto>>;

public sealed class ListTaskCommentsQueryValidator : AbstractValidator<ListTaskCommentsQuery>
{
    public ListTaskCommentsQueryValidator()
    {
        RuleFor(x => x.Page).InclusiveBetween(1, 100_000);
        RuleFor(x => x.Size).InclusiveBetween(1, PagedResult<TaskCommentDto>.MaxSize);
    }
}

public sealed class ListTaskCommentsQueryHandler(
    ITaskRepository tasks, ITaskCommentRepository comments, TaskGuard guard, ICurrentUser currentUser, TimeProvider timeProvider)
    : IRequestHandler<ListTaskCommentsQuery, PagedResult<TaskCommentDto>>
{
    public async Task<PagedResult<TaskCommentDto>> Handle(ListTaskCommentsQuery request, CancellationToken ct)
    {
        var task = await tasks.FindAsync(request.TaskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanReadAsync(task.ProjectId, ct);

        var page = await comments.ListAsync(task.Id, request.Page, request.Size, ct);
        var now = timeProvider.GetUtcNow();
        return new PagedResult<TaskCommentDto>(
            page.Items.Select(c => c.ToDto(task.PublicId, currentUser.UserId, now)).ToList(), page.Page, page.Size, page.TotalCount);
    }
}

public sealed record GetTaskCommentQuery(Guid TaskId, Guid CommentId) : IRequest<TaskCommentDto>;

public sealed class GetTaskCommentQueryHandler(
    ITaskRepository tasks, ITaskCommentRepository comments, TaskGuard guard, ICurrentUser currentUser, TimeProvider timeProvider)
    : IRequestHandler<GetTaskCommentQuery, TaskCommentDto>
{
    public async Task<TaskCommentDto> Handle(GetTaskCommentQuery request, CancellationToken ct)
    {
        var task = await tasks.FindAsync(request.TaskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanReadAsync(task.ProjectId, ct);
        var comment = await comments.FindAsync(task.PublicId, request.CommentId, ct) ?? throw new NotFoundException("Komentar tidak ditemukan.");
        return comment.ToDto(task.PublicId, currentUser.UserId, timeProvider.GetUtcNow());
    }
}

public sealed record PostTaskCommentCommand(Guid TaskId, string Body) : IRequest<TaskCommentDto>;

public sealed class PostTaskCommentCommandValidator : AbstractValidator<PostTaskCommentCommand>
{
    public PostTaskCommentCommandValidator() => RuleFor(x => x.Body).NotEmpty().MaximumLength(TaskComment.BodyMaxLength * 2);
}

/// <summary>Anggota proyek yang bukan pengamat bisa berkomentar; proyek arsip tidak (422).</summary>
public sealed class PostTaskCommentCommandHandler(
    ITaskRepository tasks, ITaskCommentRepository comments, TaskGuard guard, IUnitOfWork unitOfWork, ICurrentUser currentUser,
    TimeProvider timeProvider)
    : IRequestHandler<PostTaskCommentCommand, TaskCommentDto>
{
    public async Task<TaskCommentDto> Handle(PostTaskCommentCommand request, CancellationToken ct)
    {
        var task = await tasks.FindAsync(request.TaskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanWriteAsync(task.ProjectId, TaskPermissions.Update, ct);

        var now = timeProvider.GetUtcNow();
        var comment = TaskComment.Post(task, currentUser.UserId, request.Body, now);
        await comments.AddAsync(comment, ct);
        await unitOfWork.SaveChangesAsync(ct); // juga event TaskCommented ke outbox
        return comment.ToDto(task.PublicId, currentUser.UserId, now);
    }
}

public sealed record EditTaskCommentCommand(Guid TaskId, Guid CommentId, string Body, long ExpectedRowVersion) : IRequest<TaskCommentDto>;

public sealed class EditTaskCommentCommandValidator : AbstractValidator<EditTaskCommentCommand>
{
    public EditTaskCommentCommandValidator()
    {
        RuleFor(x => x.Body).NotEmpty().MaximumLength(TaskComment.BodyMaxLength * 2);
        RuleFor(x => x.ExpectedRowVersion).GreaterThanOrEqualTo(0);
    }
}

/// <summary>Hanya penulis, dalam 15 menit sejak dikirim, dan selama ia masih bisa menulis di proyek itu.</summary>
public sealed class EditTaskCommentCommandHandler(
    ITaskRepository tasks, ITaskCommentRepository comments, TaskGuard guard, IUnitOfWork unitOfWork, ICurrentUser currentUser,
    TimeProvider timeProvider)
    : IRequestHandler<EditTaskCommentCommand, TaskCommentDto>
{
    public async Task<TaskCommentDto> Handle(EditTaskCommentCommand request, CancellationToken ct)
    {
        var task = await tasks.FindAsync(request.TaskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanWriteAsync(task.ProjectId, TaskPermissions.Update, ct);
        var comment = await comments.FindAsync(task.PublicId, request.CommentId, ct) ?? throw new NotFoundException("Komentar tidak ditemukan.");

        unitOfWork.ExpectRowVersion(comment, request.ExpectedRowVersion);
        var now = timeProvider.GetUtcNow();
        comment.Edit(currentUser.UserId, request.Body, now);
        await unitOfWork.SaveChangesAsync(ct);
        return comment.ToDto(task.PublicId, currentUser.UserId, now);
    }
}

public sealed record DeleteTaskCommentCommand(Guid TaskId, Guid CommentId, long ExpectedRowVersion) : IRequest;

public sealed class DeleteTaskCommentCommandHandler(
    ITaskRepository tasks, ITaskCommentRepository comments, TaskGuard guard, IUnitOfWork unitOfWork, ICurrentUser currentUser,
    TimeProvider timeProvider)
    : IRequestHandler<DeleteTaskCommentCommand>
{
    public async Task Handle(DeleteTaskCommentCommand request, CancellationToken ct)
    {
        var task = await tasks.FindAsync(request.TaskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanWriteAsync(task.ProjectId, TaskPermissions.Update, ct);
        var comment = await comments.FindAsync(task.PublicId, request.CommentId, ct) ?? throw new NotFoundException("Komentar tidak ditemukan.");

        unitOfWork.ExpectRowVersion(comment, request.ExpectedRowVersion);
        comment.Delete(currentUser.UserId, timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(ct);
    }
}
