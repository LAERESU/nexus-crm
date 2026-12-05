using System.Net;
using System.Net.Http.Json;
using FluentAssertions;

namespace NexUS.Tasks.IntegrationTests;

/// <summary>NX-037: checklist tugas.</summary>
[Collection(OracleCollection.Name)]
[Trait("Category", "Oracle")]
public class TaskChecklistEndpointTests(OracleTaskFixture fixture)
{
    private const long A = OracleTaskFixture.TenantA;

    private sealed record TaskBody(Guid Id, long RowVersion);

    private sealed record ItemBody(Guid Id, string Text, int SortOrder, bool IsDone, Guid? DoneBy, DateTimeOffset? DoneAt, long TaskRowVersion);

    private sealed record Page(List<ItemBody> Items, long TotalCount);

    private async Task<(HttpClient Client, Guid User, Guid Project, Guid Task)> NewTaskAsync()
    {
        var user = fixture.NewUser(A);
        var project = await fixture.SeedProjectAsync(A, members: (user, "MEMBER"));
        var client = fixture.ClientAs(A, user);
        var response = await client.PostAsJsonAsync("/api/v1/tasks", new { projectId = project, title = "Tugas checklist" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (client, user, project, (await response.Content.ReadFromJsonAsync<TaskBody>())!.Id);
    }

    private static Task<HttpResponseMessage> Order(HttpClient client, Guid task, long ifMatch, params Guid[] itemIds)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/tasks/{task}/checklist/order") { Content = JsonContent.Create(new { itemIds }) };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{ifMatch}\"");
        return client.SendAsync(request);
    }

    private static async Task<ItemBody> AddAsync(HttpClient client, Guid task, string text)
    {
        var response = await client.PostAsJsonAsync($"/api/v1/tasks/{task}/checklist", new { text });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ItemBody>())!;
    }

    [Fact]
    public async Task Urutan_item_bertahan_setelah_dimuat_ulang()
    {
        var (client, user, _, task) = await NewTaskAsync();
        var a = await AddAsync(client, task, "Siapkan data");
        var b = await AddAsync(client, task, "Review");
        var c = await AddAsync(client, task, "Kirim");

        (await client.PutAsJsonAsync($"/api/v1/tasks/{task}/checklist/order", new { itemIds = new[] { c.Id, a.Id, b.Id } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "If-Match wajib untuk urutan ulang");
        (await Order(client, task, a.TaskRowVersion, b.Id, a.Id, c.Id)).StatusCode.Should().Be(HttpStatusCode.Conflict, "tampilan basi");
        var reordered = await Order(client, task, c.TaskRowVersion, c.Id, a.Id, b.Id);
        reordered.StatusCode.Should().Be(HttpStatusCode.OK, await reordered.Content.ReadAsStringAsync());

        // "Reload": permintaan baru dari klien lain membaca urutan dari database.
        var reloaded = (await fixture.ClientAs(A, user).GetFromJsonAsync<Page>($"/api/v1/tasks/{task}/checklist"))!;
        reloaded.Items.Select(i => i.Text).Should().Equal("Kirim", "Siapkan data", "Review");
        reloaded.Items.Select(i => i.SortOrder).Should().Equal(1, 2, 3);

        (await client.DeleteAsync($"/api/v1/tasks/{task}/checklist/{a.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<Page>($"/api/v1/tasks/{task}/checklist"))!.Items.Select(i => (i.Text, i.SortOrder))
            .Should().Equal(("Kirim", 1), ("Review", 2));

        var etag = long.Parse((await client.GetAsync($"/api/v1/tasks/{task}/checklist")).Headers.ETag!.Tag.Trim('"'));
        (await Order(client, task, etag, c.Id)).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "item hilang dari urutan");
        (await client.GetFromJsonAsync<Page>($"/api/v1/tasks/{task}/checklist?page=2&size=1"))!.Items.Select(i => i.Text).Should().Equal("Review");
    }

    [Fact]
    public async Task Item_yang_dicentang_mencatat_DONE_BY_dan_DONE_AT()
    {
        var (client, user, _, task) = await NewTaskAsync();
        var item = await AddAsync(client, task, "Uji");

        var done = (await (await client.PatchAsJsonAsync($"/api/v1/tasks/{task}/checklist/{item.Id}", new { isDone = true }))
            .Content.ReadFromJsonAsync<ItemBody>())!;
        done.IsDone.Should().BeTrue();
        done.DoneBy.Should().Be(user);
        done.DoneAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        Convert.ToInt32(await fixture.ScalarAsync(
            "SELECT COUNT(*) FROM TASK_CHECKLIST_ITEMS WHERE PUBLIC_ID = :id AND IS_DONE = 1 AND DONE_BY = :u AND DONE_AT IS NOT NULL",
            OracleTaskFixture.Raw("id", item.Id), OracleTaskFixture.Raw("u", user))).Should().Be(1);

        var undone = (await (await client.PatchAsJsonAsync($"/api/v1/tasks/{task}/checklist/{item.Id}", new { isDone = false }))
            .Content.ReadFromJsonAsync<ItemBody>())!;
        undone.Should().Match<ItemBody>(i => !i.IsDone && i.DoneBy == null && i.DoneAt == null);

        (await client.PatchAsJsonAsync($"/api/v1/tasks/{task}/checklist/{item.Id}", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PatchAsJsonAsync($"/api/v1/tasks/{task}/checklist/{Guid.NewGuid()}", new { isDone = true })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Perubahan_checklist_menaikkan_versi_tugas()
    {
        var (client, _, _, task) = await NewTaskAsync();
        var before = (await client.GetFromJsonAsync<TaskBody>($"/api/v1/tasks/{task}"))!.RowVersion;

        var item = await AddAsync(client, task, "A");

        item.TaskRowVersion.Should().Be(before + 1);
        var response = await client.PatchAsJsonAsync($"/api/v1/tasks/{task}/checklist/{item.Id}", new { isDone = true });
        response.Headers.ETag!.Tag.Should().Be($"\"{before + 2}\"", "ETag berisi versi tugas terbaru");
        (await client.GetFromJsonAsync<TaskBody>($"/api/v1/tasks/{task}"))!.RowVersion.Should().Be(before + 2);
    }

    [Fact]
    public async Task Pengamat_hanya_membaca_dan_bukan_anggota_ditolak()
    {
        var (client, _, project, task) = await NewTaskAsync();
        await AddAsync(client, task, "A");

        var viewer = fixture.NewUser(A);
        await fixture.AddMemberAsync(A, project, viewer, "VIEWER");
        var viewerClient = fixture.ClientAs(A, viewer);
        (await viewerClient.GetFromJsonAsync<Page>($"/api/v1/tasks/{task}/checklist"))!.TotalCount.Should().Be(1);
        (await viewerClient.PostAsJsonAsync($"/api/v1/tasks/{task}/checklist", new { text = "B" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await fixture.ClientAs(A, fixture.NewUser(A)).GetAsync($"/api/v1/tasks/{task}/checklist")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
