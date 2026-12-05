using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;

namespace NexUS.Tasks.IntegrationTests;

/// <summary>NX-034: <c>PUT /api/v1/tasks/{id}/assignees</c> dengan validasi keanggotaan (read model + Project Service).</summary>
[Collection(OracleCollection.Name)]
[Trait("Category", "Oracle")]
public class TaskAssigneeEndpointTests(OracleTaskFixture fixture)
{
    private const long A = OracleTaskFixture.TenantA;

    private sealed record TaskBody(Guid Id, List<Guid> AssigneeIds, long RowVersion);

    private sealed record Page(List<TaskBody> Items, long TotalCount);

    private async Task<(HttpClient Client, Guid Manager, Guid Project, TaskBody Task)> NewTaskAsync()
    {
        var manager = fixture.NewUser(A);
        var project = await fixture.SeedProjectAsync(A, members: (manager, "MANAGER"));
        var client = fixture.ClientAs(A, manager);
        var response = await client.PostAsJsonAsync("/api/v1/tasks", new { projectId = project, title = "Tugas assignee" });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (client, manager, project, (await response.Content.ReadFromJsonAsync<TaskBody>())!);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, TaskBody task, long rowVersion, params Guid[] userIds)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/tasks/{task.Id}/assignees") { Content = JsonContent.Create(new { userIds }) };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{rowVersion}\"");
        return client.SendAsync(request);
    }

    [Fact]
    public async Task Anggota_proyek_bisa_ditugaskan_dan_diganti()
    {
        var (client, manager, project, task) = await NewTaskAsync();
        var member = Guid.NewGuid();
        await fixture.AddMemberAsync(A, project, member, "MEMBER");

        var response = await PutAsync(client, task, task.RowVersion, manager, member);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = (await response.Content.ReadFromJsonAsync<TaskBody>())!;
        body.AssigneeIds.Should().BeEquivalentTo([manager, member]);
        body.RowVersion.Should().Be(task.RowVersion + 1);

        var replaced = (await (await PutAsync(client, task, body.RowVersion, member)).Content.ReadFromJsonAsync<TaskBody>())!;
        replaced.AssigneeIds.Should().Equal(member);

        (await PutAsync(client, task, task.RowVersion, manager)).StatusCode.Should().Be(HttpStatusCode.Conflict, "If-Match basi");
        var page = await client.GetFromJsonAsync<Page>($"/api/v1/tasks?projectId={project}&assigneeId={member}");
        page!.Items.Select(t => t.Id).Should().Equal(task.Id);
        (await client.GetFromJsonAsync<Page>($"/api/v1/tasks?projectId={project}&assigneeId={manager}"))!.Items.Should().BeEmpty("sudah dilepas");
    }

    [Fact]
    public async Task Bukan_anggota_atau_pengamat_dijawab_422()
    {
        var (client, _, project, task) = await NewTaskAsync();
        var outsider = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        await fixture.AddMemberAsync(A, project, viewer, "VIEWER");

        foreach (var user in new[] { outsider, viewer })
        {
            var response = await PutAsync(client, task, task.RowVersion, user);
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await response.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail.Should().Contain(user.ToString());
        }

        Convert.ToInt32(await fixture.ScalarAsync(
            "SELECT COUNT(*) FROM TASK_ASSIGNEES a JOIN TASKS t ON t.ID = a.TASK_ID WHERE t.PUBLIC_ID = :id",
            OracleTaskFixture.Raw("id", task.Id))).Should().Be(0);
    }

    [Fact]
    public async Task Anggota_yang_belum_tercatat_di_read_model_divalidasi_ke_Project_Service()
    {
        var (client, _, project, task) = await NewTaskAsync();
        var newMember = Guid.NewGuid();
        fixture.ProjectService.AddMember(project, newMember); // MemberAdded belum tiba di Task Service

        var response = await PutAsync(client, task, task.RowVersion, newMember);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<TaskBody>())!.AssigneeIds.Should().Equal(newMember);
    }

    [Fact]
    public async Task Project_Service_mati_validasi_tetap_jalan_dari_read_model()
    {
        var (client, manager, project, task) = await NewTaskAsync();
        var outsider = Guid.NewGuid();
        fixture.ProjectService.Down = true;
        try
        {
            var calls = fixture.ProjectService.Calls;
            (await PutAsync(client, task, task.RowVersion, outsider)).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity,
                "Project Service tidak bisa memastikan, read model berkata bukan anggota");
            (fixture.ProjectService.Calls - calls).Should().BeGreaterThan(1, "retry Polly");

            var response = await PutAsync(client, task, task.RowVersion, manager);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "anggota di read model tidak butuh Project Service");
        }
        finally
        {
            fixture.ProjectService.Down = false;
        }
    }

    [Fact]
    public async Task Jawaban_Project_Service_ditolak_atau_rusak_kembali_ke_read_model_dan_anggota_nonaktif_ditolak()
    {
        var (client, _, project, task) = await NewTaskAsync();
        var pending = Guid.NewGuid();
        fixture.ProjectService.AddMember(project, pending);

        foreach (var answer in new[] { (HttpStatusCode.Forbidden, "{}"), (HttpStatusCode.OK, "<html>bukan json</html>"), (HttpStatusCode.OK, "{}") })
        {
            fixture.ProjectService.Override = answer;
            try
            {
                (await PutAsync(client, task, task.RowVersion, pending)).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, $"{answer}");
            }
            finally
            {
                fixture.ProjectService.Override = null;
            }
        }

        var inactive = Guid.NewGuid();
        fixture.ProjectService.AddMember(project, inactive, isActive: false);
        (await PutAsync(client, task, task.RowVersion, inactive)).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "nonaktif");
    }

    [Fact]
    public async Task Tanpa_field_userIds_ditolak_400_bukan_melepas_semua()
    {
        var (client, manager, _, task) = await NewTaskAsync();
        var assigned = (await (await PutAsync(client, task, task.RowVersion, manager)).Content.ReadFromJsonAsync<TaskBody>())!;

        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/tasks/{task.Id}/assignees") { Content = JsonContent.Create(new { assigneeIds = new[] { manager } }) };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{assigned.RowVersion}\"");
        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetFromJsonAsync<TaskBody>($"/api/v1/tasks/{task.Id}"))!.AssigneeIds.Should().Equal(manager);
    }

    [Fact]
    public async Task Lebih_dari_20_assignee_dan_tanpa_If_Match_ditolak_400()
    {
        var (client, _, _, task) = await NewTaskAsync();

        (await PutAsync(client, task, task.RowVersion, Enumerable.Range(0, 21).Select(_ => Guid.NewGuid()).ToArray()))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PutAsJsonAsync($"/api/v1/tasks/{task.Id}/assignees", new { userIds = Array.Empty<Guid>() }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
