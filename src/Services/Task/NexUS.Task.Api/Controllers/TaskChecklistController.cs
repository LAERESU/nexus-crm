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
/// Checklist tugas (maks 100 item). Setiap perubahan menaikkan versi tugas: dua perubahan bersamaan atas tugas yang sama
/// membuat yang kedua 409, sehingga tidak ada perubahan yang tertimpa diam-diam.
/// </summary>
[ApiController]
[Route("api/v1/tasks/{taskId:guid}/checklist")]
public sealed class TaskChecklistController(ISender mediator) : ControllerBase
{
    /// <summary>Semua item checklist berurutan (selalu satu halaman karena dibatasi 100 item).</summary>
    [HttpGet]
    [Authorize(Policy = Policies.TaskRead)]
    [ProducesResponseType<PagedResult<ChecklistItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<PagedResult<ChecklistItemDto>> List(Guid taskId, CancellationToken ct) => mediator.Send(new GetChecklistQuery(taskId), ct);

    /// <summary>Menambah item di akhir checklist.</summary>
    [HttpPost]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType<ChecklistItemDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<CreatedAtActionResult> Add(Guid taskId, AddChecklistItemRequest request, CancellationToken ct)
    {
        var item = await mediator.Send(new AddChecklistItemCommand(taskId, request.Text), ct);
        return CreatedAtAction(nameof(List), new { taskId }, item);
    }

    /// <summary>Mencentang (<c>isDone: true</c>, mencatat pengubah dan waktu) atau membatalkan centang.</summary>
    [HttpPatch("{itemId:guid}")]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType<ChecklistItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<ChecklistItemDto> SetDone(Guid taskId, Guid itemId, SetChecklistItemDoneRequest request, CancellationToken ct) =>
        mediator.Send(new SetChecklistItemDoneCommand(taskId, itemId, request.IsDone), ct);

    /// <summary>Mengurutkan ulang; <c>itemIds</c> harus memuat semua item tepat satu kali (selain itu 422).</summary>
    [HttpPut("order")]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType<PagedResult<ChecklistItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public Task<PagedResult<ChecklistItemDto>> Reorder(Guid taskId, ReorderChecklistRequest request, CancellationToken ct) =>
        mediator.Send(new ReorderChecklistCommand(taskId, request.ItemIds), ct);

    [HttpDelete("{itemId:guid}")]
    [Authorize(Policy = Policies.TaskUpdate)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Remove(Guid taskId, Guid itemId, CancellationToken ct)
    {
        await mediator.Send(new RemoveChecklistItemCommand(taskId, itemId), ct);
        return NoContent();
    }
}
