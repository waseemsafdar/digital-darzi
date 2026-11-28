using System.Text.Json;
using Domain.Enums;

namespace Domain.Entities;

/// <summary>Which garment types a <see cref="GarmentAttribute"/> applies to. Empty = every type.</summary>
public static class GarmentAttributeScope
{
    /// <remarks>
    /// <see cref="Set"/> always writes the two columns consistently: one type ⇒ GarmentType = it and the
    /// list holds just it; several ⇒ GarmentType null; none ⇒ both null. Any other combination was written
    /// by code that only knows GarmentType (an older API build, or rows from before the list existed), so
    /// GarmentType wins. This keeps edits made during a rolling deploy correct without a repair script.
    /// </remarks>
    public static List<GarmentType> TypesOf(GarmentAttribute a)
    {
        var list = string.IsNullOrWhiteSpace(a.GarmentTypesJson)
            ? new List<GarmentType>()
            : JsonSerializer.Deserialize<List<GarmentType>>(a.GarmentTypesJson) ?? new();

        if (a.GarmentType is { } single)
            return list.Count == 1 && list[0] == single ? list : new List<GarmentType> { single };
        // GarmentType null: a real multi-type list has 2+ entries; a 1-entry list was widened to "all" by old code.
        return list.Count >= 2 ? list : new List<GarmentType>();
    }

    public static bool AppliesTo(GarmentAttribute a, GarmentType garment)
    {
        var types = TypesOf(a);
        return types.Count == 0 || types.Contains(garment);
    }

    /// <summary>True when two scopes share at least one garment type ("every type" overlaps everything).</summary>
    public static bool Overlaps(IReadOnlyCollection<GarmentType> a, IReadOnlyCollection<GarmentType> b)
        => a.Count == 0 || b.Count == 0 || a.Intersect(b).Any();

    /// <summary>Writes the scope to both columns.</summary>
    public static void Set(GarmentAttribute a, IReadOnlyCollection<GarmentType> types)
    {
        var distinct = types.Distinct().OrderBy(t => (int)t).ToList();
        a.GarmentTypesJson = distinct.Count > 0 ? JsonSerializer.Serialize(distinct) : null;
        a.GarmentType = distinct.Count == 1 ? distinct[0] : null;
    }
}
