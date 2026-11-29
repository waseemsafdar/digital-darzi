using Application.Common;
using Application.ViewModels.User;

namespace Application.Interfaces.Services;

public interface IUserService
{
    Task<ApiResponse<List<RoleViewModel>>> GetRolesAsync(CancellationToken ct = default);
    Task<ApiResponse<PagedResult<UserListViewModel>>> GetListAsync(Guid? shopId, int page, int pageSize, CancellationToken ct = default);
    Task<ApiResponse<UserDetailViewModel>> GetDetailAsync(Guid id, CancellationToken ct = default);
    Task<ApiResponse<UserDetailViewModel>> CreateAsync(CreateUserViewModel vm, CancellationToken ct = default);
    Task<ApiResponse<UserDetailViewModel>> UpdateAsync(UpdateUserViewModel vm, CancellationToken ct = default);
    Task<ApiResponse<object>> DeactivateAsync(Guid id, CancellationToken ct = default);

    /// <summary>Sets a staff member's PIN (Owner). Clears any lockout and signs them out on other devices.</summary>
    Task<ApiResponse<object>> ResetPinAsync(Guid id, string newPin, CancellationToken ct = default);
    /// <summary>Owner sets a new password for a staff member who signs in with email.</summary>
    Task<ApiResponse<object>> ResetPasswordAsync(Guid id, string newPassword, CancellationToken ct = default);
    Task<ApiResponse<object>> AssignShopsAsync(Guid id, List<Guid> shopIds, CancellationToken ct = default);
    Task<ApiResponse<object>> AssignRolesAsync(Guid id, List<Guid> roleIds, CancellationToken ct = default);
    /// <summary>Soft-deletes a user account: marks IsDeleted, locks Identity login, revokes all roles. Owner-only.</summary>
    Task<ApiResponse<object>> DeleteAsync(Guid id, CancellationToken ct = default);
}
