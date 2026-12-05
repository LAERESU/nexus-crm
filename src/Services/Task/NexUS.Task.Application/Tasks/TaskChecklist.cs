using FluentValidation;
using MediatR;
using NexUS.BuildingBlocks.Common.Domain;
using NexUS.BuildingBlocks.Common.Exceptions;
using NexUS.BuildingBlocks.Common.Results;
using NexUS.Tasks.Application.Abstractions;
using NexUS.Tasks.Application.Common;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.Application.Tasks;

/// <param name="SortOrder">Posisi 1..n; urutan bertahan karena disimpan di database.</param>
/// <param name="TaskRowVersion">Versi tugas setelah perubahan (setiap perubahan checklist menaikkan versi tugas).</param>
public sealed record ChecklistItemDto(
    Guid Id, string Text, int SortOrder, bool IsDone, Guid? DoneBy, DateTimeOffset? DoneAt, Guid? SopStepId, long TaskRowVersion);

internal static class ChecklistMapping
{
    public static ChecklistItemDto ToDto(this TaskChecklistItem i, TaskItem task) =>
        new(i.PublicId, i.Text, i.SortOrder, i.IsDone, i.DoneBy, i.DoneAt, i.SopStepId, task.RowVersion);

    /// <summary>Checklist dibatasi 100 item, jadi selalu dikembalikan utuh dalam satu halaman.</summary>
    public static PagedResult<ChecklistItemDto> ToPage(this TaskItem task)
    {
        var items = task.Checklist.Select(i => i.ToDto(task)).ToList();
        return new PagedResult<ChecklistItemDto>(items, 1, TaskItem.MaxChecklistItems, items.Count);
    }
}

/// <summary>Memuat tugas beserta checklist dan memastikan hak akses.</summary>
public sealed class ChecklistLoader(ITaskRepository tasks, TaskGuard guard)
{
    public async Task<TaskItem> ForReadAsync(Guid taskId, CancellationToken ct)
    {
        var task = await tasks.FindWithChecklistAsync(taskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanReadAsync(task.ProjectId, ct);
        return task;
    }

    public async Task<TaskItem> ForWriteAsync(Guid taskId, CancellationToken ct)
    {
        var task = await tasks.FindWithChecklistAsync(taskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanWriteAsync(task.ProjectId, TaskPermissions.Update, ct);
        return task;
    }
}

public sealed record GetChecklistQuery(Guid TaskId) : IRequest<PagedResult<ChecklistItemDto>>;

public sealed class GetChecklistQueryHandler(ChecklistLoader loader) : IRequestHandler<GetChecklistQuery, PagedResult<ChecklistItemDto>>
{
    public async Task<PagedResult<ChecklistItemDto>> Handle(GetChecklistQuery request, CancellationToken ct) =>
        (await loader.ForReadAsync(request.TaskId, ct)).ToPage();
}

public sealed record AddChecklistItemCommand(Guid TaskId, string Text) : IRequest<ChecklistItemDto>;

public sealed class AddChecklistItemCommandValidator : AbstractValidator<AddChecklistItemCommand>
{
    public AddChecklistItemCommandValidator() => RuleFor(x => x.Text).NotEmpty().MaximumLength(TaskChecklistItem.TextMaxLength);
}

public sealed class AddChecklistItemCommandHandler(ChecklistLoader loader, IUnitOfWork unitOfWork) : IRequestHandler<AddChecklistItemCommand, ChecklistItemDto>
{
    public async Task<ChecklistItemDto> Handle(AddChecklistItemCommand request, CancellationToken ct)
    {
        var task = await loader.ForWriteAsync(request.TaskId, ct);
        var item = task.AddChecklistItem(request.Text);
        await unitOfWork.SaveChangesAsync(ct);
        return item.ToDto(task);
    }
}

public sealed record SetChecklistItemDoneCommand(Guid TaskId, Guid ItemId, bool? IsDone) : IRequest<ChecklistItemDto>;

public sealed class SetChecklistItemDoneCommandValidator : AbstractValidator<SetChecklistItemDoneCommand>
{
    public SetChecklistItemDoneCommandValidator() => RuleFor(x => x.IsDone).NotNull().WithMessage("Field isDone wajib dikirim.");
}

public sealed class SetChecklistItemDoneCommandHandler(ChecklistLoader loader, IUnitOfWork unitOfWork, ICurrentUser currentUser, TimeProvider timeProvider)
    : IRequestHandler<SetChecklistItemDoneCommand, ChecklistItemDto>
{
    public async Task<ChecklistItemDto> Handle(SetChecklistItemDoneCommand request, CancellationToken ct)
    {
        var task = await loader.ForWriteAsync(request.TaskId, ct);
        var item = task.SetChecklistItemDone(request.ItemId, request.IsDone!.Value, currentUser.UserId, timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(ct);
        return item.ToDto(task);
    }
}

/// <param name="ItemIds">Semua item aktif dalam urutan baru.</param>
public sealed record ReorderChecklistCommand(Guid TaskId, IReadOnlyList<Guid>? ItemIds) : IRequest<PagedResult<ChecklistItemDto>>;

public sealed class ReorderChecklistCommandValidator : AbstractValidator<ReorderChecklistCommand>
{
    public ReorderChecklistCommandValidator() =>
        RuleFor(x => x.ItemIds).Cascade(CascadeMode.Stop).NotNull().WithMessage("Field itemIds wajib dikirim.")
            .Must(ids => ids!.Count <= TaskItem.MaxChecklistItems).WithMessage($"Checklist maksimal {TaskItem.MaxChecklistItems} item.");
}

public sealed class ReorderChecklistCommandHandler(ChecklistLoader loader, IUnitOfWork unitOfWork)
    : IRequestHandler<ReorderChecklistCommand, PagedResult<ChecklistItemDto>>
{
    public async Task<PagedResult<ChecklistItemDto>> Handle(ReorderChecklistCommand request, CancellationToken ct)
    {
        var task = await loader.ForWriteAsync(request.TaskId, ct);
        task.ReorderChecklist(request.ItemIds!);
        await unitOfWork.SaveChangesAsync(ct);
        return task.ToPage();
    }
}

public sealed record RemoveChecklistItemCommand(Guid TaskId, Guid ItemId) : IRequest;

public sealed class RemoveChecklistItemCommandHandler(ChecklistLoader loader, IUnitOfWork unitOfWork) : IRequestHandler<RemoveChecklistItemCommand>
{
    public async Task Handle(RemoveChecklistItemCommand request, CancellationToken ct)
    {
        var task = await loader.ForWriteAsync(request.TaskId, ct);
        task.RemoveChecklistItem(request.ItemId);
        await unitOfWork.SaveChangesAsync(ct);
    }
}
