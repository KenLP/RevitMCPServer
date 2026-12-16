using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RevitMCPAddin.Commands;

/// <summary>How an element the caller did not name was affected by a write.</summary>
public enum SideEffect
{
    /// <summary>Removed from the model together with a named element.</summary>
    Deleted,
    /// <summary>Uses a type whose parameter was written, so it carries the new value.</summary>
    TypeChanged,
    /// <summary>Moved or turned, size unchanged.</summary>
    Moved,
    /// <summary>Length, size or extents changed.</summary>
    Reshaped,
}

/// <summary>One affected element. Null <c>Mark</c>/<c>Type</c>/<c>Name</c> are left out of the result.</summary>
public sealed record AffectedElement(long Id, string Category, string? BuiltInCategory, SideEffect Effect,
    string? Mark = null, string? Type = null, string? Name = null);

/// <summary>
/// Where an element sits, as plain numbers (feet, radians) so two states can be compared without Revit.
/// <c>Point</c> = x, y, z, rotation. <c>Curve</c> = both end points. <c>Box</c> = min, max.
/// <c>Length</c> = curve length, or a room's perimeter; 0 for other elements.
/// </summary>
public sealed record Placement(double[]? Point, double[]? Curve, double Length, double[]? Box);

/// <summary>
/// <c>data.alsoAffected</c>: the 3D model elements a write affected that the caller did not name,
/// grouped by category and effect. Pure logic; <see cref="ModelWatch"/> reads the model.
/// <c>status</c> keeps "nothing else was affected" apart from "this was not worked out":
/// <c>complete</c>, <c>partial</c> (the groups are a minimum) or <c>not_computed</c> (no groups at all).
/// </summary>
public static class SideEffects
{
    public const string Key = "alsoAffected";

    /// <summary>Elements listed per group and over all groups. Counts are never cut.</summary>
    public const int MaxPerGroup = 25, MaxTotal = 100;

    private const double LengthTol = 1e-3, AngleTol = 1e-4;

    /// <summary>
    /// Model categories that are not building elements: drawing aids, reference points, the parts a
    /// sketch is made of. Compared by enum name so this stays testable without Revit.
    /// </summary>
    private static readonly HashSet<string> NotPhysical = new(StringComparer.Ordinal)
    {
        "OST_SketchLines", "OST_Cameras", "OST_Sheets", "OST_Views", "OST_Viewers", "OST_SectionBox",
        "OST_ProjectBasePoint", "OST_SharedBasePoint", "OST_CoordinateSystem", "OST_Materials",
        "OST_ProjectInformation", "OST_CurtainGrids", "OST_CurtainGridsWall", "OST_CurtainGridsRoof",
        "OST_CurtainGridsSystem", "OST_CurtainGridsCurtaSystem", "OST_Constraints", "OST_WeakDims",
        "OST_DetailComponents", "OST_IOSSketchGrid", "OST_SunStudy", "OST_Schedules",
        "INVALID",
    };

    /// <summary>
    /// A 3D element of the model: has a model category, belongs to no single view, is not a type and
    /// is not one of the drawing aids above. Dimensions, tags and text are annotation categories.
    /// </summary>
    public static bool IsModel3D(bool modelCategory, bool viewSpecific, bool isType, string? builtInCategory) =>
        modelCategory && !viewSpecific && !isType &&
        (builtInCategory is null || !NotPhysical.Contains(builtInCategory));

    /// <summary>What happened between two placements of one element, or null when nothing did.</summary>
    public static SideEffect? Compare(Placement before, Placement after)
    {
        if (before.Point is { } p0 && after.Point is { } p1)
        {
            if (Apart(p0, p1, 0) || AngleApart(p0[3], p1[3])) return SideEffect.Moved;
            if (Math.Abs(before.Length - after.Length) > LengthTol) return SideEffect.Reshaped;
            return CompareBox(before.Box, after.Box) is null ? null : SideEffect.Reshaped;
        }
        if (before.Curve is { } c0 && after.Curve is { } c1)
        {
            if (Math.Abs(before.Length - after.Length) > LengthTol) return SideEffect.Reshaped;
            if (Apart(c0, c1, 0) || Apart(c0, c1, 3)) return SideEffect.Moved;
            return CompareBox(before.Box, after.Box) is null ? null : SideEffect.Reshaped;
        }
        return CompareBox(before.Box, after.Box);
    }

    private static SideEffect? CompareBox(double[]? a, double[]? b)
    {
        if (a is null && b is null) return null;
        if (a is null || b is null) return SideEffect.Reshaped;
        if (!Apart(a, b, 0) && !Apart(a, b, 3)) return null;
        for (var i = 0; i < 3; i++)
            if (Math.Abs((a[i + 3] - a[i]) - (b[i + 3] - b[i])) > LengthTol) return SideEffect.Reshaped;
        return SideEffect.Moved;
    }

    private static bool Apart(double[] a, double[] b, int at)
    {
        double x = a[at] - b[at], y = a[at + 1] - b[at + 1], z = a[at + 2] - b[at + 2];
        return Math.Sqrt(x * x + y * y + z * z) > LengthTol;
    }

    private static bool AngleApart(double a, double b) =>
        Math.Abs(Math.IEEERemainder(a - b, 2 * Math.PI)) > AngleTol;

    /// <summary>
    /// Groups the elements. Named ids are dropped; an element found twice keeps the effect that comes
    /// first in <see cref="SideEffect"/>. A <paramref name="gap"/> (what was not checked) makes the
    /// status <c>partial</c>.
    /// </summary>
    public static JsonObject Report(IEnumerable<AffectedElement> items, ICollection<long> named, string? gap = null)
    {
        var skip = new HashSet<long>(named);
        var groups = items.Where(e => !skip.Contains(e.Id))
            .GroupBy(e => e.Id).Select(g => g.OrderBy(e => e.Effect).First())
            .GroupBy(e => (e.Category, e.BuiltInCategory, e.Effect))
            .OrderBy(g => g.Key.Effect).ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key.Category, StringComparer.Ordinal)
            .Select(g => g.OrderBy(e => e.Id).ToList()).ToList();

        // Small groups get their room first, so 300 supports cannot crowd out 8 doors.
        var room = new Dictionary<List<AffectedElement>, int>();
        var left = MaxTotal;
        foreach (var g in groups.OrderBy(g => g.Count))
            left -= room[g] = Math.Min(Math.Min(g.Count, MaxPerGroup), left / (groups.Count - room.Count));

        var list = new JsonArray();
        foreach (var g in groups)
        {
            var shown = g.Take(room[g]).ToList();
            var entry = new JsonObject
            {
                ["category"] = g[0].Category,
                ["builtInCategory"] = g[0].BuiltInCategory,
                ["effect"] = Name(g[0].Effect),
                ["count"] = g.Count,
                ["elements"] = new JsonArray(shown.Select(e => (JsonNode?)ToJson(e)).ToArray()),
            };
            if (shown.Count < g.Count) entry["notListed"] = g.Count - shown.Count;
            list.Add(entry);
        }

        var report = new JsonObject
        {
            ["status"] = gap is null ? "complete" : "partial",
            ["total"] = groups.Sum(g => g.Count),
            ["groups"] = list,
        };
        if (gap is not null) report["note"] = gap;
        return report;
    }

    /// <summary>Says that side effects are unknown. Carries no groups, so it cannot read as "none".</summary>
    public static JsonObject NotComputed(string why) => new() { ["status"] = "not_computed", ["note"] = why };

    /// <summary>
    /// Names one exact deletion: the requested ids and what would go with them. Derived from both, so a
    /// caller gets it only from the answer that lists the losses, and it stops matching when they change.
    /// </summary>
    public static string ConfirmToken(IEnumerable<long> named, IEnumerable<long> lost)
    {
        static string List(IEnumerable<long> ids) => string.Join(",", ids.Distinct().OrderBy(i => i));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{List(named)}|{List(lost)}"));
        return "del_" + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }

    /// <summary>The refusal of a deletion that would take unnamed elements, or null when it may go on.</summary>
    public static RevitCommandException? RefuseDelete(string token, string? given, JsonObject report)
    {
        if (string.Equals(token, given?.Trim(), StringComparison.Ordinal)) return null;
        var why = string.IsNullOrWhiteSpace(given)
            ? "This also deletes elements that were not named."
            : "confirmToken does not match what would be deleted now.";
        return new RevitCommandException("confirmation_required",
            $"{why} Nothing was deleted. data.alsoAffected lists them; the same call with data.confirmToken " +
            "as confirmToken deletes them too.")
        {
            Details = new JsonObject { [Key] = report, ["confirmToken"] = token },
        };
    }

    /// <summary>
    /// For a write that changed or deleted existing elements and has no report of its own: say so.
    /// Renaming moves nothing and reports its instances itself.
    /// </summary>
    public static void MarkIfMissing(string command, JsonObject data)
    {
        if (data.ContainsKey(Key) || command == "rename_element") return;
        var (_, modified, deleted) = Affected.Read(data["affected"]);
        if (modified.Length + deleted.Length > 0)
            data[Key] = NotComputed($"'{command}' does not report which other elements it affected.");
    }

    private static string Name(SideEffect e) => e switch
    {
        SideEffect.Deleted => "deleted",
        SideEffect.TypeChanged => "type_changed",
        SideEffect.Moved => "moved",
        _ => "reshaped",
    };

    private static JsonObject ToJson(AffectedElement e)
    {
        var o = new JsonObject { ["id"] = e.Id };
        if (!string.IsNullOrEmpty(e.Mark)) o["mark"] = e.Mark;
        if (!string.IsNullOrEmpty(e.Type)) o["type"] = e.Type;
        if (!string.IsNullOrEmpty(e.Name)) o["name"] = e.Name;
        return o;
    }
}

/// <summary>
/// Caps how many element positions one request may read while looking for moved elements, so a long
/// batch on a large model does not scan the whole model at every step. Counted in elements, not time,
/// so a dry-run and the real run cover the same ground.
/// </summary>
public sealed class ScanBudget
{
    public const int Default = 100_000;
    private int _left;

    public ScanBudget(int reads = Default) => _left = reads;

    public bool Exhausted => _left <= 0;

    /// <summary>Takes a before-and-after scan of <paramref name="elements"/>; a refusal ends the budget.</summary>
    public bool TryTake(int elements)
    {
        var need = 2L * elements;
        if (Exhausted || need > _left) { _left = 0; return false; }
        _left -= (int)need;
        return true;
    }
}
