using System.Globalization;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NexUS.BuildingBlocks.Common.Results;
using NexUS.Tasks.Application.Tasks;

namespace NexUS.Tasks.Api.Controllers;

public sealed record TaskCommentRequest(string Body);

/// <summary>
/// Komentar tugas. Anggota proyek bisa membaca; anggota bukan pengamat bisa menulis. Isi disimpan sebagai teks biasa
/// (markup HTML dibuang). Mengubah/menghapus hanya oleh penulis dalam 15 menit sejak dikirim.
/// </summary>
[ApiController]
[Route("api/v1/tasks/{taskId:guid}/comments")]
public sealed class TaskCommentsController(ISender mediator) : ControllerBase
{
    /// <summary>Komentar tugas, urut waktu kirim (lama ke baru), dengan paging.</summary>
    [HttpGet]
    [Authorize(Policy = Policies.TaskRead)]
    [ProducesResponseType<PagedResult<TaskCommentDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<PagedResult<TaskCommentDto>> List(
        Guid taskId, [FromQuery] int page = 1, [FromQuery] int size = PagedResult<TaskCommentDto>.DefaultSize, CancellationToken ct = default) =>
        mediator.Send(new ListTaskCommentsQuery(taskId, page, size), ct);

    [HttpGet("{commentId:guid}")]
    [Authorize(Policy = Policies.TaskRead)]
    [ProducesResponseType<TaskCommentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<TaskCommentDto> Get(Guid taskId, Guid commentId, CancellationToken ct) =>
        WithEtag(await mediator.Send(new GetTaskCommentQuery(taskId, commentId), ct));

    [HttpPost]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType<TaskCommentDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<CreatedAtActionResult> Post(Guid taskId, TaskCommentRequest request, CancellationToken ct)
    {
        var comment = WithEtag(await mediator.Send(new PostTaskCommentCommand(taskId, request.Body), ct));
        return CreatedAtAction(nameof(Get), new { taskId, commentId = comment.Id }, comment);
    }

    /// <summary>Mengubah isi komentar (penulis, dalam 15 menit). Wajib header <c>If-Match</c>.</summary>
    [HttpPut("{commentId:guid}")]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType<TaskCommentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<TaskCommentDto> Edit(Guid taskId, Guid commentId, TaskCommentRequest request, CancellationToken ct) =>
        WithEtag(await mediator.Send(new EditTaskCommentCommand(taskId, commentId, request.Body, RequireIfMatch()), ct));

    /// <summary>Menghapus komentar (penulis, dalam 15 menit). Wajib header <c>If-Match</c>.</summary>
    [HttpDelete("{commentId:guid}")]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Delete(Guid taskId, Guid commentId, CancellationToken ct)
    {
        await mediator.Send(new DeleteTaskCommentCommand(taskId, commentId, RequireIfMatch()), ct);
        return NoContent();
    }

    private long RequireIfMatch()
    {
        var raw = Request.Headers.IfMatch.ToString().Trim();
        if (raw.StartsWith("W/", StringComparison.Ordinal)) raw = raw[2..];
        if (long.TryParse(raw.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version)) return version;

        throw new ValidationException([new ValidationFailure("If-Match", "Header If-Match berisi versi data (rowVersion) wajib diisi.")]);
    }

    private TaskCommentDto WithEtag(TaskCommentDto comment)
    {
        Response.Headers.ETag = $"\"{comment.RowVersion.ToString(CultureInfo.InvariantCulture)}\"";
        return comment;
    }
}
