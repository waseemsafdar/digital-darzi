using Application.Common;
using Application.ViewModels.Operations;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Services;

/// <summary>
/// The current branch's production stages: the built-in list merged with the shop's own rows
/// (renames, order, hidden flags and custom stages). Read through the branch query filter.
/// </summary>
public sealed class ProductionStageCatalogue
{
    private readonly Dictionary<int, ProductionStageViewModel> _byCode;

    private ProductionStageCatalogue(List<ProductionStageViewModel> all)
    {
        All = all;
        _byCode = all.ToDictionary(t => t.Code);
    }

    /// <summary>Every known stage, hidden ones included, in display order.</summary>
    public IReadOnlyList<ProductionStageViewModel> All { get; }

    public static async Task<ProductionStageCatalogue> LoadAsync(ApplicationDbContext db, CancellationToken ct = default)
        => FromRows(await db.ProductionStageOptions.AsNoTracking().ToListAsync(ct));

    /// <summary>Builds the catalogue from the branch's rows; a branch with no rows gets the built-in stages.</summary>
    public static ProductionStageCatalogue FromRows(IEnumerable<ProductionStageOption> source)
    {
        var rows = source.Where(r => !r.IsDeleted).ToList();
        var list = new List<ProductionStageViewModel>();

        for (var i = 0; i < ProductionStageDefaults.BuiltIn.Count; i++)
        {
            var (code, name) = ProductionStageDefaults.BuiltIn[i];
            var row = rows.FirstOrDefault(r => r.Code == code);
            list.Add(new ProductionStageViewModel
            {
                Code = code, DefaultName = name, IsBuiltIn = true, Phase = code,
                Name = row?.Name is { Length: > 0 } n ? n : name,
                IsHidden = row?.IsHidden ?? false,
                SortOrder = row?.SortOrder ?? (i + 1) * 10
            });
        }
        foreach (var row in rows.Where(r => !ProductionStageDefaults.IsBuiltIn(r.Code)))
            list.Add(new ProductionStageViewModel
            {
                Code = row.Code, Name = row.Name, IsHidden = row.IsHidden, SortOrder = row.SortOrder,
                Phase = ProductionStageDefaults.IsPhase(row.Phase) ? row.Phase : (int)ProductionStage.Finishing
            });

        return new ProductionStageCatalogue(list.OrderBy(t => t.SortOrder).ThenBy(t => t.Code).ToList());
    }

    public bool Exists(int code) => _byCode.ContainsKey(code);
    public bool Exists(ProductionStage code) => Exists((int)code);

    public bool IsHidden(int code) => _byCode.TryGetValue(code, out var t) && t.IsHidden;

    /// <summary>The shop's name for a code; never throws for an unknown or deleted code.</summary>
    public string NameOf(int code) => _byCode.TryGetValue(code, out var t) ? t.Name
        : ProductionStageDefaults.BuiltIn.FirstOrDefault(b => b.Code == code).Name ?? "Stage";

    public string NameOf(ProductionStage code) => NameOf((int)code);

    /// <summary>
    /// The built-in stage this stage behaves like for automatic order-status moves.
    /// Null for an unknown or deleted code, so no status move happens.
    /// </summary>
    public ProductionStage? PhaseOf(int code) => _byCode.TryGetValue(code, out var t) ? (ProductionStage)t.Phase : null;

    public ProductionStage? PhaseOf(ProductionStage code) => PhaseOf((int)code);

    /// <summary>Null when the code can be used on a new record, otherwise the reason it cannot.</summary>
    public string? CheckUsable(int code, bool allowHidden = false)
    {
        if (!Exists(code)) return $"Production stage {code} does not exist in this shop.";
        if (!allowHidden && IsHidden(code)) return $"'{NameOf(code)}' is hidden. Show it again under Production stages to use it.";
        return null;
    }

    public string? CheckUsable(ProductionStage code, bool allowHidden = false) => CheckUsable((int)code, allowHidden);
}

public interface IProductionStageService
{
    Task<ApiResponse<List<ProductionStageViewModel>>> GetAsync(bool includeHidden, CancellationToken ct = default);
    Task<ApiResponse<ProductionStageViewModel>> CreateAsync(CreateProductionStageViewModel vm, CancellationToken ct = default);
    Task<ApiResponse<ProductionStageViewModel>> UpdateAsync(int code, UpdateProductionStageViewModel vm, CancellationToken ct = default);
    Task<ApiResponse<List<ProductionStageViewModel>>> ReorderAsync(ReorderProductionStagesViewModel vm, CancellationToken ct = default);
    Task<ApiResponse<object>> DeleteAsync(int code, CancellationToken ct = default);
}

public sealed class ProductionStageService : IProductionStageService
{
    private readonly ApplicationDbContext _db;
    public ProductionStageService(ApplicationDbContext db) => _db = db;

    public async Task<ApiResponse<List<ProductionStageViewModel>>> GetAsync(bool includeHidden, CancellationToken ct = default)
    {
        var catalogue = await ProductionStageCatalogue.LoadAsync(_db, ct);
        var list = catalogue.All.Where(t => includeHidden || !t.IsHidden).Select(Copy).ToList();
        if (includeHidden)
        {
            var usage = await UsageAsync(ct);
            foreach (var t in list) t.UsedBy = usage.GetValueOrDefault(t.Code);
        }
        return ApiResponse<List<ProductionStageViewModel>>.Ok(list);
    }

    public async Task<ApiResponse<ProductionStageViewModel>> CreateAsync(CreateProductionStageViewModel vm, CancellationToken ct = default)
    {
        if (!ProductionStageDefaults.IsPhase(vm.Phase))
            return ApiResponse<ProductionStageViewModel>.Fail("Choose which built-in stage it works like.");
        var name = Clean(vm.Name);
        var catalogue = await ProductionStageCatalogue.LoadAsync(_db, ct);
        if (NameTaken(catalogue, name, exceptCode: null))
            return ApiResponse<ProductionStageViewModel>.Conflict($"'{name}' already exists. Show it again if it is hidden.");

        // Deleted rows are included so a deleted custom code is never handed out again:
        // old assignments and ledger lines that used it must not suddenly show the new name.
        var maxCode = await _db.ProductionStageOptions.IgnoreQueryFilters()
            .Where(r => r.TenantId == _db.CurrentTenantId && r.BranchId == _db.CurrentShopId)
            .MaxAsync(r => (int?)r.Code, ct) ?? 0;
        var row = new ProductionStageOption
        {
            Code = Math.Max(ProductionStageDefaults.FirstCustomCode, maxCode + 1),
            Name = name,
            Phase = vm.Phase,
            SortOrder = (catalogue.All.Count == 0 ? 0 : catalogue.All.Max(t => t.SortOrder)) + 10
        };
        _db.ProductionStageOptions.Add(row);
        await _db.SaveChangesAsync(ct);
        return ApiResponse<ProductionStageViewModel>.Ok(new ProductionStageViewModel
        {
            Code = row.Code, Name = row.Name, SortOrder = row.SortOrder, Phase = row.Phase, UsedBy = 0
        });
    }

    public async Task<ApiResponse<ProductionStageViewModel>> UpdateAsync(int code, UpdateProductionStageViewModel vm, CancellationToken ct = default)
    {
        var catalogue = await ProductionStageCatalogue.LoadAsync(_db, ct);
        var current = catalogue.All.FirstOrDefault(t => t.Code == code);
        if (current == null) return ApiResponse<ProductionStageViewModel>.NotFound("Production stage not found.");

        if (vm.Phase.HasValue && vm.Phase.Value != current.Phase)
        {
            if (current.IsBuiltIn) return ApiResponse<ProductionStageViewModel>.Fail("A built-in stage always works like itself; only your own stages can change this.");
            if (!ProductionStageDefaults.IsPhase(vm.Phase.Value)) return ApiResponse<ProductionStageViewModel>.Fail("Choose which built-in stage it works like.");
        }

        var name = vm.Name == null ? current.Name : Clean(vm.Name);
        if (NameTaken(catalogue, name, exceptCode: code))
            return ApiResponse<ProductionStageViewModel>.Conflict($"'{name}' already exists.");
        var hidden = vm.IsHidden ?? current.IsHidden;
        if (hidden && !current.IsHidden && catalogue.All.Count(t => !t.IsHidden) <= 1)
            return ApiResponse<ProductionStageViewModel>.Fail("Keep at least one production stage visible.");
        var phase = current.IsBuiltIn ? current.Code : vm.Phase ?? current.Phase;

        var row = await RowForAsync(code, current, ct);
        row.Name = name;
        row.IsHidden = hidden;
        row.Phase = phase;
        await _db.SaveChangesAsync(ct);

        current = Copy(current);
        current.Name = name;
        current.IsHidden = hidden;
        current.Phase = phase;
        return ApiResponse<ProductionStageViewModel>.Ok(current);
    }

    public async Task<ApiResponse<List<ProductionStageViewModel>>> ReorderAsync(ReorderProductionStagesViewModel vm, CancellationToken ct = default)
    {
        var catalogue = await ProductionStageCatalogue.LoadAsync(_db, ct);
        var unknown = vm.Codes.Where(c => !catalogue.Exists(c)).ToList();
        if (unknown.Count > 0) return ApiResponse<List<ProductionStageViewModel>>.NotFound($"Unknown production stage: {string.Join(", ", unknown)}.");

        var ordered = vm.Codes.Concat(catalogue.All.Select(t => t.Code).Where(c => !vm.Codes.Contains(c))).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var current = catalogue.All.First(t => t.Code == ordered[i]);
            var sort = (i + 1) * 10;
            if (current.SortOrder == sort) continue;
            var row = await RowForAsync(current.Code, current, ct);
            row.SortOrder = sort;
        }
        await _db.SaveChangesAsync(ct);
        return await GetAsync(includeHidden: true, ct);
    }

    public async Task<ApiResponse<object>> DeleteAsync(int code, CancellationToken ct = default)
    {
        if (ProductionStageDefaults.IsBuiltIn(code))
            return ApiResponse<object>.Fail("Built-in production stages cannot be deleted. Hide it instead.");
        var row = await _db.ProductionStageOptions.FirstOrDefaultAsync(r => r.Code == code, ct);
        if (row == null) return ApiResponse<object>.NotFound("Production stage not found.");

        if ((await UsageAsync(ct)).GetValueOrDefault(code) > 0)
            return ApiResponse<object>.Conflict($"'{row.Name}' is used by assignments, work records or karigar rates. Hide it instead so old records keep their name.");

        row.IsDeleted = true;
        await _db.SaveChangesAsync(ct);
        return ApiResponse<object>.Ok(null, "Production stage deleted.");
    }

    /// <summary>Assignments, stage logs and karigar rates per stage code in this branch.</summary>
    private async Task<Dictionary<int, int>> UsageAsync(CancellationToken ct)
    {
        var assignments = await _db.OrderItemStageAssignments.AsNoTracking()
            .GroupBy(a => a.Stage).Select(g => new { Code = (int)g.Key, Count = g.Count() }).ToListAsync(ct);
        var logs = await _db.OrderItemStageLogs.AsNoTracking()
            .GroupBy(l => l.Stage).Select(g => new { Code = (int)g.Key, Count = g.Count() }).ToListAsync(ct);
        var rates = await _db.KarigarRates.AsNoTracking()
            .GroupBy(r => r.Stage).Select(g => new { Code = (int)g.Key, Count = g.Count() }).ToListAsync(ct);
        return assignments.Concat(logs).Concat(rates)
            .GroupBy(x => x.Code).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
    }

    /// <summary>The shop's row for a code, creating the override row for a built-in stage on first change.</summary>
    private async Task<ProductionStageOption> RowForAsync(int code, ProductionStageViewModel current, CancellationToken ct)
    {
        var row = await _db.ProductionStageOptions.FirstOrDefaultAsync(r => r.Code == code, ct);
        if (row != null) return row;

        // A built-in override that was soft-deleted earlier still holds the unique (branch, code) slot.
        row = await _db.ProductionStageOptions.IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.TenantId == _db.CurrentTenantId && r.BranchId == _db.CurrentShopId && r.Code == code, ct);
        if (row != null)
        {
            row.IsDeleted = false;
        }
        else
        {
            row = new ProductionStageOption { Code = code };
            _db.ProductionStageOptions.Add(row);
        }
        row.Name = current.Name;
        row.IsHidden = current.IsHidden;
        row.SortOrder = current.SortOrder;
        row.Phase = current.Phase;
        return row;
    }

    private static bool NameTaken(ProductionStageCatalogue catalogue, string name, int? exceptCode) =>
        catalogue.All.Any(t => t.Code != exceptCode && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    private static string Clean(string name) => string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static ProductionStageViewModel Copy(ProductionStageViewModel t) => new()
    {
        Code = t.Code, Name = t.Name, DefaultName = t.DefaultName, IsBuiltIn = t.IsBuiltIn,
        IsHidden = t.IsHidden, SortOrder = t.SortOrder, Phase = t.Phase, UsedBy = t.UsedBy
    };
}
