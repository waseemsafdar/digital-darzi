using API.Authorization;
using Application.Common;
using Application.ViewModels.Operations;
using Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace API.Controllers;

/// <summary>
/// The shop's production stages. Built-in stages can be renamed, hidden and reordered;
/// the owner can add their own, each working like one built-in stage for automatic
/// order-status moves. Reading is open to every signed-in user of the shop, because the
/// production board, job cards and karigar screens all need the names.
/// </summary>
[ApiController]
[Route("api/production-stages")]
[Authorize]
public class ProductionStagesController : BaseController
{
    private readonly IProductionStageService _service;
    public ProductionStagesController(IProductionStageService service) => _service = service;

    /// <summary>Visible stages in display order. Pass includeHidden=true for the manage view (adds usage counts).</summary>
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] bool includeHidden, CancellationToken ct)
        => ReturnProcessedResponse(await _service.GetAsync(includeHidden, ct));

    [HttpPost]
    [HasPermission(Permissions.MeasurementsConfigure)]
    public async Task<IActionResult> Create([FromBody] CreateProductionStageViewModel vm, CancellationToken ct)
        => ReturnProcessedResponse(await _service.CreateAsync(vm, ct));

    /// <summary>Rename, hide/show, or (custom stages only) change which built-in stage it works like.</summary>
    [HttpPut("{code:int}")]
    [HasPermission(Permissions.MeasurementsConfigure)]
    public async Task<IActionResult> Update(int code, [FromBody] UpdateProductionStageViewModel vm, CancellationToken ct)
        => ReturnProcessedResponse(await _service.UpdateAsync(code, vm, ct));

    [HttpPut("order")]
    [HasPermission(Permissions.MeasurementsConfigure)]
    public async Task<IActionResult> Reorder([FromBody] ReorderProductionStagesViewModel vm, CancellationToken ct)
        => ReturnProcessedResponse(await _service.ReorderAsync(vm, ct));

    /// <summary>Deletes a custom stage nothing uses yet. Built-in or used stages must be hidden instead.</summary>
    [HttpDelete("{code:int}")]
    [HasPermission(Permissions.MeasurementsConfigure)]
    public async Task<IActionResult> Delete(int code, CancellationToken ct) => ReturnProcessedResponse(await _service.DeleteAsync(code, ct));
}
