using System.Text;
using System.Text.RegularExpressions;
using NexUS.BuildingBlocks.Common.Domain;
using NexUS.BuildingBlocks.Common.Exceptions;

namespace NexUS.Tasks.Domain.Tasks;

/// <summary>
/// Komentar tugas (NX-035). Isinya teks biasa: markup HTML dibuang saat disimpan (<see cref="Sanitize"/>), sehingga aman
/// walau klien keliru merendernya sebagai HTML. Hanya penulis yang bisa mengubah/menghapus, dalam
/// <see cref="EditWindow"/> sejak dikirim.
/// </summary>
public sealed partial class TaskComment : AggregateRoot
{
    public const int BodyMaxLength = 5_000;
    public static readonly TimeSpan EditWindow = TimeSpan.FromMinutes(15);

    /// <summary>ID internal tugas.</summary>
    public long TaskId { get; private set; }

    /// <summary>ID publik user penulis (milik User Service).</summary>
    public Guid AuthorId { get; private set; }

    public string Body { get; private set; } = default!;
    public DateTimeOffset PostedAt { get; private set; }
    public DateTimeOffset? EditedAt { get; private set; }

    private TaskComment() { } // untuk EF Core

    public static TaskComment Post(TaskItem task, Guid authorId, string body, DateTimeOffset now)
    {
        if (task.IsDeleted) throw new DomainException("Tugas yang dihapus tidak bisa dikomentari.");
        if (authorId == Guid.Empty) throw new DomainException("Penulis komentar wajib diisi.");

        var comment = new TaskComment
        {
            TenantId = task.TenantId,
            TaskId = task.Id,
            AuthorId = authorId,
            Body = CleanBody(body),
            PostedAt = now,
        };
        comment.AddDomainEvent(new TaskCommentedDomainEvent(task.TenantId, task.PublicId, task.ProjectId, comment.PublicId, authorId, now));
        return comment;
    }

    public void Edit(Guid actorId, string body, DateTimeOffset now)
    {
        EnsureAuthorWithinWindow(actorId, now, "diubah");
        var cleaned = CleanBody(body);
        if (cleaned == Body) return;
        Body = cleaned;
        EditedAt = now;
    }

    public void Delete(Guid actorId, DateTimeOffset now)
    {
        if (IsDeleted) return;
        EnsureAuthorWithinWindow(actorId, now, "dihapus");
        MarkDeleted();
    }

    private void EnsureAuthorWithinWindow(Guid actorId, DateTimeOffset now, string action)
    {
        if (IsDeleted) throw new DomainException("Komentar sudah dihapus.");
        if (actorId != AuthorId) throw new ForbiddenException($"Komentar hanya bisa {action} oleh penulisnya.");
        if (now - PostedAt > EditWindow)
            throw new DomainException($"Komentar hanya bisa {action} dalam {EditWindow.TotalMinutes:0} menit setelah dikirim.");
    }

    private static string CleanBody(string? body)
    {
        var cleaned = Sanitize(body);
        if (cleaned.Length == 0) throw new DomainException("Isi komentar wajib diisi.");
        if (cleaned.Length > BodyMaxLength) throw new DomainException($"Isi komentar maksimal {BodyMaxLength} karakter.");
        return cleaned;
    }

    /// <summary>
    /// Teks aman: blok <c>&lt;script&gt;</c>/<c>&lt;style&gt;</c> beserta isinya, komentar HTML, dan semua tag dibuang;
    /// karakter kontrol (selain baris baru dan tab) dihapus. Teks seperti <c>a &lt; b</c> tetap utuh karena bukan tag.
    /// </summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var withoutBlocks = DangerousBlock().Replace(text, string.Empty);
        var withoutComments = HtmlComment().Replace(withoutBlocks, string.Empty);
        var withoutTags = HtmlTag().Replace(withoutComments, string.Empty);

        var builder = new StringBuilder(withoutTags.Length);
        foreach (var c in withoutTags.Replace("\r\n", "\n"))
            if (!char.IsControl(c) || c is '\n' or '\t') builder.Append(c);
        return builder.ToString().Trim();
    }

    [GeneratedRegex(@"<\s*(script|style|iframe|object|embed)\b[^>]*>.*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DangerousBlock();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    // Browser hanya membaca tag bila huruf menempel pada '<' (mis. "<b>", "</b>"); "a < b" tetap teks.
    [GeneratedRegex(@"</?[a-zA-Z][^<>]*>")]
    private static partial Regex HtmlTag();
}

/// <remarks>Isi komentar sengaja tidak ikut di event (bisa berisi data pribadi); consumer membacanya lewat API bila perlu.</remarks>
public sealed record TaskCommentedDomainEvent(
    long TenantId, Guid TaskId, Guid ProjectId, Guid CommentId, Guid AuthorId, DateTimeOffset PostedAt) : DomainEvent;
