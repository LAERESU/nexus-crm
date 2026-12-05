using NexUS.BuildingBlocks.Common.Domain;
using NexUS.BuildingBlocks.Common.Exceptions;

namespace NexUS.Tasks.Domain.Tasks;

public enum TaskItemStatus
{
    Todo,
    InProgress,
    InReview,
    Blocked,
    Done,
    Cancelled,
}

public enum TaskPriority
{
    Low,
    Medium,
    High,
    Urgent,
}

/// <summary>
/// Tugas dalam satu proyek (ARCHITECTURE.md D.3). Subtask menunjuk tugas induk lewat <see cref="ParentTaskId"/> dan
/// hanya boleh satu tingkat. Tugas baru selalu <c>TODO</c>; status berubah lewat <see cref="ChangeStatus"/> mengikuti
/// <see cref="TaskStatusRules"/>, dan setiap perubahan dicatat di riwayat status.
/// </summary>
public sealed class TaskItem : AggregateRoot
{
    public const int TitleMaxLength = 300;
    public const int DescriptionMaxLength = 20_000;
    public const int MaxAssignees = 20;
    public const int MaxChecklistItems = 100;

    /// <summary>ID publik proyek (milik Project Service).</summary>
    public Guid ProjectId { get; private set; }

    /// <summary>ID internal tugas induk; null untuk tugas tingkat atas.</summary>
    public long? ParentTaskId { get; private set; }

    public string Title { get; private set; } = default!;
    public string? Description { get; private set; }
    public TaskItemStatus Status { get; private set; }
    public TaskPriority Priority { get; private set; }
    public DateOnly? DueDate { get; private set; }

    /// <summary>ID publik user pembuat (milik User Service).</summary>
    public Guid ReporterId { get; private set; }

    /// <summary>Waktu tugas menjadi <c>DONE</c>; kosong lagi saat dibuka ulang.</summary>
    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>Status sebelum diblokir; tugas <c>BLOCKED</c> hanya bisa kembali ke status ini.</summary>
    public TaskItemStatus? BlockedFromStatus { get; private set; }

    private readonly List<TaskStatusChange> _statusHistory = [];

    /// <summary>Perubahan status baru pada instance ini (riwayat yang tersimpan tidak dimuat).</summary>
    public IReadOnlyCollection<TaskStatusChange> StatusHistory => _statusHistory;

    private readonly List<TaskAssignee> _assignees = [];
    private readonly List<TaskChecklistItem> _checklist = [];

    /// <summary>Item checklist aktif berurutan; hanya terisi bila dimuat bersama tugas (<c>FindWithChecklistAsync</c>).</summary>
    public IReadOnlyList<TaskChecklistItem> Checklist => _checklist.Where(i => !i.IsDeleted).OrderBy(i => i.SortOrder).ToList();

    /// <summary>Assignee aktif; hanya terisi bila dimuat bersama tugas (repository <c>FindWithAssigneesAsync</c>).</summary>
    public IReadOnlyList<Guid> AssigneeIds => _assignees.Where(a => !a.IsDeleted).Select(a => a.UserId).ToList();

    private TaskItem() { } // untuk EF Core

    /// <param name="parent">Tugas induk bila membuat subtask; harus tugas tingkat atas di proyek yang sama.</param>
    public static TaskItem Create(
        long tenantId, Guid projectId, TaskItem? parent, string title, string? description, TaskPriority priority,
        DateOnly? dueDate, Guid reporterId)
    {
        if (tenantId <= 0) throw new DomainException("Tenant wajib diisi.");
        if (projectId == Guid.Empty) throw new DomainException("Proyek wajib diisi.");
        if (reporterId == Guid.Empty) throw new DomainException("Pembuat tugas wajib diisi.");

        if (parent is not null)
        {
            if (parent.IsDeleted) throw new DomainException("Tugas induk sudah dihapus.");
            if (parent.ProjectId != projectId) throw new DomainException("Subtask harus berada di proyek yang sama dengan induknya.");
            if (parent.ParentTaskId is not null) throw new DomainException("Subtask dari subtask tidak diizinkan (maksimum satu tingkat).");
        }

        var task = new TaskItem
        {
            TenantId = tenantId,
            ProjectId = projectId,
            ParentTaskId = parent?.Id,
            Status = TaskItemStatus.Todo,
            ReporterId = reporterId,
        };
        task.SetDetails(title, description, priority, dueDate);
        // Versi induk ikut naik, sehingga menghapus induk bersamaan dengan membuat subtask-nya tidak bisa sama-sama lolos
        // (yang kedua bentrok versi, 409) dan tidak tersisa subtask hidup di bawah induk yang terhapus.
        parent?.MarkChildrenChanged();
        task.AddDomainEvent(new TaskCreatedDomainEvent(tenantId, task.PublicId, projectId, parent?.PublicId, task.Title, reporterId));
        return task;
    }

    /// <summary>Mengubah isi tugas; tanpa perubahan nilai tidak ada event.</summary>
    public void Update(string title, string? description, TaskPriority priority, DateOnly? dueDate)
    {
        if (IsDeleted) throw new DomainException("Tugas yang dihapus tidak bisa diubah.");

        var before = (Title, Description, Priority, DueDate);
        SetDetails(title, description, priority, dueDate);
        if (before != (Title, Description, Priority, DueDate))
            AddDomainEvent(new TaskUpdatedDomainEvent(TenantId, PublicId, ProjectId, Title));
    }

    /// <summary>
    /// Memindah status sesuai <see cref="TaskStatusRules"/>, mencatat riwayat, dan mengisi/mengosongkan
    /// <see cref="CompletedAt"/>. Status yang sama tidak berbuat apa-apa (false), sehingga request yang diulang aman.
    /// </summary>
    public bool ChangeStatus(TaskItemStatus next, Guid actorId, DateTimeOffset now)
    {
        if (IsDeleted) throw new DomainException("Status tugas yang dihapus tidak bisa diubah.");
        if (!Enum.IsDefined(next)) throw new DomainException("Status tugas tidak dikenal.");
        if (actorId == Guid.Empty) throw new DomainException("Pengubah status wajib diisi.");
        if (next == Status) return false;

        if (!TaskStatusRules.CanTransition(Status, next, BlockedFromStatus))
        {
            var allowed = TaskStatusRules.AllowedFrom(Status, BlockedFromStatus);
            var hint = allowed.Count == 0
                ? $"Tugas berstatus {ApiName(Status)} sudah final."
                : $"Dari {ApiName(Status)} hanya bisa ke: {string.Join(", ", allowed.Select(ApiName))}.";
            throw new DomainException($"Status tugas tidak bisa diubah dari {ApiName(Status)} ke {ApiName(next)}. {hint}");
        }

        var previous = Status;
        Status = next;
        CompletedAt = next == TaskItemStatus.Done ? now : null;
        BlockedFromStatus = next == TaskItemStatus.Blocked ? previous : null;
        _statusHistory.Add(new TaskStatusChange(TenantId, previous, next, actorId, now));
        AddDomainEvent(new TaskStatusChangedDomainEvent(TenantId, PublicId, ProjectId, ToName(previous), ToName(next), actorId, now));
        return true;
    }

    /// <summary>Nama status di API dan pesan error (huruf kecil, mis. <c>in_progress</c>).</summary>
    public static string ApiName(TaskItemStatus status) => ToName(status).ToLowerInvariant();

    /// <summary>Nama prioritas di API (huruf kecil).</summary>
    public static string ApiName(TaskPriority priority) => ToName(priority).ToLowerInvariant();

    /// <summary>
    /// Mengganti daftar assignee (maksimum <see cref="MaxAssignees"/>). Assignee yang sudah dimuat harus lengkap. User yang
    /// baru ditugaskan memicu <c>TaskAssigned</c>; yang dilepas di-soft delete dan memicu <c>TaskUnassigned</c>. Keanggotaan proyek divalidasi di use case.
    /// </summary>
    /// <returns>User yang baru ditugaskan.</returns>
    public IReadOnlyList<Guid> SetAssignees(IReadOnlyCollection<Guid> userIds, Guid actorId, DateTimeOffset now)
    {
        if (IsDeleted) throw new DomainException("Assignee tugas yang dihapus tidak bisa diubah.");
        if (actorId == Guid.Empty) throw new DomainException("Pengubah assignee wajib diisi.");
        if (userIds.Any(id => id == Guid.Empty)) throw new DomainException("ID assignee tidak valid.");
        var wanted = userIds.Distinct().ToList();
        if (wanted.Count > MaxAssignees) throw new DomainException($"Assignee tugas maksimal {MaxAssignees} orang.");

        var current = _assignees.Where(a => !a.IsDeleted).ToList();
        foreach (var removed in current.Where(a => !wanted.Contains(a.UserId)))
        {
            removed.Remove();
            AddDomainEvent(new TaskUnassignedDomainEvent(TenantId, PublicId, ProjectId, removed.UserId, actorId, now));
        }

        var added = wanted.Where(id => current.All(a => a.UserId != id)).ToList();
        foreach (var userId in added)
        {
            _assignees.Add(new TaskAssignee(TenantId, userId, actorId, now));
            AddDomainEvent(new TaskAssignedDomainEvent(TenantId, PublicId, ProjectId, userId, actorId, now));
        }

        if (added.Count > 0 || current.Any(a => a.IsDeleted)) MarkChildrenChanged();
        return added;
    }

    /// <summary>
    /// Menambah item di akhir checklist (maksimum <see cref="MaxChecklistItems"/>). Tugas harus dimuat beserta checklist-nya
    /// (<c>FindWithChecklistAsync</c>); urutan dan batas dihitung dari item yang dimuat.
    /// </summary>
    public TaskChecklistItem AddChecklistItem(string text, Guid actorId, DateTimeOffset now, Guid? sopStepId = null)
    {
        EnsureEditable();
        var items = Checklist;
        if (items.Count >= MaxChecklistItems) throw new DomainException($"Checklist maksimal {MaxChecklistItems} item.");

        var item = new TaskChecklistItem(TenantId, text, items.Count + 1, sopStepId);
        _checklist.Add(item);
        MarkChildrenChanged();
        RaiseChecklistChanged(item, "added", actorId, now);
        return item;
    }

    /// <summary>Mencentang/membatalkan centang; mencatat siapa dan kapan (dikosongkan saat batal).</summary>
    public TaskChecklistItem SetChecklistItemDone(Guid itemId, bool done, Guid actorId, DateTimeOffset now)
    {
        EnsureEditable();
        if (actorId == Guid.Empty) throw new DomainException("Pengubah checklist wajib diisi.");
        var item = FindChecklistItem(itemId);
        if (item.SetDone(done, actorId, now))
        {
            MarkChildrenChanged();
            RaiseChecklistChanged(item, done ? "checked" : "unchecked", actorId, now);
        }

        return item;
    }

    /// <summary>Mengurutkan ulang; <paramref name="itemIds"/> harus berisi semua item aktif tepat satu kali.</summary>
    public void ReorderChecklist(IReadOnlyList<Guid> itemIds, Guid actorId, DateTimeOffset now)
    {
        EnsureEditable();
        var items = Checklist;
        if (itemIds.Count != items.Count || itemIds.Distinct().Count() != itemIds.Count
            || items.Any(i => !itemIds.Contains(i.PublicId)))
            throw new DomainException("Urutan baru harus memuat semua item checklist tepat satu kali; muat ulang lalu coba lagi.");

        var changed = false;
        for (var position = 0; position < itemIds.Count; position++)
        {
            var item = items.First(i => i.PublicId == itemIds[position]);
            if (item.SortOrder == position + 1) continue;
            item.MoveTo(position + 1);
            changed = true;
        }

        if (!changed) return;
        MarkChildrenChanged();
        AddDomainEvent(new TaskChecklistChangedDomainEvent(TenantId, PublicId, ProjectId, null, "reordered", actorId, now));
    }

    /// <summary>Menghapus item (soft delete) lalu merapatkan urutan sisanya.</summary>
    public void RemoveChecklistItem(Guid itemId, Guid actorId, DateTimeOffset now)
    {
        EnsureEditable();
        var removed = FindChecklistItem(itemId);
        removed.Remove();
        RaiseChecklistChanged(removed, "removed", actorId, now);
        var position = 1;
        foreach (var item in Checklist) item.MoveTo(position++);
        MarkChildrenChanged();
    }

    private void RaiseChecklistChanged(TaskChecklistItem item, string action, Guid actorId, DateTimeOffset now) =>
        AddDomainEvent(new TaskChecklistChangedDomainEvent(TenantId, PublicId, ProjectId, item.PublicId, action, actorId, now));

    private TaskChecklistItem FindChecklistItem(Guid itemId) =>
        _checklist.FirstOrDefault(i => i.PublicId == itemId && !i.IsDeleted)
        ?? throw new NotFoundException("Item checklist tidak ditemukan.");

    private void EnsureEditable()
    {
        if (IsDeleted) throw new DomainException("Checklist tugas yang dihapus tidak bisa diubah.");
    }

    /// <summary>Soft delete; mengulang tidak berbuat apa-apa.</summary>
    public void Delete()
    {
        if (IsDeleted) return;
        MarkDeleted();
        AddDomainEvent(new TaskDeletedDomainEvent(TenantId, PublicId, ProjectId));
    }

    private void SetDetails(string title, string? description, TaskPriority priority, DateOnly? dueDate)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new DomainException("Judul tugas wajib diisi.");
        if (title.Trim().Length > TitleMaxLength) throw new DomainException($"Judul tugas maksimal {TitleMaxLength} karakter.");
        var trimmed = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (trimmed is { Length: > DescriptionMaxLength })
            throw new DomainException($"Deskripsi tugas maksimal {DescriptionMaxLength} karakter.");
        if (!Enum.IsDefined(priority)) throw new DomainException("Prioritas tugas tidak dikenal.");

        Title = title.Trim();
        Description = trimmed;
        Priority = priority;
        DueDate = dueDate;
    }

    /// <summary>Nama status di kolom STATUS (huruf besar, mis. <c>IN_PROGRESS</c>).</summary>
    public static string ToName(TaskItemStatus status) => status switch
    {
        TaskItemStatus.Todo => "TODO",
        TaskItemStatus.InProgress => "IN_PROGRESS",
        TaskItemStatus.InReview => "IN_REVIEW",
        TaskItemStatus.Blocked => "BLOCKED",
        TaskItemStatus.Done => "DONE",
        TaskItemStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static bool TryParseStatus(string? name, out TaskItemStatus status) => TryParse(name, ToName, out status);

    public static string ToName(TaskPriority priority) => priority.ToString().ToUpperInvariant();

    public static bool TryParsePriority(string? name, out TaskPriority priority) => TryParse(name, ToName, out priority);

    private static bool TryParse<T>(string? name, Func<T, string> toName, out T value) where T : struct, Enum
    {
        foreach (var candidate in Enum.GetValues<T>())
        {
            if (!string.Equals(toName(candidate), name?.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            value = candidate;
            return true;
        }

        value = default;
        return false;
    }
}

public sealed record TaskCreatedDomainEvent(long TenantId, Guid TaskId, Guid ProjectId, Guid? ParentTaskId, string Title, Guid ReporterId)
    : DomainEvent;

public sealed record TaskUpdatedDomainEvent(long TenantId, Guid TaskId, Guid ProjectId, string Title) : DomainEvent;

public sealed record TaskDeletedDomainEvent(long TenantId, Guid TaskId, Guid ProjectId) : DomainEvent;

/// <param name="Action"><c>added</c>, <c>checked</c>, <c>unchecked</c>, <c>reordered</c> (tanpa item), atau <c>removed</c>.</param>
public sealed record TaskChecklistChangedDomainEvent(
    long TenantId, Guid TaskId, Guid ProjectId, Guid? ItemId, string Action, Guid ActorId, DateTimeOffset ChangedAt) : DomainEvent;

public sealed record TaskAssignedDomainEvent(
    long TenantId, Guid TaskId, Guid ProjectId, Guid UserId, Guid AssignedBy, DateTimeOffset AssignedAt) : DomainEvent;

public sealed record TaskUnassignedDomainEvent(
    long TenantId, Guid TaskId, Guid ProjectId, Guid UserId, Guid UnassignedBy, DateTimeOffset UnassignedAt) : DomainEvent;

/// <param name="FromStatus">Nama kolom (huruf besar), mis. <c>IN_PROGRESS</c>.</param>
public sealed record TaskStatusChangedDomainEvent(
    long TenantId, Guid TaskId, Guid ProjectId, string FromStatus, string ToStatus, Guid ChangedBy, DateTimeOffset ChangedAt) : DomainEvent;

/// <summary>Satu baris riwayat status (<c>TASK_STATUS_HISTORY</c>); hanya ditambah, tidak pernah diubah.</summary>
public sealed class TaskStatusChange : Entity
{
    public long TaskId { get; private set; }
    public TaskItemStatus FromStatus { get; private set; }
    public TaskItemStatus ToStatus { get; private set; }

    /// <summary>ID publik user pengubah (milik User Service).</summary>
    public Guid ChangedBy { get; private set; }

    public DateTimeOffset ChangedAt { get; private set; }

    private TaskStatusChange() { } // untuk EF Core

    internal TaskStatusChange(long tenantId, TaskItemStatus from, TaskItemStatus to, Guid changedBy, DateTimeOffset changedAt)
    {
        TenantId = tenantId;
        FromStatus = from;
        ToStatus = to;
        ChangedBy = changedBy;
        ChangedAt = changedAt;
    }
}

/// <summary>Assignee satu tugas (NX-034); dilepas dengan soft delete.</summary>
public sealed class TaskAssignee : Entity
{
    public long TaskId { get; private set; }

    /// <summary>ID publik user (milik User Service).</summary>
    public Guid UserId { get; private set; }

    public DateTimeOffset AssignedAt { get; private set; }
    public Guid AssignedBy { get; private set; }

    private TaskAssignee() { } // untuk EF Core

    internal TaskAssignee(long tenantId, Guid userId, Guid assignedBy, DateTimeOffset assignedAt)
    {
        TenantId = tenantId;
        UserId = userId;
        AssignedBy = assignedBy;
        AssignedAt = assignedAt;
    }

    internal void Remove() => MarkDeleted();
}
