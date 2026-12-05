using NexUS.BuildingBlocks.Common.Domain;
using NexUS.BuildingBlocks.Common.Exceptions;

namespace NexUS.Tasks.Domain.Tasks;

/// <summary>
/// Satu item checklist tugas (NX-037). Urutan disimpan di <see cref="SortOrder"/> (1..n, rapat). <see cref="SopStepId"/>
/// disiapkan untuk item yang berasal dari langkah SOP (NX-054).
/// </summary>
public sealed class TaskChecklistItem : Entity
{
    public const int TextMaxLength = 500;

    public long TaskId { get; private set; }
    public string Text { get; private set; } = default!;
    public int SortOrder { get; private set; }
    public bool IsDone { get; private set; }

    /// <summary>ID publik user yang mencentang (milik User Service).</summary>
    public Guid? DoneBy { get; private set; }

    public DateTimeOffset? DoneAt { get; private set; }

    /// <summary>ID publik langkah SOP (milik SOP Service) bila item dibuat dari SOP.</summary>
    public Guid? SopStepId { get; private set; }

    private TaskChecklistItem() { } // untuk EF Core

    internal TaskChecklistItem(long tenantId, string text, int sortOrder, Guid? sopStepId)
    {
        TenantId = tenantId;
        Text = CleanText(text);
        SortOrder = sortOrder;
        SopStepId = sopStepId;
    }

    /// <returns>True bila status berubah.</returns>
    internal bool SetDone(bool done, Guid actorId, DateTimeOffset now)
    {
        if (done == IsDone) return false;
        IsDone = done;
        DoneBy = done ? actorId : null;
        DoneAt = done ? now : null;
        return true;
    }

    internal void MoveTo(int sortOrder) => SortOrder = sortOrder;

    internal void Remove() => MarkDeleted();

    private static string CleanText(string? text)
    {
        // Teks biasa seperti komentar: markup dibuang, satu baris.
        var cleaned = TaskComment.Sanitize(text).Replace('\n', ' ').Replace('\t', ' ').Trim();
        if (cleaned.Length == 0) throw new DomainException("Teks item checklist wajib diisi.");
        if (cleaned.Length > TextMaxLength) throw new DomainException($"Teks item checklist maksimal {TextMaxLength} karakter.");
        return cleaned;
    }
}
