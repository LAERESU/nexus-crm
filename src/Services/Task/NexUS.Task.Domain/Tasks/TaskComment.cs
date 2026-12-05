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
        AddDomainEvent(new TaskCommentEditedDomainEvent(TenantId, PublicId, actorId, now));
    }

    public void Delete(Guid actorId, DateTimeOffset now)
    {
        if (IsDeleted) return;
        EnsureAuthorWithinWindow(actorId, now, "dihapus");
        MarkDeleted();
        AddDomainEvent(new TaskCommentDeletedDomainEvent(TenantId, PublicId, actorId, now));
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
    /// Teks aman: blok <c>&lt;script&gt;</c>/<c>&lt;style&gt;</c> beserta isinya, komentar HTML, dan semua tag dibuang
    /// berulang sampai tidak ada yang tersisa (agar tag yang terbentuk dari potongan tidak lolos); setiap <c>&lt;</c> yang
    /// masih bisa membuka tag (diikuti huruf, <c>/</c>, <c>!</c>, atau <c>?</c>) diberi spasi sehingga bukan tag lagi.
    /// Karakter kontrol (selain baris baru dan tab) serta karakter arah teks/tak terlihat dihapus. Teks seperti
    /// <c>a &lt; b</c> tetap utuh.
    /// </summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var current = text;
        for (var pass = 0; pass < 10; pass++)
        {
            var next = HtmlTag().Replace(HtmlComment().Replace(DangerousBlock().Replace(current, string.Empty), string.Empty), string.Empty);
            if (next == current) break;
            current = next;
        }

        // Sisa tag yang tidak lengkap (tanpa '>', atau berisi '<' di atributnya) tidak lagi bisa diparse sebagai elemen.
        current = TagOpener().Replace(current, "< ");

        var builder = new StringBuilder(current.Length);
        foreach (var c in current.Replace("\r\n", "\n"))
        {
            if (char.IsControl(c) && c is not ('\n' or '\t')) continue;
            if (IsInvisibleFormatting(c)) continue;
            builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    /// <summary>Penanda arah teks (bisa membalik tampilan, mis. nama file) dan karakter lebar nol; ZWJ dipertahankan untuk emoji.</summary>
    private static bool IsInvisibleFormatting(char c) =>
        c is '\u200B' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    [GeneratedRegex(@"<\s*(script|style|iframe|object|embed)\b[^>]*>.*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DangerousBlock();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    // Browser hanya membaca tag bila huruf menempel pada '<' (mis. "<b>", "</b>"); "a < b" tetap teks.
    [GeneratedRegex(@"</?[a-zA-Z][^<>]*>")]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"<(?=[a-zA-Z/!?])")]
    private static partial Regex TagOpener();
}

/// <remarks>Isi komentar sengaja tidak ikut di event (bisa berisi data pribadi); consumer membacanya lewat API bila perlu.</remarks>
public sealed record TaskCommentEditedDomainEvent(long TenantId, Guid CommentId, Guid EditedBy, DateTimeOffset EditedAt) : DomainEvent;

public sealed record TaskCommentDeletedDomainEvent(long TenantId, Guid CommentId, Guid DeletedBy, DateTimeOffset DeletedAt) : DomainEvent;

public sealed record TaskCommentedDomainEvent(
    long TenantId, Guid TaskId, Guid ProjectId, Guid CommentId, Guid AuthorId, DateTimeOffset PostedAt) : DomainEvent;
