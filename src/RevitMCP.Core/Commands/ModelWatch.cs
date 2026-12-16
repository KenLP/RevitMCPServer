using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace RevitMCPAddin.Commands;

/// <summary>
/// Reads the model around a write to fill <c>data.alsoAffected</c> (see <see cref="SideEffects"/>).
/// <see cref="Start"/> before the write, <see cref="Finish"/> after it, inside the command's own
/// transaction, so a dry-run reports the same as a real run. A failure in here never fails the write:
/// it comes back as <c>not_computed</c> with the reason.
/// </summary>
public sealed class ModelWatch
{
    private readonly Document _doc;
    private Dictionary<long, (Placement Place, string Category, string? Bic)>? _before;
    private string? _gap;
    private string? _error;

    private ModelWatch(Document doc) => _doc = doc;

    /// <param name="named">The elements the caller is about to change.</param>
    /// <param name="geometry">False when the write cannot move anything (a text value): no scan.</param>
    public static ModelWatch Start(CommandContext ctx, IReadOnlyCollection<long> named, bool geometry = true)
    {
        var watch = new ModelWatch(ctx.RequireDoc());
        if (!geometry) return watch;
        try
        {
            IReadOnlyList<Element>? all = ctx.Scans.Exhausted ? null : Instances(watch._doc).ToList();
            if (all is null || !ctx.Scans.TryTake(all.Count))
            {
                all = Related(watch._doc, named);
                watch._gap = "The model is too large to check every element: only hosted, dependent, joined and " +
                             "connected elements, group members and elements on the named level were checked for movement. " +
                             "Others may have moved too.";
            }
            watch._before = new(all.Count);
            foreach (var e in all)
                watch._before[e.Id.Value] = (Place(e), e.Category.Name, Bic(e));
        }
        catch (Exception ex) { watch._error = Describe(ex); }
        return watch;
    }

    /// <param name="named">Left out of the report: the ids the caller gave or selected.</param>
    /// <param name="changedTypes">Types whose parameters were written; their instances are reported.</param>
    public JsonObject Finish(ICollection<long> named, IEnumerable<long>? changedTypes = null)
    {
        if (_error is not null) return SideEffects.NotComputed(_error);
        try
        {
            var found = new List<AffectedElement>();
            var types = new HashSet<long>(changedTypes ?? Enumerable.Empty<long>());
            if (types.Count > 0)
                found.AddRange(Instances(_doc).Where(e => types.Contains(e.GetTypeId().Value))
                    .Select(e => Info(_doc, e, SideEffect.TypeChanged)));

            if (_before is not null)
            {
                // Hosted and joined elements only follow once the model is regenerated.
                _doc.Regenerate();
                foreach (var (id, b) in _before)
                {
                    var e = _doc.GetElement(new ElementId(id));
                    if (e is null)
                        found.Add(new AffectedElement(id, b.Category, b.Bic, SideEffect.Deleted));
                    else if (SideEffects.Compare(b.Place, Place(e)) is { } effect)
                        found.Add(Info(_doc, e, effect));
                }
            }
            return SideEffects.Report(found, named, _gap);
        }
        catch (Exception ex) { return SideEffects.NotComputed(Describe(ex)); }
    }

    /// <summary>
    /// Deletes <paramref name="ids"/> and reports what went with them. A deleted element can no longer
    /// be read, and only deleting tells what Revit removes, so the delete runs once in a
    /// SubTransaction that is rolled back, the lost elements are read, then it runs for real.
    /// </summary>
    /// <returns>A confirm token when the host asks to confirm such deletions and there is one to confirm.</returns>
    public static (ICollection<ElementId> Deleted, JsonObject Report, string? ConfirmToken) Delete(
        CommandContext ctx, ICollection<ElementId> ids)
    {
        var doc = ctx.RequireDoc();
        var named = ids.Select(i => i.Value).ToList();
        ICollection<ElementId> probe;
        using (var sub = new SubTransaction(doc))
        {
            sub.Start();
            probe = doc.Delete(ids);
            sub.RollBack();
        }

        var lost = new List<AffectedElement>();
        string? error = null;
        try
        {
            foreach (var id in probe)
                if (doc.GetElement(id) is Element e && Is3D(e)) lost.Add(Info(doc, e, SideEffect.Deleted));
        }
        catch (Exception ex) { error = Describe(ex); }

        string? token = null;
        if (ctx.ConfirmDeletes)
        {
            // Losses that could not be read count too: unknown is not a reason to let them go.
            var others = (error is null ? lost.Select(e => e.Id) : probe.Select(i => i.Value)).Except(named).ToList();
            if (others.Count > 0)
            {
                token = SideEffects.ConfirmToken(named, others);
                var report = error is null ? SideEffects.Report(lost, named) : SideEffects.NotComputed(error);
                if (!ctx.DryRun &&
                    SideEffects.RefuseDelete(token, P.StrOrNull(ctx.Parameters, "confirmToken"), report) is { } refusal)
                    throw refusal;
            }
        }

        var deleted = doc.Delete(ids);
        if (error is not null) return (deleted, SideEffects.NotComputed(error), token);

        var unread = deleted.Except(probe).Count();
        return (deleted, SideEffects.Report(lost, named,
            unread == 0 ? null : $"{unread} more deleted element(s) could not be identified; see deletedIds."), token);
    }

    /// <summary>Only numbers, yes/no values and references to other elements can drive geometry.</summary>
    public static bool CanMoveGeometry(Parameter? p) => p is not null && p.StorageType != StorageType.String;

    /// <summary><see cref="CanMoveGeometry(Parameter)"/> by id and name; false when either is missing.</summary>
    public static bool CanMoveGeometry(Document doc, long id, string parameter) =>
        CanMoveGeometry(doc.GetElement(new ElementId(id))?.LookupParameter(parameter));

    /// <summary>The ids that are element types.</summary>
    public static List<long> TypesIn(Document doc, IEnumerable<long> ids) =>
        ids.Distinct().Where(id => doc.GetElement(new ElementId(id)) is ElementType).ToList();

    private static IEnumerable<Element> Instances(Document doc) =>
        new FilteredElementCollector(doc).WhereElementIsNotElementType().WhereElementIsViewIndependent().Where(Is3D);

    private static bool Is3D(Element e)
    {
        // Lines (sketches, railing paths, room and area boundaries) are drawing aids, not building elements.
        if (e is CurveElement) return false;
        var category = e.Category;
        return category is not null && SideEffects.IsModel3D(category.CategoryType == CategoryType.Model,
                   e.ViewSpecific, e is ElementType, Bic(e))
               && (e.Location is LocationPoint or LocationCurve || e.get_BoundingBox(null) is not null);
    }

    private static string? Bic(Element e) => e.Category?.BuiltInCategory.ToString();

    private static AffectedElement Info(Document doc, Element e, SideEffect effect)
    {
        var type = doc.GetElement(e.GetTypeId())?.Name;
        return new AffectedElement(e.Id.Value, e.Category.Name, Bic(e), effect,
            e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString(), type, type is null ? e.Name : null);
    }

    private static Placement Place(Element e)
    {
        double[]? point = null, curve = null;
        var length = 0.0;
        switch (e.Location)
        {
            case LocationPoint lp:
                var rotation = 0.0;
                try { rotation = lp.Rotation; } catch { /* rooms and some families have none */ }
                try { point = new[] { lp.Point.X, lp.Point.Y, lp.Point.Z, rotation }; } catch { }
                break;
            case LocationCurve { Curve: { IsBound: true } c }:
                XYZ a = c.GetEndPoint(0), b = c.GetEndPoint(1);
                curve = new[] { a.X, a.Y, a.Z, b.X, b.Y, b.Z };
                length = c.Length;
                break;
        }
        var bb = e.get_BoundingBox(null);
        var box = bb is null ? null : new[] { bb.Min.X, bb.Min.Y, bb.Min.Z, bb.Max.X, bb.Max.Y, bb.Max.Z };
        if (e is SpatialElement room && Boundary(room) is { } edge)
        {
            // Inside a transaction Revit still returns a room's old area and box, even after
            // Regenerate; the boundary is worked out on demand and already follows the walls.
            length = edge.Length;
            box = new[] { edge.MinX, edge.MinY, box?[2] ?? 0, edge.MaxX, edge.MaxY, box?[5] ?? 0 };
        }
        return new Placement(point, curve, length, box);
    }

    /// <summary>Perimeter and plan extents of a room, space or area; null when it is not enclosed.</summary>
    private static (double Length, double MinX, double MinY, double MaxX, double MaxY)? Boundary(SpatialElement room)
    {
        var curves = room.GetBoundarySegments(new SpatialElementBoundaryOptions())?
            .SelectMany(loop => loop).Select(s => s.GetCurve()).ToList();
        if (curves is null || curves.Count == 0) return null;
        var ends = curves.SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).ToList();
        return (curves.Sum(c => c.Length), ends.Min(p => p.X), ends.Min(p => p.Y), ends.Max(p => p.X), ends.Max(p => p.Y));
    }

    /// <summary>The elements most likely to follow the named ones, for a model too large to scan.</summary>
    private static List<Element> Related(Document doc, IEnumerable<long> named)
    {
        var seeds = new HashSet<long>(named);
        var found = new HashSet<ElementId>();
        foreach (var seed in seeds)
        {
            if (doc.GetElement(new ElementId(seed)) is not Element e) continue;
            found.UnionWith(e.GetDependentElements(null));
            if (e is Level)
                found.UnionWith(new FilteredElementCollector(doc).WherePasses(new ElementLevelFilter(e.Id)).ToElementIds());
            if (e is Group g) found.UnionWith(g.GetMemberIds());
            if (e is ElementType) continue;
            if (e is HostObject host) found.UnionWith(host.FindInserts(true, true, true, true));
            try { found.UnionWith(JoinGeometryUtils.GetJoinedElements(doc, e)); } catch { /* not joinable */ }
            if (e.Location is LocationCurve curve)
                for (var end = 0; end < 2; end++)
                    try { foreach (Element j in curve.get_ElementsAtJoin(end)) found.Add(j.Id); }
                    catch { /* this curve has no joins */ }
            var connectors = (e as MEPCurve)?.ConnectorManager ?? (e as FamilyInstance)?.MEPModel?.ConnectorManager;
            if (connectors is not null)
                foreach (Connector c in connectors.Connectors)
                    if (c.IsConnected)
                        foreach (Connector r in c.AllRefs) found.Add(r.Owner.Id);
        }
        // Face-based families survive their host, so they are not among its dependents.
        found.UnionWith(new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
            .Where(f => f.Host is { } h && seeds.Contains(h.Id.Value)).Select(f => f.Id));
        return found.Select(doc.GetElement).Where(e => e is not null && Is3D(e)).ToList();
    }

    private static string Describe(Exception ex) =>
        $"Working out the other affected elements failed: {ex.GetType().Name}: {ex.Message}";
}
