using API.Authorization;
using Application.Common;
using Application.Interfaces.Services;
using Application.ViewModels.User;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace API.Controllers;

[ApiController]
[Route("api/users")]
[Authorize]
public class UsersController : BaseController
{
    private readonly IUserService _service;
    public UsersController(IUserService service) => _service = service;

    [HttpGet]
    [HasPermission(Permissions.UsersView)]
    public async Task<IActionResult> GetList([FromQuery] Guid? shopId, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => ReturnProcessedResponse(await _service.GetListAsync(shopId, page, pageSize, ct));

    [HttpGet("{id}")]
    [HasPermission(Permissions.UsersView)]
    public async Task<IActionResult> GetDetail(Guid id, CancellationToken ct) => ReturnProcessedResponse(await _service.GetDetailAsync(id, ct));

    [HttpPost]
    [HasPermission(Permissions.UsersManage)]
    public async Task<IActionResult> Create([FromBody] CreateUserViewModel vm, CancellationToken ct)
    {
        var result = await _service.CreateAsync(vm, ct);
        return result.Success ? CreatedAtAction(nameof(GetDetail), new { id = result.Data!.Id }, result) : ReturnProcessedResponse(result);
    }

    /// <summary>Managers may edit name and phone; only the Owner may change roles, branches or status.</summary>
    [HttpPut]
    [HasPermission(Permissions.UsersEdit)]
    public async Task<IActionResult> Update([FromBody] UpdateUserViewModel vm, CancellationToken ct) => ReturnProcessedResponse(await _service.UpdateAsync(vm, ct));

    [HttpPost("{id}/deactivate")]
    [HasPermission(Permissions.UsersManage)]
    public async Task<IActionResult> Deactivate(Guid id, CancellationToken ct) => ReturnProcessedResponse(await _service.DeactivateAsync(id, ct));

    /// <summary>Owner sets a staff member's sign-in PIN. Clears lockout and signs them out elsewhere.</summary>
    [HttpPost("{id}/reset-pin")]
    [HasPermission(Permissions.UsersManage)]
    public async Task<IActionResult> ResetPin(Guid id, [FromBody] ResetPinViewModel vm, CancellationToken ct)
        => ReturnProcessedResponse(await _service.ResetPinAsync(id, vm.NewPin, ct));

    /// <summary>Owner sets a new password for a staff member who signs in with email. Not for Owner accounts.</summary>
    [HttpPost("{id}/reset-password")]
    [HasPermission(Permissions.UsersManage)]
    public async Task<IActionResult> ResetPassword(Guid id, [FromBody] ResetStaffPasswordViewModel vm, CancellationToken ct)
        => ReturnProcessedResponse(await _service.ResetPasswordAsync(id, vm.NewPassword, ct));

    [HttpPut("{id}/shops")]
    [HasPermission(Permissions.UsersManage)]
    public async Task<IActionResult> AssignShops(Guid id, [FromBody] List<Guid> shopIds, CancellationToken ct)
        => ReturnProcessedResponse(await _service.AssignShopsAsync(id, shopIds, ct));

    [HttpPut("{id}/roles")]
    [HasPermission(Permissions.UsersManage)]
    public async Task<IActionResult> AssignRoles(Guid id, [FromBody] List<Guid> roleIds, CancellationToken ct)
        => ReturnProcessedResponse(await _service.AssignRolesAsync(id, roleIds, ct));

    [HttpDelete("{id}")]
    [HasPermission(Permissions.UsersManage)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct) => ReturnProcessedResponse(await _service.DeleteAsync(id, ct));
}
