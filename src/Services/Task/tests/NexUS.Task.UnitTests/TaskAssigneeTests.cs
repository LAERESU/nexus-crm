using FluentAssertions;
using NexUS.BuildingBlocks.Common.Exceptions;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.UnitTests;

public class TaskAssigneeTests
{
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static TaskItem NewTask()
    {
        var task = TaskItem.Create(7, Guid.NewGuid(), null, "Tugas", null, TaskPriority.Medium, null, Guid.NewGuid());
        task.PopDomainEvents();
        return task;
    }

    [Fact]
    public void Mengganti_assignee_menambah_yang_baru_dan_melepas_yang_lama()
    {
        var task = NewTask();
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        task.SetAssignees([a, b], Actor, Now).Should().Equal(a, b);
        task.AssigneeIds.Should().Equal(a, b);
        task.DomainEvents.OfType<TaskAssignedDomainEvent>().Select(e => e.UserId).Should().Equal(a, b);
        task.HasChildChanges().Should().BeTrue("versi tugas ikut naik");
        task.PopDomainEvents();
        task.AcceptChildChanges();

        task.SetAssignees([b, c], Actor, Now).Should().Equal(c);
        task.AssigneeIds.Should().BeEquivalentTo([b, c]);
        task.DomainEvents.OfType<TaskAssignedDomainEvent>().Should().ContainSingle().Which.UserId.Should().Be(c);
        task.DomainEvents.OfType<TaskUnassignedDomainEvent>().Should().ContainSingle().Which.Should().Match<TaskUnassignedDomainEvent>(
            e => e.UserId == a && e.UnassignedBy == Actor);
    }

    [Fact]
    public void Daftar_yang_sama_tidak_mengubah_apa_pun()
    {
        var task = NewTask();
        var a = Guid.NewGuid();
        task.SetAssignees([a], Actor, Now);
        task.PopDomainEvents();
        task.AcceptChildChanges();

        task.SetAssignees([a, a], Actor, Now).Should().BeEmpty();
        task.DomainEvents.Should().BeEmpty();
        task.HasChildChanges().Should().BeFalse();
    }

    [Fact]
    public void Daftar_kosong_melepas_semua()
    {
        var task = NewTask();
        task.SetAssignees([Guid.NewGuid()], Actor, Now);
        task.AcceptChildChanges();

        task.SetAssignees([], Actor, Now);

        task.AssigneeIds.Should().BeEmpty();
        task.HasChildChanges().Should().BeTrue();
    }

    [Fact]
    public void Lebih_dari_20_assignee_atau_id_kosong_ditolak()
    {
        var task = NewTask();

        ((Action)(() => task.SetAssignees(Enumerable.Range(0, 21).Select(_ => Guid.NewGuid()).ToList(), Actor, Now)))
            .Should().Throw<DomainException>().WithMessage("*maksimal 20*");
        ((Action)(() => task.SetAssignees([Guid.Empty], Actor, Now))).Should().Throw<DomainException>();
        task.SetAssignees(Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToList(), Actor, Now).Should().HaveCount(20);
    }

    [Fact]
    public void Tugas_terhapus_tidak_bisa_diubah_assignee_nya()
    {
        var task = NewTask();
        task.Delete();
        ((Action)(() => task.SetAssignees([Guid.NewGuid()], Actor, Now))).Should().Throw<DomainException>();
    }
}
