using NexUS.BuildingBlocks.Common.Domain;
using NexUS.BuildingBlocks.Common.Exceptions;

namespace NexUS.Tasks.Domain.Tasks;

/// <summary>
/// Metadata lampiran tugas (NX-036). Isi file disimpan di object storage dengan kunci acak (<see cref="StorageKey"/>);
/// nama asli hanya untuk tampilan dan nama unduhan.
/// </summary>
public sealed class TaskAttachment : AggregateRoot
{
    public const long MaxSizeBytes = 20L * 1024 * 1024;
    public const int FileNameMaxLength = 255;

    public long TaskId { get; private set; }
    public string FileName { get; private set; } = default!;
    public string StorageKey { get; private set; } = default!;
    public long SizeBytes { get; private set; }
    public string ContentType { get; private set; } = default!;

    /// <summary>ID publik user pengunggah (milik User Service).</summary>
    public Guid UploadedBy { get; private set; }

    public DateTimeOffset UploadedAt { get; private set; }

    private TaskAttachment() { } // untuk EF Core

    public static TaskAttachment Add(
        TaskItem task, string fileName, string storageKey, long sizeBytes, string contentType, Guid uploadedBy, DateTimeOffset now)
    {
        if (task.IsDeleted) throw new DomainException("Tugas yang dihapus tidak bisa diberi lampiran.");
        if (sizeBytes <= 0) throw new DomainException("File kosong tidak bisa diunggah.");
        if (sizeBytes > MaxSizeBytes) throw new DomainException($"Ukuran file maksimal {MaxSizeBytes / 1024 / 1024} MB.");
        if (string.IsNullOrWhiteSpace(storageKey)) throw new DomainException("Kunci penyimpanan wajib diisi.");
        if (uploadedBy == Guid.Empty) throw new DomainException("Pengunggah wajib diisi.");

        var attachment = new TaskAttachment
        {
            TenantId = task.TenantId,
            TaskId = task.Id,
            FileName = CleanFileName(fileName),
            StorageKey = storageKey,
            SizeBytes = sizeBytes,
            ContentType = contentType,
            UploadedBy = uploadedBy,
            UploadedAt = now,
        };
        attachment.AddDomainEvent(new TaskAttachmentAddedDomainEvent(
            task.TenantId, task.PublicId, task.ProjectId, attachment.PublicId, attachment.FileName, sizeBytes, uploadedBy, now));
        return attachment;
    }

    /// <summary>Nama tampilan tanpa path, karakter kontrol, atau karakter yang bermasalah di header unduhan.</summary>
    public static string CleanFileName(string? fileName)
    {
        var name = Path.GetFileName((fileName ?? string.Empty).Replace('\\', '/'));
        var cleaned = new string(name.Where(c => !char.IsControl(c) && c is not ('"' or '<' or '>' or '|' or '*' or '?' or ':')).ToArray()).Trim();
        if (cleaned.Length == 0) throw new DomainException("Nama file wajib diisi.");
        if (cleaned.Length > FileNameMaxLength)
        {
            var extension = Path.GetExtension(cleaned);
            if (extension.Length > 16) extension = string.Empty; // "ekstensi" sepanjang itu bukan ekstensi
            var stem = cleaned[..(FileNameMaxLength - extension.Length)];
            if (char.IsHighSurrogate(stem[^1])) stem = stem[..^1]; // jangan memotong pasangan surrogate (emoji)
            cleaned = stem.TrimEnd() + extension;
        }

        return cleaned;
    }
}

public sealed record TaskAttachmentAddedDomainEvent(
    long TenantId, Guid TaskId, Guid ProjectId, Guid AttachmentId, string FileName, long SizeBytes, Guid UploadedBy, DateTimeOffset UploadedAt)
    : DomainEvent;
