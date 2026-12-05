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

/// <summary>Hasil perintah checklist beserta versi tugas terbaru (dikirim sebagai ETag).</summary>
public sealed record ChecklistResult<T>(T Value, long TaskRowVersion);

internal static class ChecklistMapping
{
    public static ChecklistItemDto ToDto(this TaskChecklistItem i, TaskItem task) =>
        new(i.PublicId, i.Text, i.SortOrder, i.IsDone, i.DoneBy, i.DoneAt, i.SopStepId, task.RowVersion);

    public static PagedResult<ChecklistItemDto> ToPage(this TaskItem task, int page, int size)
    {
        var all = task.Checklist;
        var items = all.Skip((page - 1) * size).Take(size).Select(i => i.ToDto(task)).ToList();
        return new PagedResult<ChecklistItemDto>(items, page, size, all.Count);
    }
}

/// <summary>Memuat tugas beserta checklist, memastikan hak akses, dan versi tugas bila klien mengirim <c>If-Match</c>.</summary>
public sealed class ChecklistLoader(ITaskRepository tasks, TaskGuard guard, IUnitOfWork unitOfWork)
{
    public async Task<TaskItem> ForReadAsync(Guid taskId, CancellationToken ct)
    {
        var task = await tasks.FindWithChecklistAsync(taskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanReadAsync(task.ProjectId, ct);
        return task;
    }

    /// <param name="expectedTaskRowVersion">Versi tugas yang dilihat klien; berbeda → 409.</param>
    public async Task<TaskItem> ForWriteAsync(Guid taskId, long? expectedTaskRowVersion, CancellationToken ct)
    {
        var task = await tasks.FindWithChecklistAsync(taskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanWriteAsync(task.ProjectId, TaskPermissions.Update, ct);
        if (expectedTaskRowVersion is { } expected) unitOfWork.ExpectRowVersion(task, expected);
        return task;
    }
}

internal static class ChecklistRules
{
    /// <summary>Panjang dihitung setelah sanitasi, sama seperti di Domain, agar teks yang terlalu panjang selalu 400.</summary>
    public static IRuleBuilderOptions<T, string> ValidChecklistText<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().Must(text => TaskComment.Sanitize(text).Replace('\n', ' ').Trim().Length <= TaskChecklistItem.TextMaxLength)
            .WithMessage($"Teks item checklist maksimal {TaskChecklistItem.TextMaxLength} karakter.");
}

public sealed record GetChecklistQuery(Guid TaskId, int Page = 1, int Size = PagedResult<ChecklistItemDto>.MaxSize)
    : IRequest<ChecklistResult<PagedResult<ChecklistItemDto>>>;

public sealed class GetChecklistQueryValidator : AbstractValidator<GetChecklistQuery>
{
    public GetChecklistQueryValidator()
    {
        RuleFor(x => x.Page).InclusiveBetween(1, 100_000);
        RuleFor(x => x.Size).InclusiveBetween(1, PagedResult<ChecklistItemDto>.MaxSize);
    }
}

public sealed class GetChecklistQueryHandler(ChecklistLoader loader)
    : IRequestHandler<GetChecklistQuery, ChecklistResult<PagedResult<ChecklistItemDto>>>
{
    public async Task<ChecklistResult<PagedResult<ChecklistItemDto>>> Handle(GetChecklistQuery request, CancellationToken ct)
    {
        var task = await loader.ForReadAsync(request.TaskId, ct);
        return new(task.ToPage(request.Page, request.Size), task.RowVersion);
    }
}

public sealed record AddChecklistItemCommand(Guid TaskId, string Text, long? ExpectedTaskRowVersion) : IRequest<ChecklistResult<ChecklistItemDto>>;

public sealed class AddChecklistItemCommandValidator : AbstractValidator<AddChecklistItemCommand>
{
    public AddChecklistItemCommandValidator() => RuleFor(x => x.Text).ValidChecklistText();
}

public sealed class AddChecklistItemCommandHandler(ChecklistLoader loader, IUnitOfWork unitOfWork, ICurrentUser currentUser, TimeProvider timeProvider)
    : IRequestHandler<AddChecklistItemCommand, ChecklistResult<ChecklistItemDto>>
{
    public async Task<ChecklistResult<ChecklistItemDto>> Handle(AddChecklistItemCommand request, CancellationToken ct)
    {
        var task = await loader.ForWriteAsync(request.TaskId, request.ExpectedTaskRowVersion, ct);
        var item = task.AddChecklistItem(request.Text, currentUser.UserId, timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(ct);
        return new(item.ToDto(task), task.RowVersion);
    }
}

public sealed record SetChecklistItemDoneCommand(Guid TaskId, Guid ItemId, bool? IsDone, long? ExpectedTaskRowVersion)
    : IRequest<ChecklistResult<ChecklistItemDto>>;

public sealed class SetChecklistItemDoneCommandValidator : AbstractValidator<SetChecklistItemDoneCommand>
{
    public SetChecklistItemDoneCommandValidator() => RuleFor(x => x.IsDone).NotNull().WithMessage("Field isDone wajib dikirim.");
}

public sealed class SetChecklistItemDoneCommandHandler(ChecklistLoader loader, IUnitOfWork unitOfWork, ICurrentUser currentUser, TimeProvider timeProvider)
    : IRequestHandler<SetChecklistItemDoneCommand, ChecklistResult<ChecklistItemDto>>
{
    public async Task<ChecklistResult<ChecklistItemDto>> Handle(SetChecklistItemDoneCommand request, CancellationToken ct)
    {
        var task = await loader.ForWriteAsync(request.TaskId, request.ExpectedTaskRowVersion, ct);
        var item = task.SetChecklistItemDone(request.ItemId, request.IsDone!.Value, currentUser.UserId, timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(ct);
        return new(item.ToDto(task), task.RowVersion);
    }
}

/// <param name="ItemIds">Semua item aktif dalam urutan baru.</param>
/// <param name="ExpectedTaskRowVersion">Wajib: urutan dari tampilan basi tidak boleh menimpa urutan orang lain.</param>
public sealed record ReorderChecklistCommand(Guid TaskId, IReadOnlyList<Guid>? ItemIds, long ExpectedTaskRowVersion)
    : IRequest<ChecklistResult<PagedResult<ChecklistItemDto>>>;

public sealed class ReorderChecklistCommandValidator : AbstractValidator<ReorderChecklistCommand>
{
    public ReorderChecklistCommandValidator()
    {
        RuleFor(x => x.ItemIds).Cascade(CascadeMode.Stop).NotNull().WithMessage("Field itemIds wajib dikirim.")
            .Must(ids => ids!.Count <= TaskItem.MaxChecklistItems).WithMessage($"Checklist maksimal {TaskItem.MaxChecklistItems} item.");
        RuleFor(x => x.ExpectedTaskRowVersion).GreaterThanOrEqualTo(0);
    }
}

public sealed class ReorderChecklistCommandHandler(ChecklistLoader loader, IUnitOfWork unitOfWork, ICurrentUser currentUser, TimeProvider timeProvider)
    : IRequestHandler<ReorderChecklistCommand, ChecklistResult<PagedResult<ChecklistItemDto>>>
{
    public async Task<ChecklistResult<PagedResult<ChecklistItemDto>>> Handle(ReorderChecklistCommand request, CancellationToken ct)
    {
        var task = await loader.ForWriteAsync(request.TaskId, request.ExpectedTaskRowVersion, ct);
        task.ReorderChecklist(request.ItemIds!, currentUser.UserId, timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(ct);
        return new(task.ToPage(1, PagedResult<ChecklistItemDto>.MaxSize), task.RowVersion);
    }
}

public sealed record RemoveChecklistItemCommand(Guid TaskId, Guid ItemId, long? ExpectedTaskRowVersion) : IRequest<long>;

/// <returns>Versi tugas terbaru.</returns>
public sealed class RemoveChecklistItemCommandHandler(ChecklistLoader loader, IUnitOfWork unitOfWork, ICurrentUser currentUser, TimeProvider timeProvider)
    : IRequestHandler<RemoveChecklistItemCommand, long>
{
    public async Task<long> Handle(RemoveChecklistItemCommand request, CancellationToken ct)
    {
        var task = await loader.ForWriteAsync(request.TaskId, request.ExpectedTaskRowVersion, ct);
        task.RemoveChecklistItem(request.ItemId, currentUser.UserId, timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(ct);
        return task.RowVersion;
    }
}
