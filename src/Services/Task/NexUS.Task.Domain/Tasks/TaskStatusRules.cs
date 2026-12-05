namespace NexUS.Tasks.Domain.Tasks;

/// <summary>
/// State machine status tugas (NX-033). Alur utama <c>TODO → IN_PROGRESS → IN_REVIEW → DONE</c>; status aktif
/// (<c>TODO</c>, <c>IN_PROGRESS</c>, <c>IN_REVIEW</c>) bisa ke <c>BLOCKED</c> dan kembali hanya ke status sebelum diblokir
/// (agar <c>BLOCKED</c> tidak bisa dipakai melompati alur); status aktif dan <c>BLOCKED</c> bisa dibatalkan
/// (<c>CANCELLED</c>, final); <c>DONE → IN_PROGRESS</c> membuka ulang tugas.
/// </summary>
public static class TaskStatusRules
{
    public static readonly IReadOnlyList<TaskItemStatus> ActiveStatuses = [TaskItemStatus.Todo, TaskItemStatus.InProgress, TaskItemStatus.InReview];

    /// <summary>Status tujuan yang diizinkan dari <paramref name="from"/>, dalam urutan alur kerja.</summary>
    /// <param name="blockedFrom">Status sebelum diblokir; hanya dipakai bila <paramref name="from"/> = <c>BLOCKED</c>.
    /// Kosong (data lama) berarti kembali ke <c>TODO</c>.</param>
    public static IReadOnlyList<TaskItemStatus> AllowedFrom(TaskItemStatus from, TaskItemStatus? blockedFrom = null) => from switch
    {
        TaskItemStatus.Todo => [TaskItemStatus.InProgress, TaskItemStatus.Blocked, TaskItemStatus.Cancelled],
        TaskItemStatus.InProgress => [TaskItemStatus.InReview, TaskItemStatus.Blocked, TaskItemStatus.Cancelled],
        TaskItemStatus.InReview => [TaskItemStatus.Done, TaskItemStatus.Blocked, TaskItemStatus.Cancelled],
        TaskItemStatus.Blocked => [blockedFrom is { } previous && ActiveStatuses.Contains(previous) ? previous : TaskItemStatus.Todo, TaskItemStatus.Cancelled],
        TaskItemStatus.Done => [TaskItemStatus.InProgress],
        _ => [],
    };

    public static bool CanTransition(TaskItemStatus from, TaskItemStatus to, TaskItemStatus? blockedFrom = null) =>
        AllowedFrom(from, blockedFrom).Contains(to);
}
