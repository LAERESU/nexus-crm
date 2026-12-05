using FluentAssertions;
using NexUS.BuildingBlocks.Common.Exceptions;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.UnitTests;

public class TaskCommentTests
{
    private static readonly Guid Author = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static TaskItem NewTask() => TaskItem.Create(7, Guid.NewGuid(), null, "Tugas", null, TaskPriority.Medium, null, Guid.NewGuid());

    [Theory]
    [InlineData("<script>alert('x')</script>Halo", "Halo")]
    [InlineData("Halo <b>tebal</b> <img src=x onerror=alert(1)>", "Halo tebal")]
    [InlineData("<SCRIPT type=\"text/javascript\">\ndocument.cookie\n</SCRIPT>ok", "ok")]
    [InlineData("<!-- tersembunyi -->terlihat", "terlihat")]
    [InlineData("<iframe src=\"https://jahat\"></iframe>aman", "aman")]
    [InlineData("a < b dan c > d", "a < b dan c > d")]
    [InlineData("baris 1\r\nbaris 2\u0007", "baris 1\nbaris 2")]
    public void Isi_disanitasi_menjadi_teks_aman(string input, string expected)
    {
        TaskComment.Sanitize(input).Should().Be(expected);
        TaskComment.Post(NewTask(), Author, input, Now).Body.Should().Be(expected);
    }

    [Fact]
    public void Komentar_yang_hanya_berisi_markup_ditolak()
    {
        ((Action)(() => TaskComment.Post(NewTask(), Author, "<script>alert(1)</script>", Now)))
            .Should().Throw<DomainException>().WithMessage("Isi komentar wajib diisi.");
        ((Action)(() => TaskComment.Post(NewTask(), Author, new string('x', TaskComment.BodyMaxLength + 1), Now)))
            .Should().Throw<DomainException>();
    }

    [Fact]
    public void Mengirim_komentar_memicu_TaskCommented()
    {
        var task = NewTask();
        var comment = TaskComment.Post(task, Author, "Halo", Now);

        comment.DomainEvents.Should().ContainSingle().Which.Should().BeOfType<TaskCommentedDomainEvent>().Which.Should().Match<TaskCommentedDomainEvent>(
            e => e.TaskId == task.PublicId && e.CommentId == comment.PublicId && e.AuthorId == Author && e.PostedAt == Now);
    }

    [Fact]
    public void Penulis_bisa_mengubah_dan_menghapus_dalam_15_menit()
    {
        var comment = TaskComment.Post(NewTask(), Author, "Awal", Now);

        comment.Edit(Author, "Diubah <b>x</b>", Now.AddMinutes(15));
        comment.Body.Should().Be("Diubah x");
        comment.EditedAt.Should().Be(Now.AddMinutes(15));

        comment.Delete(Author, Now.AddMinutes(15));
        comment.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public void Lewat_15_menit_atau_bukan_penulis_ditolak()
    {
        var comment = TaskComment.Post(NewTask(), Author, "Awal", Now);

        ((Action)(() => comment.Edit(Author, "Telat", Now.AddMinutes(15).AddSeconds(1))))
            .Should().Throw<DomainException>().WithMessage("*15 menit*");
        ((Action)(() => comment.Delete(Author, Now.AddMinutes(16)))).Should().Throw<DomainException>();
        ((Action)(() => comment.Edit(Guid.NewGuid(), "Orang lain", Now))).Should().Throw<ForbiddenException>();
        ((Action)(() => comment.Delete(Guid.NewGuid(), Now))).Should().Throw<ForbiddenException>();
        comment.Body.Should().Be("Awal");
    }

    [Fact]
    public void Tugas_terhapus_tidak_bisa_dikomentari()
    {
        var task = NewTask();
        task.Delete();
        ((Action)(() => TaskComment.Post(task, Author, "Halo", Now))).Should().Throw<DomainException>();
    }
}
