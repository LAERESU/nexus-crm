using System.Globalization;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NexUS.BuildingBlocks.Common.Results;
using NexUS.Tasks.Application.Tasks;

namespace NexUS.Tasks.Api.Controllers;

public sealed record AddChecklistItemRequest(string Text);

public sealed record SetChecklistItemDoneRequest(bool? IsDone);

public sealed record ReorderChecklistRequest(List<Guid>? ItemIds);

/// <summary>
/// Checklist tugas (maks 100 item). Setiap perubahan menaikkan versi tugas; response membawa header <c>ETag</c> berisi
/// versi tugas terbaru. Header <c>If-Match</c> (versi tugas) opsional untuk tambah/centang/hapus dan wajib untuk urutan
/// ulang; versi basi → 409.
/// </summary>
[ApiController]
[Route("api/v1/tasks/{taskId:guid}/checklist")]
public sealed class TaskChecklistController(ISender mediator) : ControllerBase
{
    /// <summary>Item checklist berurutan, dengan paging (bawaan satu halaman berisi semua, karena maks 100 item).</summary>
    [HttpGet]
    [Authorize(Policy = Policies.TaskRead)]
    [ProducesResponseType<PagedResult<ChecklistItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<PagedResult<ChecklistItemDto>> List(
        Guid taskId, [FromQuery] int page = 1, [FromQuery] int size = PagedResult<ChecklistItemDto>.MaxSize, CancellationToken ct = default) =>
        WithEtag(await mediator.Send(new GetChecklistQuery(taskId, page, size), ct));

    /// <summary>Menambah item di akhir checklist.</summary>
    [HttpPost]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType<ChecklistItemDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<CreatedAtActionResult> Add(Guid taskId, AddChecklistItemRequest request, CancellationToken ct)
    {
        var item = WithEtag(await mediator.Send(new AddChecklistItemCommand(taskId, request.Text, OptionalIfMatch()), ct));
        return CreatedAtAction(nameof(List), new { taskId }, item);
    }

    /// <summary>Mencentang (<c>isDone: true</c>, mencatat pengubah dan waktu) atau membatalkan centang.</summary>
    [HttpPatch("{itemId:guid}")]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType<ChecklistItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ChecklistItemDto> SetDone(Guid taskId, Guid itemId, SetChecklistItemDoneRequest request, CancellationToken ct) =>
        WithEtag(await mediator.Send(new SetChecklistItemDoneCommand(taskId, itemId, request.IsDone, OptionalIfMatch()), ct));

    /// <summary>Mengurutkan ulang; <c>itemIds</c> harus memuat semua item tepat satu kali (selain itu 422). Wajib <c>If-Match</c>.</summary>
    [HttpPut("order")]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType<PagedResult<ChecklistItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<PagedResult<ChecklistItemDto>> Reorder(Guid taskId, ReorderChecklistRequest request, CancellationToken ct) =>
        WithEtag(await mediator.Send(new ReorderChecklistCommand(taskId, request.ItemIds,
            OptionalIfMatch() ?? throw new ValidationException([new ValidationFailure("If-Match", "Header If-Match berisi versi tugas wajib diisi.")])), ct));

    /// <summary>Menghapus item; urutan sisanya dirapatkan.</summary>
    [HttpDelete("{itemId:guid}")]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Remove(Guid taskId, Guid itemId, CancellationToken ct)
    {
        SetEtag(await mediator.Send(new RemoveChecklistItemCommand(taskId, itemId, OptionalIfMatch()), ct));
        return NoContent();
    }

    private long? OptionalIfMatch()
    {
        if (Request.Headers.IfMatch.Count == 0) return null;
        var raw = Request.Headers.IfMatch.ToString().Trim();
        if (raw == "*") return null;
        if (raw.StartsWith("W/", StringComparison.Ordinal)) raw = raw[2..];
        if (long.TryParse(raw.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version)) return version;

        throw new ValidationException([new ValidationFailure("If-Match", "Header If-Match harus berisi versi tugas (rowVersion).")]);
    }

    private T WithEtag<T>(ChecklistResult<T> result)
    {
        SetEtag(result.TaskRowVersion);
        return result.Value;
    }

    private void SetEtag(long taskRowVersion) => Response.Headers.ETag = $"\"{taskRowVersion.ToString(CultureInfo.InvariantCulture)}\"";
}
