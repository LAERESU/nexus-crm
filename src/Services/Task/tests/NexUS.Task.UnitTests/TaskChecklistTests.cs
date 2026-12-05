using FluentAssertions;
using NexUS.BuildingBlocks.Common.Exceptions;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.UnitTests;

public class TaskChecklistTests
{
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static TaskItem NewTask() => TaskItem.Create(7, Guid.NewGuid(), null, "Tugas", null, TaskPriority.Medium, null, Guid.NewGuid());

    [Fact]
    public void Item_ditambah_di_akhir_dengan_urutan_rapat()
    {
        var task = NewTask();
        var a = task.AddChecklistItem("Satu", Actor, Now);
        var b = task.AddChecklistItem(" <b>Dua</b>\nbaris ", Actor, Now);

        task.Checklist.Select(i => (i.Text, i.SortOrder)).Should().Equal(("Satu", 1), ("Dua baris", 2));
        task.HasChildChanges().Should().BeTrue("versi tugas ikut naik");
        a.IsDone.Should().BeFalse();
        b.SopStepId.Should().BeNull();
    }

    [Fact]
    public void Mencentang_mencatat_pengubah_dan_waktu_lalu_batal_mengosongkan()
    {
        var task = NewTask();
        var item = task.AddChecklistItem("Satu", Actor, Now);

        task.SetChecklistItemDone(item.PublicId, true, Actor, Now);
        item.Should().Match<TaskChecklistItem>(i => i.IsDone && i.DoneBy == Actor && i.DoneAt == Now);

        task.AcceptChildChanges();
        task.SetChecklistItemDone(item.PublicId, true, Guid.NewGuid(), Now.AddHours(1));
        item.DoneBy.Should().Be(Actor, "mencentang ulang tidak menimpa pencatatan");
        task.HasChildChanges().Should().BeFalse();

        task.SetChecklistItemDone(item.PublicId, false, Actor, Now);
        item.Should().Match<TaskChecklistItem>(i => !i.IsDone && i.DoneBy == null && i.DoneAt == null);
    }

    [Fact]
    public void Urutan_ulang_harus_memuat_semua_item_tepat_sekali()
    {
        var task = NewTask();
        var (a, b, c) = (task.AddChecklistItem("A", Actor, Now), task.AddChecklistItem("B", Actor, Now), task.AddChecklistItem("C", Actor, Now));

        task.ReorderChecklist([c.PublicId, a.PublicId, b.PublicId], Actor, Now);
        task.Checklist.Select(i => i.Text).Should().Equal("C", "A", "B");
        task.Checklist.Select(i => i.SortOrder).Should().Equal(1, 2, 3);

        ((Action)(() => task.ReorderChecklist([a.PublicId, b.PublicId], Actor, Now))).Should().Throw<DomainException>("item hilang");
        ((Action)(() => task.ReorderChecklist([a.PublicId, a.PublicId, b.PublicId], Actor, Now))).Should().Throw<DomainException>("berulang");
        ((Action)(() => task.ReorderChecklist([a.PublicId, b.PublicId, Guid.NewGuid()], Actor, Now))).Should().Throw<DomainException>("tidak dikenal");
    }

    [Fact]
    public void Hapus_merapatkan_urutan_dan_item_tidak_dikenal_404()
    {
        var task = NewTask();
        var (a, b, c) = (task.AddChecklistItem("A", Actor, Now), task.AddChecklistItem("B", Actor, Now), task.AddChecklistItem("C", Actor, Now));

        task.RemoveChecklistItem(b.PublicId, Actor, Now);

        task.Checklist.Select(i => (i.Text, i.SortOrder)).Should().Equal(("A", 1), ("C", 2));
        ((Action)(() => task.RemoveChecklistItem(b.PublicId, Actor, Now))).Should().Throw<NotFoundException>();
        ((Action)(() => task.SetChecklistItemDone(Guid.NewGuid(), true, Actor, Now))).Should().Throw<NotFoundException>();
        _ = (a, c);
    }

    [Fact]
    public void Setiap_perubahan_memicu_event_checklist()
    {
        var task = NewTask();
        task.PopDomainEvents();
        var (a, b) = (task.AddChecklistItem("A", Actor, Now), task.AddChecklistItem("B", Actor, Now));
        task.SetChecklistItemDone(a.PublicId, true, Actor, Now);
        task.SetChecklistItemDone(a.PublicId, true, Actor, Now); // tidak berubah, tanpa event
        task.ReorderChecklist([b.PublicId, a.PublicId], Actor, Now);
        task.RemoveChecklistItem(b.PublicId, Actor, Now);

        task.DomainEvents.OfType<TaskChecklistChangedDomainEvent>().Select(e => e.Action)
            .Should().Equal("added", "added", "checked", "reordered", "removed");
    }

    [Fact]
    public void Batas_100_item_teks_kosong_dan_tugas_terhapus_ditolak()
    {
        var task = NewTask();
        for (var i = 0; i < TaskItem.MaxChecklistItems; i++) task.AddChecklistItem($"Item {i}", Actor, Now);
        ((Action)(() => task.AddChecklistItem("Lebih", Actor, Now))).Should().Throw<DomainException>().WithMessage("*100*");

        ((Action)(() => NewTask().AddChecklistItem("<script>x</script>", Actor, Now))).Should().Throw<DomainException>();
        var deleted = NewTask();
        deleted.Delete();
        ((Action)(() => deleted.AddChecklistItem("A", Actor, Now))).Should().Throw<DomainException>();
    }
}
