using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NexUS.Tasks.Application.Attachments;

namespace NexUS.Tasks.IntegrationTests;

/// <summary>NX-036: lampiran tugas ke object storage S3-compatible (RustFS) sungguhan.</summary>
[Collection(OracleCollection.Name)]
[Trait("Category", "Oracle")]
public class TaskAttachmentEndpointTests(OracleTaskFixture fixture)
{
    private const long A = OracleTaskFixture.TenantA;

    private sealed record TaskBody(Guid Id);

    private sealed record AttachmentBody(Guid Id, string FileName, long SizeBytes, string ContentType);

    private sealed record Page(List<AttachmentBody> Items, long TotalCount);

    private sealed record UrlBody(string Url, DateTimeOffset ExpiresAt);

    private static readonly byte[] PdfBytes = "%PDF-1.7\nisi dokumen uji\n%%EOF"u8.ToArray();

    private async Task<(HttpClient Client, Guid Project, Guid Task)> NewTaskAsync()
    {
        var user = fixture.NewUser(A);
        var project = await fixture.SeedProjectAsync(A, members: (user, "MEMBER"));
        var client = fixture.ClientAs(A, user);
        var response = await client.PostAsJsonAsync("/api/v1/tasks", new { projectId = project, title = "Tugas lampiran" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (client, project, (await response.Content.ReadFromJsonAsync<TaskBody>())!.Id);
    }

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid task, string fileName, byte[] bytes)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf"); // Content-Type klien tidak dipercaya
        form.Add(file, "file", fileName);
        return client.PostAsync($"/api/v1/tasks/{task}/attachments", form);
    }

    [Fact]
    public async Task Unggah_daftar_dan_unduh_lewat_URL_bertanda_tangan()
    {
        var (client, _, task) = await NewTaskAsync();

        var response = await UploadAsync(client, task, "laporan akhir.pdf", PdfBytes);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var attachment = (await response.Content.ReadFromJsonAsync<AttachmentBody>())!;
        attachment.Should().Match<AttachmentBody>(a => a.FileName == "laporan akhir.pdf" && a.SizeBytes == PdfBytes.Length && a.ContentType == "application/pdf");

        var key = (string)(await fixture.ScalarAsync("SELECT STORAGE_KEY FROM TASK_ATTACHMENTS WHERE PUBLIC_ID = :id", OracleTaskFixture.Raw("id", attachment.Id)))!;
        key.Should().NotContain("laporan", "nama acak di storage");

        (await client.GetFromJsonAsync<Page>($"/api/v1/tasks/{task}/attachments"))!.Items.Select(a => a.Id).Should().Equal(attachment.Id);

        var url = (await client.GetFromJsonAsync<UrlBody>($"/api/v1/tasks/{task}/attachments/{attachment.Id}/download-url"))!;
        url.ExpiresAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(5), TimeSpan.FromSeconds(30));
        url.Url.Should().Contain("X-Amz-Expires=300", "berlaku 5 menit");

        using var http = new HttpClient();
        var download = await http.GetAsync(url.Url);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        (await download.Content.ReadAsByteArrayAsync()).Should().Equal(PdfBytes);
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
    }

    [Fact]
    public async Task URL_unduh_kedaluwarsa()
    {
        var (client, _, task) = await NewTaskAsync();
        var attachment = (await (await UploadAsync(client, task, "a.pdf", PdfBytes)).Content.ReadFromJsonAsync<AttachmentBody>())!;
        var key = (string)(await fixture.ScalarAsync("SELECT STORAGE_KEY FROM TASK_ATTACHMENTS WHERE PUBLIC_ID = :id", OracleTaskFixture.Raw("id", attachment.Id)))!;

        // Storage yang sama dengan endpoint, tetapi umur URL dipendekkan agar kedaluwarsa bisa diuji tanpa menunggu 5 menit.
        var storage = fixture.Factory.Services.GetRequiredService<IFileStorage>();
        var shortLived = storage.GetDownloadUrl(key, "a.pdf", "application/pdf", DateTimeOffset.UtcNow.AddSeconds(5));
        using var http = new HttpClient();
        (await http.GetAsync(shortLived)).StatusCode.Should().Be(HttpStatusCode.OK);

        await Task.Delay(TimeSpan.FromSeconds(8));
        (await http.GetAsync(shortLived)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "URL sudah kedaluwarsa");
    }

    [Fact]
    public async Task Tipe_palsu_tipe_lain_dan_file_lebih_dari_20_MB_ditolak()
    {
        var (client, _, task) = await NewTaskAsync();
        byte[] exe = [(byte)'M', (byte)'Z', 0x90, 0, 3, 0, 0, 0, 4, 0, 0, 0];

        var fake = await UploadAsync(client, task, "invoice.pdf", exe);
        fake.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "ekstensi .pdf berisi .exe");
        (await fake.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail.Should().Contain("pdf, png, jpg, docx, xlsx");

        (await UploadAsync(client, task, "laporan.exe", PdfBytes)).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "ekstensi tidak cocok");

        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true)) archive.CreateEntry("payload.exe");
        (await UploadAsync(client, task, "data.docx", zip.ToArray())).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "ZIP biasa");

        var big = new byte[20 * 1024 * 1024 + 1];
        PdfBytes.CopyTo(big, 0);
        var tooBig = await UploadAsync(client, task, "besar.pdf", big);
        tooBig.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.RequestEntityTooLarge);

        Convert.ToInt32(await fixture.ScalarAsync(
            "SELECT COUNT(*) FROM TASK_ATTACHMENTS a JOIN TASKS t ON t.ID = a.TASK_ID WHERE t.PUBLIC_ID = :id",
            OracleTaskFixture.Raw("id", task))).Should().Be(0);
    }

    [Fact]
    public async Task Bukan_anggota_tidak_bisa_melihat_dan_pengamat_tidak_bisa_mengunggah()
    {
        var (client, project, task) = await NewTaskAsync();
        var attachment = (await (await UploadAsync(client, task, "a.pdf", PdfBytes)).Content.ReadFromJsonAsync<AttachmentBody>())!;

        var outsider = fixture.ClientAs(A, fixture.NewUser(A));
        (await outsider.GetAsync($"/api/v1/tasks/{task}/attachments/{attachment.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var viewer = fixture.NewUser(A);
        await fixture.AddMemberAsync(A, project, viewer, "VIEWER");
        var viewerClient = fixture.ClientAs(A, viewer);
        (await viewerClient.GetAsync($"/api/v1/tasks/{task}/attachments")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await UploadAsync(viewerClient, task, "b.pdf", PdfBytes)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
