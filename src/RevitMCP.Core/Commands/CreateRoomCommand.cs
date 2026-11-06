using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMCPAddin.Commands;

/// <summary>
/// Place a Room at a given point.
///
/// Params:
///   - location:   { x, y, z? }, required — point inside the room-bounding walls
///   - levelName:  string, optional (defaults to lowest level)
///   - name:       string, optional. Applied exactly or the command fails and no room is created.
///   - number:     string, optional. Same contract. Revit allows duplicate room names and numbers.
///   - phase:      string, optional — phase name. Omitted: Revit puts the room in the project's LAST
///                 phase, whatever the active view shows. Given: the point must lie in a closed region
///                 of that phase, or the command fails and no room is created.
///   - units:      "meters"|"feet"
/// The result reports the phase the room ended up in.
/// </summary>
public sealed class CreateRoomCommand : IRevitCommand, IVerifiableCommand
{
    public string Name => "create_room";
    public bool IsReadOnly => false;

    public JsonNode? Execute(CommandContext ctx)
    {
        var doc = ctx.RequireDoc();
        var p = ctx.Parameters;
        var units = P.Units(p);

        var location = P.Xyz(p, "location", units);
        var level = CreateWallCommand.ResolveLevel(doc, P.StrOrNull(p, "levelName"));

        var pt = new UV(location.X, location.Y);
        var phaseName = P.StrOrNull(p, "phase");
        var room = string.IsNullOrWhiteSpace(phaseName)
            ? doc.Create.NewRoom(level, pt)
            : RoomPlacement.InPhase(doc, level, RoomPlacement.Phase(doc, phaseName!), pt);

        // A refused value used to escape as Revit's raw exception (command_failed 500).
        var nameVal = P.StrOrNull(p, "name");
        if (!string.IsNullOrWhiteSpace(nameVal))
            NameRules.ApplyRoomName(room, nameVal!);

        var numberVal = P.StrOrNull(p, "number");
        if (!string.IsNullOrWhiteSpace(numberVal))
            NameRules.ApplyRoomNumber(room, numberVal!);

        return new JsonObject
        {
            ["affected"] = Affected.Created(room.Id.Value),
            ["id"] = room.Id.Value,
            ["name"] = room.Name,
            ["number"] = room.Number,
            ["levelName"] = level.Name,
            ["phase"] = RoomPlacement.PhaseOf(room),
        };
    }
    /// <summary>
    /// The room must survive the commit (Revit can delete a room placed in a region it cannot keep)
    /// and hold the requested name, number and phase.
    /// </summary>
    public VerifyResult Verify(CommandContext ctx, JsonObject result)
    {
        var wantName = P.StrOrNull(ctx.Parameters, "name");
        var wantNumber = P.StrOrNull(ctx.Parameters, "number");
        var wantPhase = P.StrOrNull(ctx.Parameters, "phase");
        return ReadBack.Created(ctx.RequireDoc(), result,
            e => string.IsNullOrWhiteSpace(wantName) ? null
                : ReadBack.Text("name", wantName, e.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()),
            e => string.IsNullOrWhiteSpace(wantNumber) ? null
                : ReadBack.Text("number", wantNumber, ((Autodesk.Revit.DB.Architecture.Room)e).Number),
            e => string.IsNullOrWhiteSpace(wantPhase) ? null
                : ReadBack.Text("phase", RoomPlacement.Phase(ctx.RequireDoc(), wantPhase!).Name,
                    RoomPlacement.PhaseOf((Autodesk.Revit.DB.Architecture.Room)e)));
    }
}

/// <summary>
/// Places a room in a chosen phase. Revit has no NewRoom(level, point, phase): NewRoom(level, point)
/// always uses the last phase, and a phase can only be given with a plan circuit, which has no
/// point-in-region test. So circuits are tried nearest first: an empty one by placing the room and
/// asking it whether it holds the point, rolling back if not; when a room already occupies the point,
/// the circuit that room stands in, which adds a second room there as NewRoom(level, point) would.
/// </summary>
internal static class RoomPlacement
{
    /// <summary>Height above the level at which a point is tested, inside any room's volume.</summary>
    private const double TestHeightFeet = 1.0;

    internal static Room InPhase(Document doc, Level level, Phase phase, UV point)
    {
        doc.Regenerate();
        var at = At(level, point);
        var occupant = doc.GetRoomAtPoint(at, phase);
        var circuits = doc.get_PlanTopology(level, phase).Circuits.Cast<PlanCircuit>()
            .OrderBy(c => c.GetPointInside().DistanceTo(point)).ToList();

        if (occupant is not null)
        {
            var held = circuits.FirstOrDefault(c => IsRoomOf(doc, occupant, level, phase, c));
            if (held is not null) return Anchor(Place(doc, phase, held), point);
        }
        else
        {
            // Filtered up front: IsRoomLocated stops being reliable after the first rollback.
            foreach (var circuit in circuits.Where(c => !c.IsRoomLocated).ToList())
            {
                using var sub = new SubTransaction(doc);
                sub.Start();
                var room = Place(doc, phase, circuit);
                if (room.IsPointInRoom(at))
                {
                    Anchor(room, point);
                    sub.Commit();
                    return room;
                }
                sub.RollBack();
            }
        }

        throw new RevitCommandException("invalid_parameter",
            $"No closed region at that point on level '{level.Name}' in phase '{phase.Name}'. " +
            "Walls exist per phase: one created in a later phase does not bound a room in this one.");
    }

    internal static Phase Phase(Document doc, string name)
    {
        var phases = doc.Phases.Cast<Phase>().ToList();
        var match = Pick(phases.Select(ph => ph.Name), name)
            ?? throw new RevitCommandException("invalid_parameter",
                $"No phase named '{name}'. Phases: {string.Join(", ", phases.Select(ph => ph.Name))}.");
        return phases.First(ph => ph.Name == match);
    }

    /// <summary>The phase name that <paramref name="want"/> means; Revit's names are unique ignoring case.</summary>
    internal static string? Pick(IEnumerable<string> names, string want) =>
        names.FirstOrDefault(n => string.Equals(n, want.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static string? PhaseOf(Room room)
    {
        var id = room.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId();
        return id is null ? null : room.Document.GetElement(id)?.Name;
    }

    private static Room Place(Document doc, Phase phase, PlanCircuit circuit)
    {
        var room = doc.Create.NewRoom(doc.Create.NewRoom(phase), circuit);
        doc.Regenerate(); // the room has no extent to test until then
        return room;
    }

    private static Room Anchor(Room room, UV point)
    {
        if (room.Location is LocationPoint anchor)
            anchor.Point = new XYZ(point.U, point.V, anchor.Point.Z);
        return room;
    }

    private static bool IsRoomOf(Document doc, Room occupant, Level level, Phase phase, PlanCircuit circuit) =>
        doc.GetRoomAtPoint(At(level, circuit.GetPointInside()), phase)?.Id == occupant.Id;

    private static XYZ At(Level level, UV point) =>
        new(point.U, point.V, level.ProjectElevation + TestHeightFeet);
}
