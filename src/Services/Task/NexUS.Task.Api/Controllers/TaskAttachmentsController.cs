using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NexUS.BuildingBlocks.Common.Results;
using NexUS.Tasks.Application.Attachments;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.Api.Controllers;

/// <summary>
/// Lampiran tugas. Unggah multipart (field <c>file</c>, maks 20 MB; pdf, docx, xlsx, png, jpg dengan isi yang sesuai
/// ekstensi), daftar, dan URL unduh bertanda tangan berumur 5 menit. Rate limit <c>upload</c> diterapkan di API Gateway.
/// </summary>
[ApiController]
[Route("api/v1/tasks/{taskId:guid}/attachments")]
public sealed class TaskAttachmentsController(ISender mediator) : ControllerBase
{
    /// <summary>Batas body request: 20 MB file + ruang untuk boundary dan header multipart.</summary>
    private const long RequestLimit = TaskAttachment.MaxSizeBytes + 1024 * 1024;

    [HttpPost]
    [Authorize(Policy = Policies.TaskUpdate)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(RequestLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = RequestLimit)]
    [ProducesResponseType<TaskAttachmentDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<CreatedAtActionResult> Upload(Guid taskId, IFormFile file, CancellationToken ct)
    {
        // Disalin ke stream yang bisa di-seek (dibaca untuk deteksi tipe lalu diunggah); file > 20 MB sudah ditolak di atas.
        await using var content = new MemoryStream(capacity: (int)Math.Min(file.Length, TaskAttachment.MaxSizeBytes));
        await file.CopyToAsync(content, ct);

        var attachment = await mediator.Send(new UploadTaskAttachmentCommand(taskId, file.FileName, content.Length, content), ct);
        return CreatedAtAction(nameof(List), new { taskId }, attachment);
    }

    [HttpGet]
    [Authorize(Policy = Policies.TaskRead)]
    [ProducesResponseType<PagedResult<TaskAttachmentDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<PagedResult<TaskAttachmentDto>> List(
        Guid taskId, [FromQuery] int page = 1, [FromQuery] int size = PagedResult<TaskAttachmentDto>.DefaultSize, CancellationToken ct = default) =>
        mediator.Send(new ListTaskAttachmentsQuery(taskId, page, size), ct);

    /// <summary>URL unduh bertanda tangan; kedaluwarsa setelah 5 menit.</summary>
    [HttpGet("{attachmentId:guid}/download-url")]
    [Authorize(Policy = Policies.TaskRead)]
    [ProducesResponseType<DownloadUrlDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<DownloadUrlDto> DownloadUrl(Guid taskId, Guid attachmentId, CancellationToken ct) =>
        mediator.Send(new GetAttachmentDownloadUrlQuery(taskId, attachmentId), ct);
}
