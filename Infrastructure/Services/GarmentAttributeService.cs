using System.Text.Json;
using Application.Common;
using Application.Interfaces.Services;
using Application.ViewModels.Operations;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Services;

public interface IGarmentAttributeService
{
    Task<ApiResponse<List<GarmentAttributeViewModel>>> GetAsync(GarmentType? garmentType, CancellationToken ct = default);
    Task<ApiResponse<GarmentAttributeViewModel>> CreateAsync(SaveGarmentAttributeViewModel vm, CancellationToken ct = default);
    Task<ApiResponse<GarmentAttributeViewModel>> UpdateAsync(Guid id, SaveGarmentAttributeViewModel vm, CancellationToken ct = default);
    Task<ApiResponse<object>> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<ApiResponse<object>> SeedDefaultsAsync(CancellationToken ct = default);
}

public sealed class GarmentAttributeService : IGarmentAttributeService
{
    private readonly ApplicationDbContext _db;
    private readonly ITenantSetupService _setup;
    private readonly ICurrentUserService _currentUser;

    public GarmentAttributeService(ApplicationDbContext db, ITenantSetupService setup, ICurrentUserService currentUser)
    {
        _db = db;
        _setup = setup;
        _currentUser = currentUser;
    }

    public async Task<ApiResponse<List<GarmentAttributeViewModel>>> GetAsync(GarmentType? garmentType, CancellationToken ct = default)
    {
        // A branch has a few dozen options at most, so the scope (a JSON list) is filtered in memory.
        var rows = await _db.GarmentAttributes.AsNoTracking().ToListAsync(ct);
        var list = rows
            .Where(a => !garmentType.HasValue || GarmentAttributeScope.AppliesTo(a, garmentType.Value))
            .Select(ToViewModel)
            .OrderBy(a => a.GarmentTypes.Count == 0 ? -1 : (int)a.GarmentTypes.Min())
            .ThenBy(a => a.SortOrder).ThenBy(a => a.Name)
            .ToList();
        return ApiResponse<List<GarmentAttributeViewModel>>.Ok(list);
    }

    public async Task<ApiResponse<GarmentAttributeViewModel>> CreateAsync(SaveGarmentAttributeViewModel vm, CancellationToken ct = default)
    {
        if (await GarmentErrorAsync(vm, ct) is { } garmentError) return ApiResponse<GarmentAttributeViewModel>.Fail(garmentError);
        if (await DuplicateErrorAsync(null, vm, ct) is { } duplicate) return ApiResponse<GarmentAttributeViewModel>.Conflict(duplicate);
        var row = new GarmentAttribute();
        Apply(row, vm);
        _db.GarmentAttributes.Add(row);
        await _db.SaveChangesAsync(ct);
        return ApiResponse<GarmentAttributeViewModel>.Ok(ToViewModel(row));
    }

    public async Task<ApiResponse<GarmentAttributeViewModel>> UpdateAsync(Guid id, SaveGarmentAttributeViewModel vm, CancellationToken ct = default)
    {
        var row = await _db.GarmentAttributes.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (row == null) return ApiResponse<GarmentAttributeViewModel>.NotFound("Attribute not found.");
        // An older app sees a multi-type option as garmentType = null and sends it back without the list;
        // keep the stored garments instead of widening the option to every garment.
        if (vm.GarmentTypes == null && vm.GarmentType == null && GarmentAttributeScope.TypesOf(row) is { Count: >= 2 } stored)
            vm.GarmentTypes = stored;
        if (await GarmentErrorAsync(vm, ct) is { } garmentError) return ApiResponse<GarmentAttributeViewModel>.Fail(garmentError);
        if (await DuplicateErrorAsync(id, vm, ct) is { } duplicate) return ApiResponse<GarmentAttributeViewModel>.Conflict(duplicate);
        Apply(row, vm);
        await _db.SaveChangesAsync(ct);
        return ApiResponse<GarmentAttributeViewModel>.Ok(ToViewModel(row));
    }

    public async Task<ApiResponse<object>> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var row = await _db.GarmentAttributes.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (row == null) return ApiResponse<object>.NotFound("Attribute not found.");
        row.IsDeleted = true;
        await _db.SaveChangesAsync(ct);
        return ApiResponse<object>.Ok(null, "Attribute deleted. Existing orders keep their values.");
    }

    /// <summary>Back-fills the starter catalogue (and expense categories) for a branch created before they existed.</summary>
    public async Task<ApiResponse<object>> SeedDefaultsAsync(CancellationToken ct = default)
    {
        await _setup.SetupNewTenantAsync(_currentUser.TenantId, _currentUser.ShopId, _currentUser.UserId, ct);
        return ApiResponse<object>.Ok(null, "Defaults added where the branch had none.");
    }

    private async Task<string?> GarmentErrorAsync(SaveGarmentAttributeViewModel vm, CancellationToken ct)
    {
        var types = vm.ResolveGarmentTypes();
        if (types.Count == 0) return null;
        var catalogue = await GarmentTypeCatalogue.LoadAsync(_db, ct);
        return types.Select(g => catalogue.CheckUsable((int)g, allowHidden: true)).FirstOrDefault(e => e != null);
    }

    /// <summary>
    /// The same name may exist once per garment type: two options called "Buttons" are fine for
    /// Kurta and for Coat, but not when their garment lists share a type (or either covers every type).
    /// </summary>
    private async Task<string?> DuplicateErrorAsync(Guid? id, SaveGarmentAttributeViewModel vm, CancellationToken ct)
    {
        var name = vm.Name.Trim();
        var types = vm.ResolveGarmentTypes();
        var sameName = await _db.GarmentAttributes.AsNoTracking()
            .Where(a => a.Id != id && a.Name.ToLower() == name.ToLower())
            .ToListAsync(ct);
        return sameName.Any(a => GarmentAttributeScope.Overlaps(GarmentAttributeScope.TypesOf(a), types))
            ? $"'{name}' already exists for one of these garment types."
            : null;
    }

    private static void Apply(GarmentAttribute row, SaveGarmentAttributeViewModel vm)
    {
        GarmentAttributeScope.Set(row, vm.ResolveGarmentTypes());
        row.Name = vm.Name.Trim();
        var options = vm.Options.Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        row.OptionsJson = options.Count > 0 ? JsonSerializer.Serialize(options) : null;
        row.IsRequired = vm.IsRequired;
        row.SortOrder = vm.SortOrder;
    }

    private static GarmentAttributeViewModel ToViewModel(GarmentAttribute a) => new()
    {
        Id = a.Id, GarmentTypes = GarmentAttributeScope.TypesOf(a), GarmentType = a.GarmentType, Name = a.Name, IsRequired = a.IsRequired, SortOrder = a.SortOrder,
        Options = string.IsNullOrWhiteSpace(a.OptionsJson) ? new() : JsonSerializer.Deserialize<List<string>>(a.OptionsJson) ?? new()
    };
}
