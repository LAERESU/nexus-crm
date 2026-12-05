using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using NexUS.BuildingBlocks.Common.Domain;
using NexUS.BuildingBlocks.Common.Exceptions;
using NexUS.BuildingBlocks.Common.Results;
using NexUS.Tasks.Application.Abstractions;
using NexUS.Tasks.Application.Common;
using NexUS.Tasks.Application.Tasks;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.Application.Attachments;

/// <summary>Object storage lampiran (S3-compatible: RustFS lokal, ADR-0005).</summary>
public interface IFileStorage
{
    Task PutAsync(string key, Stream content, string contentType, CancellationToken ct);

    Task DeleteAsync(string key, CancellationToken ct);

    /// <summary>URL unduh bertanda tangan yang kedaluwarsa pada <paramref name="expiresAt"/>.</summary>
    string GetDownloadUrl(string key, string fileName, string contentType, DateTimeOffset expiresAt);
}

public interface ITaskAttachmentRepository
{
    Task<TaskAttachment?> FindAsync(Guid taskPublicId, Guid attachmentId, CancellationToken ct);

    Task AddAsync(TaskAttachment attachment, CancellationToken ct);

    Task<PagedResult<TaskAttachment>> ListAsync(long taskId, int page, int size, CancellationToken ct);
}

public sealed record TaskAttachmentDto(
    Guid Id, Guid TaskId, string FileName, long SizeBytes, string ContentType, Guid UploadedBy, DateTimeOffset UploadedAt);

public sealed record DownloadUrlDto(string Url, DateTimeOffset ExpiresAt);

internal static class TaskAttachmentMapping
{
    public static TaskAttachmentDto ToDto(this TaskAttachment a, Guid taskPublicId) =>
        new(a.PublicId, taskPublicId, a.FileName, a.SizeBytes, a.ContentType, a.UploadedBy, a.UploadedAt);
}

/// <param name="Content">Isi file yang bisa di-seek (dibaca dua kali: deteksi tipe lalu unggah).</param>
public sealed record UploadTaskAttachmentCommand(Guid TaskId, string FileName, long SizeBytes, Stream Content) : IRequest<TaskAttachmentDto>;

public sealed class UploadTaskAttachmentCommandValidator : AbstractValidator<UploadTaskAttachmentCommand>
{
    public UploadTaskAttachmentCommandValidator()
    {
        RuleFor(x => x.FileName).NotEmpty().MaximumLength(1024);
        RuleFor(x => x.SizeBytes)
            .GreaterThan(0).WithMessage("File kosong tidak bisa diunggah.")
            .LessThanOrEqualTo(TaskAttachment.MaxSizeBytes).WithMessage($"Ukuran file maksimal {TaskAttachment.MaxSizeBytes / 1024 / 1024} MB.");
        RuleFor(x => x.Content).NotNull().Must(s => s.CanSeek).WithMessage("Isi file tidak bisa dibaca.");
    }
}

/// <summary>
/// Anggota bukan pengamat mengunggah lampiran. Tipe ditentukan dari magic bytes dan harus cocok dengan ekstensi (422);
/// file disimpan dengan kunci acak lalu metadatanya dicatat. Bila pencatatan gagal, file yang sudah terunggah dihapus.
/// </summary>
public sealed class UploadTaskAttachmentCommandHandler(
    ITaskRepository tasks, ITaskAttachmentRepository attachments, IFileStorage storage, TaskGuard guard, IUnitOfWork unitOfWork,
    ICurrentUser currentUser, TimeProvider timeProvider, ILogger<UploadTaskAttachmentCommandHandler> logger)
    : IRequestHandler<UploadTaskAttachmentCommand, TaskAttachmentDto>
{
    public async Task<TaskAttachmentDto> Handle(UploadTaskAttachmentCommand request, CancellationToken ct)
    {
        var task = await tasks.FindAsync(request.TaskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanWriteAsync(task.ProjectId, TaskPermissions.Update, ct);

        var type = FileTypeDetector.Detect(request.Content);
        if (type is null || !FileTypeDetector.ExtensionMatches(type, request.FileName))
            throw new DomainException($"Tipe file tidak diizinkan atau isinya tidak sesuai ekstensi. Tipe yang diizinkan: {FileTypeDetector.AllowedNames}.");

        // Kunci acak per tenant: nama asli tidak pernah dipakai sebagai path di storage.
        var key = $"tnt-{currentUser.TenantId}/tasks/{task.PublicId:N}/{Guid.NewGuid():N}";
        var attachment = TaskAttachment.Add(
            task, request.FileName, key, request.SizeBytes, type.ContentType, currentUser.UserId, timeProvider.GetUtcNow());

        await storage.PutAsync(key, request.Content, type.ContentType, ct);
        try
        {
            await attachments.AddAsync(attachment, ct);
            await unitOfWork.SaveChangesAsync(ct); // juga event TaskAttachmentAdded ke outbox
        }
        catch (Exception ex) when (ex is ConcurrencyException or DomainException or ValidationException)
        {
            // Hanya kegagalan yang pasti belum ter-commit: file yang sudah terunggah dihapus lagi. Kegagalan lain (koneksi
            // putus, batal setelah COMMIT) bisa saja sudah tersimpan, jadi file dibiarkan agar metadata tidak menunjuk file
            // yang hilang; file yatim lebih aman daripada lampiran rusak.
            try
            {
                await storage.DeleteAsync(key, CancellationToken.None);
            }
            catch (Exception cleanup)
            {
                logger.LogWarning(cleanup, "File lampiran {StorageKey} tidak terhapus setelah pencatatan gagal", key);
            }

            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pencatatan lampiran {StorageKey} gagal dengan status tidak pasti; file dibiarkan di storage", key);
            throw;
        }

        return attachment.ToDto(task.PublicId);
    }
}

public sealed record ListTaskAttachmentsQuery(Guid TaskId, int Page = 1, int Size = PagedResult<TaskAttachmentDto>.DefaultSize)
    : IRequest<PagedResult<TaskAttachmentDto>>;

public sealed class ListTaskAttachmentsQueryValidator : AbstractValidator<ListTaskAttachmentsQuery>
{
    public ListTaskAttachmentsQueryValidator()
    {
        RuleFor(x => x.Page).InclusiveBetween(1, 100_000);
        RuleFor(x => x.Size).InclusiveBetween(1, PagedResult<TaskAttachmentDto>.MaxSize);
    }
}

public sealed class ListTaskAttachmentsQueryHandler(ITaskRepository tasks, ITaskAttachmentRepository attachments, TaskGuard guard)
    : IRequestHandler<ListTaskAttachmentsQuery, PagedResult<TaskAttachmentDto>>
{
    public async Task<PagedResult<TaskAttachmentDto>> Handle(ListTaskAttachmentsQuery request, CancellationToken ct)
    {
        var task = await tasks.FindAsync(request.TaskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanReadAsync(task.ProjectId, ct);
        var page = await attachments.ListAsync(task.Id, request.Page, request.Size, ct);
        return new PagedResult<TaskAttachmentDto>(page.Items.Select(a => a.ToDto(task.PublicId)).ToList(), page.Page, page.Size, page.TotalCount);
    }
}

public sealed record GetAttachmentDownloadUrlQuery(Guid TaskId, Guid AttachmentId) : IRequest<DownloadUrlDto>;

/// <summary>URL unduh bertanda tangan berumur 5 menit, hanya untuk anggota proyek.</summary>
public sealed class GetAttachmentDownloadUrlQueryHandler(
    ITaskRepository tasks, ITaskAttachmentRepository attachments, IFileStorage storage, TaskGuard guard, TimeProvider timeProvider)
    : IRequestHandler<GetAttachmentDownloadUrlQuery, DownloadUrlDto>
{
    public static readonly TimeSpan UrlLifetime = TimeSpan.FromMinutes(5);

    public async Task<DownloadUrlDto> Handle(GetAttachmentDownloadUrlQuery request, CancellationToken ct)
    {
        var task = await tasks.FindAsync(request.TaskId, ct) ?? throw new NotFoundException("Tugas tidak ditemukan.");
        await guard.EnsureCanReadAsync(task.ProjectId, ct);
        var attachment = await attachments.FindAsync(task.PublicId, request.AttachmentId, ct)
            ?? throw new NotFoundException("Lampiran tidak ditemukan.");

        var expiresAt = timeProvider.GetUtcNow() + UrlLifetime;
        // Satu jam (TimeProvider) untuk tanda tangan URL dan nilai expiresAt yang dikirim ke klien.
        return new DownloadUrlDto(storage.GetDownloadUrl(attachment.StorageKey, attachment.FileName, attachment.ContentType, expiresAt), expiresAt);
    }
}
