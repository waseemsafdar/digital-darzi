using Application.Common;
using Application.Interfaces.Services;
using Application.ViewModels.Admin;
using Application.ViewModels.Shop;
using Application.ViewModels.User;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Services;

/// <summary>
/// Handles all SystemAdmin provisioning operations:
///   Step 1: Provision Owner (user + identity account)
///   Step 2: Provision Shop (shop + link to owner)
///   Step 3: Provision Subscription (set trial/active status on shop)
/// Uses IgnoreQueryFilters() throughout since SystemAdmin operates across all tenants.
/// </summary>
public class AdminProvisioningService : IAdminProvisioningService
{
    private readonly ApplicationDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RoleManager<IdentityRole<Guid>> _roleManager;
    private readonly ITenantSetupService _tenantSetup;
    private readonly IShopSettingsCache _shopCache;
    private readonly TimeProvider _clock;

    public AdminProvisioningService(
        ApplicationDbContext db,
        UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole<Guid>> roleManager,
        ITenantSetupService tenantSetup,
        IShopSettingsCache shopCache,
        TimeProvider clock)
    {
        _db          = db;
        _userManager = userManager;
        _roleManager = roleManager;
        _tenantSetup = tenantSetup;
        _shopCache   = shopCache;
        _clock       = clock;
    }

    /// <summary>Subscription changes must be seen by the 402 check straight away, not after the cache expires.</summary>
    private void Invalidate(Shop shop)
    {
        _shopCache.Invalidate(shop.Id);
        _shopCache.InvalidateTenant(shop.TenantId);
    }

    // ── Step 1: Provision Owner ─────────────────────────────────────────────

    public async Task<ApiResponse<ProvisionOwnerResult>> ProvisionOwnerAsync(ProvisionOwnerRequest req, CancellationToken ct = default)
    {
        // Validate: must have either email+password OR phone+passcode
        bool hasEmail = !string.IsNullOrWhiteSpace(req.Email) && !string.IsNullOrWhiteSpace(req.Password);
        bool hasPhone = !string.IsNullOrWhiteSpace(req.Phone) && !string.IsNullOrWhiteSpace(req.Passcode);

        if (!hasEmail && !hasPhone)
            return ApiResponse<ProvisionOwnerResult>.Fail("Provide either Email+Password or Phone+Passcode.");

        // Check duplicate email
        if (hasEmail)
        {
            var existing = await _userManager.FindByEmailAsync(req.Email!);
            if (existing != null)
                return ApiResponse<ProvisionOwnerResult>.Fail("An account with this email already exists.");
        }

        // Check duplicate phone
        if (hasPhone)
        {
            var phoneExists = await _db.AppUsers.IgnoreQueryFilters()
                .AnyAsync(u => u.Phone == req.Phone && !u.IsDeleted, ct);
            if (phoneExists)
                return ApiResponse<ProvisionOwnerResult>.Fail("An account with this phone number already exists.");
        }

        var tenantId = Guid.NewGuid();
        var now      = DateTime.UtcNow;
        Guid? authId = null;

        // 1a. Create ASP.NET Identity user (for email+password login)
        if (hasEmail)
        {
            var identityUser = new ApplicationUser
            {
                UserName       = req.Email,
                Email          = req.Email,
                EmailConfirmed = true
            };
            var result = await _userManager.CreateAsync(identityUser, req.Password!);
            if (!result.Succeeded)
                return ApiResponse<ProvisionOwnerResult>.Fail(result.Errors.Select(e => e.Description).ToList());

            await _userManager.AddToRoleAsync(identityUser, AppRoles.Owner);
            authId = identityUser.Id;
        }

        // 1b. Get Owner role ID for domain user
        var ownerRole = await _roleManager.FindByNameAsync(AppRoles.Owner);
        var roleIds   = ownerRole != null ? new List<Guid> { ownerRole.Id } : new List<Guid>();

        // 1c. Create domain User record
        var domainUser = new User
        {
            Id           = Guid.NewGuid(),
            TenantId     = tenantId,
            BranchId     = Guid.Empty,   // will be set when first shop is provisioned
            AuthId       = authId,
            Name         = req.Name,
            Email        = req.Email,
            Phone        = req.Phone,
            Passcode     = hasPhone ? BCrypt.Net.BCrypt.HashPassword(req.Passcode) : null,
            RoleIds      = roleIds,
            ShopIds      = new List<Guid>(),
            ActiveStatus = ActiveStatus.Active,
            CreatedOn    = now,
            UpdatedOn    = now
        };

        _db.AppUsers.Add(domainUser);
        await _db.SaveChangesAsync(ct);

        return ApiResponse<ProvisionOwnerResult>.Ok(new ProvisionOwnerResult
        {
            UserId   = domainUser.Id,
            TenantId = tenantId,
            Name     = domainUser.Name,
            Email    = domainUser.Email
        }, "Owner provisioned successfully.");
    }

    // ── Step 2: Provision Shop ──────────────────────────────────────────────

    public async Task<ApiResponse<ProvisionShopResult>> ProvisionShopAsync(ProvisionShopRequest req, CancellationToken ct = default)
    {
        // Load the owner (ignore tenant filter — admin crosses all tenants)
        var owner = await _db.AppUsers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(u => u.Id == req.UserId && !u.IsDeleted, ct);

        if (owner == null)
            return ApiResponse<ProvisionShopResult>.NotFound("Owner user not found. Provision the owner first (Step 1).");

        var now = DateTime.UtcNow;

        // Wrap everything in a transaction — if TenantSetup seeding fails,
        // the shop and user changes are rolled back so data stays consistent.
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            // Create the shop under the owner's TenantId
            var shop = new Shop
            {
                Id             = Guid.NewGuid(),
                TenantId       = owner.TenantId,
                OwnerId        = owner.Id,
                Name           = req.ShopName,
                Address        = req.Address,
                City           = req.City,
                Phone          = req.Phone,
                WhatsAppNumber = req.WhatsAppNumber,
                LogoUrl        = req.LogoUrl,
                Currency       = req.Currency,
                CurrencySymbol = req.CurrencySymbol,
                TimeZone       = string.IsNullOrWhiteSpace(req.TimeZone) ? Shop.DefaultTimeZone : req.TimeZone,
                ActiveStatus   = ActiveStatus.Active,
                Status         = owner.ShopIds.Count == 0 ? SubscriptionStatus.Trial : null,   // later branches inherit the first branch's subscription
                TrialEndsAt    = owner.ShopIds.Count == 0 ? now.AddDays(14) : null,
                CreatedBy      = owner.Id,
                CreatedOn      = now,
                UpdatedBy      = owner.Id,
                UpdatedOn      = now
            };
            // BranchId = Shop.Id — the key rule from MobilePosApi
            shop.BranchId = shop.Id;

            _db.Shops.Add(shop);

            // Link shop to owner
            if (owner.ShopIds.Count == 0)
                owner.BranchId = shop.Id;  // first shop becomes the home branch

            owner.ShopIds  = owner.ShopIds.Append(shop.Id).ToList();
            owner.UpdatedOn = now;

            await _db.SaveChangesAsync(ct);

            // Seed measurement fields + templates — still inside the transaction
            await _tenantSetup.SetupNewTenantAsync(owner.TenantId, shop.Id, owner.Id, ct);

            await tx.CommitAsync(ct);

            return ApiResponse<ProvisionShopResult>.Ok(new ProvisionShopResult
            {
                ShopId   = shop.Id,
                TenantId = owner.TenantId,
                ShopName = shop.Name
            }, "Shop provisioned and linked to owner.");
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    // ── Step 3: Provision Subscription ─────────────────────────────────────

    public async Task<ApiResponse<bool>> ProvisionSubscriptionAsync(ProvisionSubscriptionRequest req, CancellationToken ct = default)
    {
        var shop = await _db.Shops.IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == req.ShopId && !s.IsDeleted, ct);

        if (shop == null)
            return ApiResponse<bool>.NotFound("Shop not found.");

        if (req.PlanId.HasValue)
        {
            var plan = await _db.SubscriptionPlans.FirstOrDefaultAsync(p => p.Id == req.PlanId && p.IsActive, ct);
            if (plan == null) return ApiResponse<bool>.NotFound("Plan not found or inactive.");
            shop.SubscriptionPlanId = plan.Id;
            req.PlanName ??= plan.Name;
        }

        shop.Status              = req.Status;
        shop.SubscriptionEndsAt  = req.Status == SubscriptionStatus.Active ? req.SubscriptionEndsAt : null;
        shop.TrialEndsAt         = req.Status == SubscriptionStatus.Trial ? DateTime.UtcNow.AddDays(req.TrialDays) : shop.TrialEndsAt;
        shop.SubscriptionPlanName = req.PlanName ?? shop.SubscriptionPlanName;

        await _db.SaveChangesAsync(ct);
        Invalidate(shop);
        return ApiResponse<bool>.Ok(true, $"Subscription set to '{req.Status}' for shop '{shop.Name}'.");
    }

    // ── Subscription Management ─────────────────────────────────────────────

    public async Task<ApiResponse<bool>> ActivateSubscriptionAsync(Guid shopId, CancellationToken ct = default)
    {
        var shop = await _db.Shops.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == shopId && !s.IsDeleted, ct);
        if (shop == null) return ApiResponse<bool>.NotFound("Shop not found.");

        shop.Status    = SubscriptionStatus.Active;
        shop.UpdatedOn = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        Invalidate(shop);
        return ApiResponse<bool>.Ok(true, "Subscription activated.");
    }

    public async Task<ApiResponse<bool>> SuspendSubscriptionAsync(Guid shopId, CancellationToken ct = default)
    {
        var shop = await _db.Shops.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == shopId && !s.IsDeleted, ct);
        if (shop == null) return ApiResponse<bool>.NotFound("Shop not found.");

        shop.Status    = SubscriptionStatus.Suspended;
        shop.UpdatedOn = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        Invalidate(shop);
        return ApiResponse<bool>.Ok(true, "Subscription suspended.");
    }

    public async Task<ApiResponse<bool>> ExtendSubscriptionAsync(Guid shopId, int days, CancellationToken ct = default)
    {
        if (days is < 1 or > 3660) return ApiResponse<bool>.Fail("Days must be between 1 and 3660.");
        var shop = await _db.Shops.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == shopId && !s.IsDeleted, ct);
        if (shop == null) return ApiResponse<bool>.NotFound("Shop not found.");

        if (shop.Status == SubscriptionStatus.Trial)
            shop.TrialEndsAt = (shop.TrialEndsAt ?? DateTime.UtcNow).AddDays(days);
        else
            shop.SubscriptionEndsAt = (shop.SubscriptionEndsAt ?? DateTime.UtcNow).AddDays(days);

        shop.UpdatedOn = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        Invalidate(shop);
        return ApiResponse<bool>.Ok(true, $"Extended by {days} day(s).");
    }

    // ── User Role Management ────────────────────────────────────────────────

    public async Task<ApiResponse<bool>> UpdateUserRoleAsync(Guid userId, string newRole, CancellationToken ct = default)
    {
        var domainUser = await _db.AppUsers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(u => u.Id == userId && !u.IsDeleted, ct);
        if (domainUser == null) return ApiResponse<bool>.NotFound("User not found.");

        if (string.Equals(newRole, AppRoles.SystemAdmin, StringComparison.OrdinalIgnoreCase))
            return ApiResponse<bool>.Forbidden("The SystemAdmin role cannot be granted through the API.");

        // Ensure role exists
        if (!await _roleManager.RoleExistsAsync(newRole))
            return ApiResponse<bool>.Fail($"Role '{newRole}' does not exist.");

        var role = await _roleManager.FindByNameAsync(newRole);

        // Update domain user role IDs
        domainUser.RoleIds  = role != null ? new List<Guid> { role.Id } : new List<Guid>();
        domainUser.UpdatedOn = DateTime.UtcNow;

        // Sync with Identity if email+password user
        if (domainUser.AuthId.HasValue)
        {
            var identityUser = await _userManager.FindByIdAsync(domainUser.AuthId.Value.ToString());
            if (identityUser != null)
            {
                var currentRoles = await _userManager.GetRolesAsync(identityUser);
                await _userManager.RemoveFromRolesAsync(identityUser, currentRoles);
                await _userManager.AddToRoleAsync(identityUser, newRole);
            }
        }

        await _db.SaveChangesAsync(ct);
        return ApiResponse<bool>.Ok(true, $"Role updated to '{newRole}'.");
    }

    public async Task<ApiResponse<bool>> ResetUserPasswordAsync(Guid userId, string newPassword, CancellationToken ct = default)
    {
        var domainUser = await _db.AppUsers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(u => u.Id == userId && !u.IsDeleted, ct);
        if (domainUser == null) return ApiResponse<bool>.NotFound("User not found.");
        if (!domainUser.AuthId.HasValue)
            return ApiResponse<bool>.Fail("This account signs in with a mobile number and PIN, not a password. Its shop owner can set a new PIN.");

        var identityUser = await _userManager.FindByIdAsync(domainUser.AuthId.Value.ToString());
        if (identityUser == null) return ApiResponse<bool>.NotFound("Sign-in account not found.");
        if (await _userManager.IsInRoleAsync(identityUser, AppRoles.SystemAdmin))
            return ApiResponse<bool>.Forbidden("A SystemAdmin password cannot be reset through the API.");

        var token = await _userManager.GeneratePasswordResetTokenAsync(identityUser);
        var result = await _userManager.ResetPasswordAsync(identityUser, token, newPassword);
        if (!result.Succeeded) return ApiResponse<bool>.Fail(string.Join(" ", result.Errors.Select(e => e.Description)));

        // A forgotten password often comes with a locked account.
        await _userManager.ResetAccessFailedCountAsync(identityUser);
        await _userManager.SetLockoutEndDateAsync(identityUser, null);
        domainUser.FailedLoginCount = 0;
        domainUser.LockoutEndsAt = null;
        domainUser.UpdatedOn = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        // Whoever knew the old password is signed out everywhere.
        await _db.RefreshTokens.IgnoreQueryFilters()
            .Where(t => t.UserId == domainUser.Id && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTime.UtcNow), ct);

        return ApiResponse<bool>.Ok(true, "Password reset. Share the new password with the account holder.");
    }

    // ── Queries ─────────────────────────────────────────────────────────────

    public async Task<ApiResponse<PagedResult<UserListViewModel>>> GetOwnersAsync(int page, int pageSize, CancellationToken ct = default)
    {
        (page, pageSize) = Paging.Normalize(page, pageSize);
        // Find the Owner role
        var ownerRole = await _roleManager.FindByNameAsync(AppRoles.Owner);
        if (ownerRole == null)
            return ApiResponse<PagedResult<UserListViewModel>>.Ok(PagedResult<UserListViewModel>.From(new List<UserListViewModel>(), 0, page, pageSize));

        var query = _db.AppUsers.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(u => !u.IsDeleted && u.RoleIds.Contains(ownerRole.Id))
            .OrderBy(u => u.Name);

        var total = await query.CountAsync(ct);
        var users = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        var items = users.Select(u => new UserListViewModel
        {
            Id           = u.Id,
            Name         = u.Name,
            Email        = u.Email,
            Phone        = u.Phone,
            Roles        = new List<string> { AppRoles.Owner },
            ActiveStatus = u.ActiveStatus,
            LastLoginDate = u.LastLoginDate
        }).ToList();

        return ApiResponse<PagedResult<UserListViewModel>>.Ok(PagedResult<UserListViewModel>.From(items, total, page, pageSize));
    }

    public async Task<ApiResponse<PagedResult<AdminAccountViewModel>>> GetAccountsAsync(string? search, int page, int pageSize, CancellationToken ct = default)
    {
        (page, pageSize) = Paging.Normalize(page, pageSize);
        var now = _clock.GetUtcNow().UtcDateTime;
        var ownerRole = await _roleManager.FindByNameAsync(AppRoles.Owner);
        var adminRole = await _roleManager.FindByNameAsync(AppRoles.SystemAdmin);

        // Admin scale is hundreds of businesses: load owners and shops once, group and page in memory,
        // then fetch counts only for the shops on the requested page.
        var owners = ownerRole == null
            ? new List<User>()
            : await _db.AppUsers.IgnoreQueryFilters().AsNoTracking()
                .Where(u => !u.IsDeleted && u.RoleIds.Contains(ownerRole.Id))
                .ToListAsync(ct);
        var shops = await _db.Shops.IgnoreQueryFilters().AsNoTracking().Where(s => !s.IsDeleted).ToListAsync(ct);

        // The platform's own tenant (where SystemAdmin lives) is not a customer business.
        var adminTenants = adminRole == null
            ? new HashSet<Guid>()
            : (await _db.AppUsers.IgnoreQueryFilters().AsNoTracking()
                .Where(u => !u.IsDeleted && u.RoleIds.Contains(adminRole.Id))
                .Select(u => u.TenantId).ToListAsync(ct)).ToHashSet();

        var shopsByTenant = shops.ToLookup(s => s.TenantId);
        var ownerTenants = owners.Select(o => o.TenantId).ToHashSet();
        var accounts = owners
            .Select(o => (Owner: (User?)o, TenantId: o.TenantId))
            .Concat(shopsByTenant
                .Where(g => !ownerTenants.Contains(g.Key) && !adminTenants.Contains(g.Key))
                .Select(g => (Owner: (User?)null, TenantId: g.Key)))
            .ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim();
            bool Has(string? v) => v != null && v.Contains(q, StringComparison.OrdinalIgnoreCase);
            accounts = accounts.Where(a =>
                (a.Owner != null && (Has(a.Owner.Name) || Has(a.Owner.Email) || Has(a.Owner.Phone)))
                || shopsByTenant[a.TenantId].Any(s => Has(s.Name) || Has(s.City) || Has(s.Phone))).ToList();
        }

        var total = accounts.Count;
        var pageItems = accounts
            .OrderBy(a => a.Owner == null)
            .ThenBy(a => a.Owner?.Name ?? shopsByTenant[a.TenantId].Select(s => s.Name).FirstOrDefault() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Skip((page - 1) * pageSize).Take(pageSize).ToList();

        var tenantIds = pageItems.Select(a => a.TenantId).Distinct().ToList();
        var shopIds = tenantIds.SelectMany(t => shopsByTenant[t]).Select(s => s.Id).ToList();
        var since = now.AddDays(-30);

        var orderStats = (await _db.Orders.IgnoreQueryFilters().AsNoTracking()
                .Where(o => !o.IsDeleted && shopIds.Contains(o.ShopId))
                .GroupBy(o => o.ShopId)
                .Select(g => new { ShopId = g.Key, Count = g.Count(), Recent = g.Count(o => o.CreatedOn >= since), Last = g.Max(o => (DateTime?)o.CreatedOn) })
                .ToListAsync(ct))
            .ToDictionary(x => x.ShopId);

        // ShopIds is a list column, so count people per shop in memory (one query for the page's tenants).
        var staffShopLists = await _db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .Where(u => !u.IsDeleted && u.ActiveStatus == ActiveStatus.Active && tenantIds.Contains(u.TenantId))
            .Select(u => u.ShopIds)
            .ToListAsync(ct);
        var staffCounts = staffShopLists.SelectMany(ids => ids.Distinct()).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());

        var plans = await _db.SubscriptionPlans.AsNoTracking().ToListAsync(ct);
        var freePlan = plans.FirstOrDefault(p => p.IsFreeTier && p.IsActive);

        var authIds = pageItems.Where(a => a.Owner?.AuthId != null).Select(a => a.Owner!.AuthId!.Value).ToList();
        var identityLockouts = (await _db.Users.AsNoTracking()
                .Where(u => authIds.Contains(u.Id))
                .Select(u => new { u.Id, u.LockoutEnd })
                .ToListAsync(ct))
            .ToDictionary(x => x.Id, x => x.LockoutEnd);

        bool IsLocked(User o) =>
            (o.LockoutEndsAt.HasValue && o.LockoutEndsAt.Value > now)
            || (o.AuthId.HasValue && identityLockouts.TryGetValue(o.AuthId.Value, out var end) && end.HasValue && end.Value.UtcDateTime > now);

        var items = pageItems.Select(a =>
        {
            var tenantShops = shopsByTenant[a.TenantId].OrderBy(s => s.CreatedOn).ToList();
            // Same rule as ShopSettingsCache.GetGoverningSubscriptionAsync: a shop's own subscription, else the tenant's first.
            var tenantGoverning = tenantShops.FirstOrDefault(s => s.Status != null);
            return new AdminAccountViewModel
            {
                TenantId = a.TenantId,
                Owner = a.Owner == null ? null : new AdminAccountOwnerViewModel
                {
                    Id            = a.Owner.Id,
                    Name          = a.Owner.Name,
                    Email         = a.Owner.Email,
                    Phone         = a.Owner.Phone,
                    ActiveStatus  = a.Owner.ActiveStatus,
                    LastLoginDate = a.Owner.LastLoginDate,
                    CreatedOn     = a.Owner.CreatedOn,
                    HasPassword   = a.Owner.AuthId.HasValue,
                    IsLockedOut   = IsLocked(a.Owner)
                },
                Shops = tenantShops.Select(s =>
                {
                    var governing = s.Status != null ? s : tenantGoverning;
                    var settings = governing == null ? null : new ShopSettings(governing.Id, governing.TenantId, governing.Name, governing.Phone,
                        governing.Currency, governing.CurrencySymbol, governing.TimeZone, governing.NotificationsEnabled,
                        governing.Status, governing.TrialEndsAt, governing.SubscriptionEndsAt, governing.SubscriptionPlanId);
                    var (state, _) = SubscriptionResolver.Classify(settings, freePlan != null, now);
                    var plan = state switch
                    {
                        SubscriptionStates.Free => freePlan,
                        SubscriptionStates.Trial or SubscriptionStates.Active => plans.FirstOrDefault(p => p.Id == governing?.SubscriptionPlanId),
                        _ => null
                    };
                    orderStats.TryGetValue(s.Id, out var stats);
                    return new AdminAccountShopViewModel
                    {
                        Id                 = s.Id,
                        Name               = s.Name,
                        City               = s.City,
                        Phone              = s.Phone,
                        Address            = s.Address,
                        ActiveStatus       = s.ActiveStatus,
                        CreatedOn          = s.CreatedOn,
                        Plan               = plan == null ? null : new AdminPlanRefViewModel { Id = plan.Id, Name = plan.Name },
                        SubscriptionState  = state,
                        TrialEndsAt        = governing?.TrialEndsAt,
                        SubscriptionEndsAt = governing?.SubscriptionEndsAt,
                        StaffCount         = staffCounts.GetValueOrDefault(s.Id),
                        OrderCount         = stats?.Count ?? 0,
                        OrdersLast30Days   = stats?.Recent ?? 0,
                        LastOrderAt        = stats?.Last
                    };
                }).ToList()
            };
        }).ToList();

        return ApiResponse<PagedResult<AdminAccountViewModel>>.Ok(PagedResult<AdminAccountViewModel>.From(items, total, page, pageSize));
    }

    public async Task<ApiResponse<PagedResult<ShopListViewModel>>> GetAllShopsAsync(int page, int pageSize, CancellationToken ct = default)
    {
        (page, pageSize) = Paging.Normalize(page, pageSize);
        var query = _db.Shops.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => !s.IsDeleted)
            .OrderBy(s => s.Name);

        var total = await query.CountAsync(ct);
        var shops = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        var items = shops.Select(s => new ShopListViewModel
        {
            Id           = s.Id,
            Name         = s.Name,
            City         = s.City,
            Phone        = s.Phone,
            ActiveStatus = s.ActiveStatus,
            CreatedOn    = s.CreatedOn
        }).ToList();

        return ApiResponse<PagedResult<ShopListViewModel>>.Ok(PagedResult<ShopListViewModel>.From(items, total, page, pageSize));
    }
}
