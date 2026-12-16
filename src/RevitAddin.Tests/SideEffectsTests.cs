using System.Linq;
using System.Text.Json.Nodes;
using RevitMCPAddin.Commands;
using RevitMCPAddin.Server;
using Xunit;

namespace RevitMCPAddin.Tests;

public class SideEffectsTests
{
    private static AffectedElement Door(long id, SideEffect effect = SideEffect.Deleted) =>
        new(id, "Doors", "OST_Doors", effect, $"D{id}", "0915 x 2134mm");

    private static AffectedElement Window(long id) => new(id, "Windows", "OST_Windows", SideEffect.Deleted);

    private static Placement Point(double x, double rotation = 0, double width = 1) =>
        new(new[] { x, 0, 0, rotation }, null, 0, new[] { x, 0, 0, x + width, 1, 1 });

    private static Placement Curve(double x0, double x1, double y = 0) =>
        new(null, new[] { x0, y, 0, x1, y, 0 }, x1 - x0, new[] { x0, y, 0, x1, y + 1, 1 });

    // ── what counts as a 3D model element ──

    [Theory]
    [InlineData(true, false, false, "OST_Doors", true)]
    [InlineData(true, false, false, "OST_Rooms", true)]
    [InlineData(false, false, false, "OST_Dimensions", false)]
    [InlineData(false, true, false, "OST_DoorTags", false)]
    [InlineData(true, true, false, "OST_Lines", false)]
    [InlineData(true, false, true, "OST_Doors", false)]
    [InlineData(true, false, false, "OST_SketchLines", false)]
    [InlineData(true, false, false, null, true)]
    public void IsModel3D_keeps_physical_elements(bool model, bool viewSpecific, bool type, string? bic, bool expected) =>
        Assert.Equal(expected, SideEffects.IsModel3D(model, viewSpecific, type, bic));

    // ── grouping ──

    [Fact]
    public void Report_groups_by_category_and_leaves_out_the_named_elements()
    {
        var wall = new AffectedElement(1, "Walls", "OST_Walls", SideEffect.Deleted);
        var r = SideEffects.Report(new[] { wall, Window(5), Door(3), Door(2) }, new long[] { 1 });

        Assert.Equal("complete", (string?)r["status"]);
        Assert.Equal(3, (int)r["total"]!);
        var groups = r["groups"]!.AsArray();
        Assert.Equal(new[] { "Doors", "Windows" }, groups.Select(g => (string?)g!["category"]));
        var doors = groups[0]!;
        Assert.Equal("OST_Doors", (string?)doors["builtInCategory"]);
        Assert.Equal("deleted", (string?)doors["effect"]);
        Assert.Equal(2, (int)doors["count"]!);
        Assert.Equal("""[{"id":2,"mark":"D2","type":"0915 x 2134mm"},{"id":3,"mark":"D3","type":"0915 x 2134mm"}]""",
            doors["elements"]!.ToJsonString());
        Assert.Null(doors["notListed"]);
    }

    [Fact]
    public void Report_with_nothing_found_is_complete_and_empty()
    {
        var r = SideEffects.Report(System.Array.Empty<AffectedElement>(), new long[] { 1 });
        Assert.Equal("complete", (string?)r["status"]);
        Assert.Equal(0, (int)r["total"]!);
        Assert.Empty(r["groups"]!.AsArray());
    }

    [Fact]
    public void Report_counts_an_element_once_under_its_first_effect()
    {
        var r = SideEffects.Report(new[] { Door(2, SideEffect.Reshaped), Door(2, SideEffect.TypeChanged) }, new long[0]);
        Assert.Equal(1, (int)r["total"]!);
        Assert.Equal("type_changed", (string?)Assert.Single(r["groups"]!.AsArray())!["effect"]);
    }

    [Fact]
    public void Report_splits_one_category_by_effect()
    {
        var r = SideEffects.Report(new[] { Door(2, SideEffect.Moved), Door(3, SideEffect.Reshaped) }, new long[0]);
        Assert.Equal(new[] { "moved", "reshaped" }, r["groups"]!.AsArray().Select(g => (string?)g!["effect"]));
    }

    [Fact]
    public void Report_cuts_the_list_but_never_the_count()
    {
        var r = SideEffects.Report(Enumerable.Range(1, 40).Select(i => Door(i)), new long[0]);
        var g = Assert.Single(r["groups"]!.AsArray())!;
        Assert.Equal(40, (int)r["total"]!);
        Assert.Equal(40, (int)g["count"]!);
        Assert.Equal(SideEffects.MaxPerGroup, g["elements"]!.AsArray().Count);
        Assert.Equal(40 - SideEffects.MaxPerGroup, (int)g["notListed"]!);
        Assert.Equal("complete", (string?)r["status"]);
    }

    [Fact]
    public void Report_caps_the_list_over_all_groups()
    {
        var items = Enumerable.Range(0, 6).SelectMany(c => Enumerable.Range(0, 30)
            .Select(i => new AffectedElement(c * 100 + i, $"Category {c}", null, SideEffect.Moved)));
        var groups = SideEffects.Report(items, new long[0])["groups"]!.AsArray();
        Assert.Equal(6, groups.Count);
        Assert.Equal(SideEffects.MaxTotal, groups.Sum(g => g!["elements"]!.AsArray().Count));
        Assert.All(groups, g => Assert.Equal(30, (int)g!["count"]!));
        Assert.All(groups, g => Assert.InRange(g!["elements"]!.AsArray().Count, 16, 17));
    }

    [Fact]
    public void Report_lists_a_small_group_in_full_beside_large_ones()
    {
        var items = Enumerable.Range(0, 8).SelectMany(c => Enumerable.Range(0, 300)
                .Select(i => new AffectedElement(1000 + c * 1000 + i, $"Category {c}", null, SideEffect.Moved)))
            .Concat(Enumerable.Range(1, 8).Select(i => Door(i, SideEffect.Moved)));
        var doors = SideEffects.Report(items, new long[0])["groups"]!.AsArray().Single(g => (string?)g!["category"] == "Doors")!;
        Assert.Equal(8, doors["elements"]!.AsArray().Count);
        Assert.Null(doors["notListed"]);
    }

    // ── unknown is never reported as none ──

    [Fact]
    public void Report_with_a_gap_is_partial()
    {
        var r = SideEffects.Report(new[] { Door(2) }, new long[0], "not everything was checked");
        Assert.Equal("partial", (string?)r["status"]);
        Assert.Equal("not everything was checked", (string?)r["note"]);
    }

    [Fact]
    public void NotComputed_carries_no_groups_and_no_total()
    {
        var r = SideEffects.NotComputed("why");
        Assert.Equal("""{"status":"not_computed","note":"why"}""", r.ToJsonString());
    }

    [Fact]
    public void MarkIfMissing_marks_a_change_without_a_report()
    {
        var data = new JsonObject { ["affected"] = Affected.Modified(7) };
        SideEffects.MarkIfMissing("mirror_element", data);
        Assert.Equal("not_computed", (string?)data["alsoAffected"]!["status"]);
        Assert.Contains("mirror_element", (string?)data["alsoAffected"]!["note"]);
    }

    [Fact]
    public void MarkIfMissing_leaves_other_results_alone()
    {
        var created = new JsonObject { ["affected"] = Affected.Created(7) };
        var silent = new JsonObject { ["id"] = 7 };
        var renamed = new JsonObject { ["affected"] = Affected.Modified(7) };
        var reported = new JsonObject
        {
            ["affected"] = Affected.Modified(7),
            ["alsoAffected"] = SideEffects.Report(new[] { Door(2) }, new long[0]),
        };
        SideEffects.MarkIfMissing("create_wall", created);
        SideEffects.MarkIfMissing("pack_command", silent);
        SideEffects.MarkIfMissing("rename_element", renamed);
        SideEffects.MarkIfMissing("move_element", reported);
        Assert.Null(created["alsoAffected"]);
        Assert.Null(silent["alsoAffected"]);
        Assert.Null(renamed["alsoAffected"]);
        Assert.Equal("complete", (string?)reported["alsoAffected"]!["status"]);
    }

    // ── confirming a delete ──

    [Fact]
    public void ConfirmToken_ignores_order_and_repeats_but_not_content()
    {
        var token = SideEffects.ConfirmToken(new long[] { 1, 2 }, new long[] { 5, 6 });
        Assert.StartsWith("del_", token);
        Assert.Equal(token, SideEffects.ConfirmToken(new long[] { 2, 1, 1 }, new long[] { 6, 5 }));
        Assert.NotEqual(token, SideEffects.ConfirmToken(new long[] { 1, 2 }, new long[] { 5, 6, 7 }));
        Assert.NotEqual(token, SideEffects.ConfirmToken(new long[] { 1, 2, 5 }, new long[] { 6 }));
    }

    [Theory]
    [InlineData(null, "not named")]
    [InlineData(" ", "not named")]
    [InlineData("del_other", "does not match")]
    public void RefuseDelete_returns_the_list_and_the_token(string? given, string reason)
    {
        var refusal = SideEffects.RefuseDelete("del_abc", given, SideEffects.Report(new[] { Door(2) }, new long[0]))!;
        Assert.Equal("confirmation_required", refusal.Code);
        Assert.Contains(reason, refusal.Message);
        Assert.Contains("Nothing was deleted", refusal.Message);
        Assert.Equal("del_abc", (string?)refusal.Details!["confirmToken"]);
        Assert.Equal(1, (int)refusal.Details!["alsoAffected"]!["total"]!);
    }

    [Fact]
    public void RefuseDelete_lets_the_matching_token_through() =>
        Assert.Null(SideEffects.RefuseDelete("del_abc", "del_abc", new JsonObject()));

    [Fact]
    public void Confirming_deletes_is_off_unless_configured()
    {
        Assert.False(new WriteGateOptions().ConfirmDeletes);
        Assert.False(AuditConfig.Parse(null).ConfirmDeletes);
        Assert.False(AuditConfig.Parse("""{"deleteSideEffects":"report"}""").ConfirmDeletes);
        Assert.True(AuditConfig.Parse("""{"deleteSideEffects":"confirm"}""").ConfirmDeletes);
        var bad = AuditConfig.Parse("""{"deleteSideEffects":true}""");
        Assert.False(bad.ConfirmDeletes);
        Assert.Single(bad.Errors);
    }

    // ── movement ──

    [Fact]
    public void Compare_point_based_elements()
    {
        Assert.Null(SideEffects.Compare(Point(0), Point(0.0005)));
        Assert.Equal(SideEffect.Moved, SideEffects.Compare(Point(0), Point(2)));
        Assert.Equal(SideEffect.Moved, SideEffects.Compare(Point(0), Point(0, rotation: 1)));
        Assert.Null(SideEffects.Compare(Point(0), Point(0, rotation: 2 * System.Math.PI)));
        Assert.Equal(SideEffect.Reshaped, SideEffects.Compare(Point(0), Point(0, width: 3)));
    }

    [Fact]
    public void Compare_a_room_by_its_perimeter()
    {
        var room = Point(0) with { Length = 40 };
        Assert.Null(SideEffects.Compare(room, room with { }));
        Assert.Equal(SideEffect.Reshaped, SideEffects.Compare(room, room with { Length = 42 }));
    }

    [Fact]
    public void Compare_curve_based_elements()
    {
        Assert.Null(SideEffects.Compare(Curve(0, 10), Curve(0, 10)));
        Assert.Equal(SideEffect.Moved, SideEffects.Compare(Curve(0, 10), Curve(0, 10, y: 2)));
        Assert.Equal(SideEffect.Reshaped, SideEffects.Compare(Curve(0, 10), Curve(0, 12)));
    }

    [Fact]
    public void Compare_elements_known_only_by_their_box()
    {
        Placement Box(double x, double w) => new(null, null, 0, new[] { x, 0, 0, x + w, 1, 1 });
        Assert.Null(SideEffects.Compare(Box(0, 1), Box(0, 1)));
        Assert.Equal(SideEffect.Moved, SideEffects.Compare(Box(0, 1), Box(5, 1)));
        Assert.Equal(SideEffect.Reshaped, SideEffects.Compare(Box(0, 1), Box(0, 2)));
        Assert.Equal(SideEffect.Reshaped, SideEffects.Compare(Box(0, 1), new Placement(null, null, 0, null)));
    }

    // ── scan budget ──

    [Fact]
    public void Budget_counts_both_scans_and_stays_spent_after_a_refusal()
    {
        var b = new ScanBudget(100);
        Assert.True(b.TryTake(30));
        Assert.False(b.TryTake(30));
        Assert.True(b.Exhausted);
        Assert.False(b.TryTake(1));
    }

    [Fact]
    public void TryLong_reads_ids_and_swallows_bad_ones()
    {
        Assert.Equal(5, P.TryLong(JsonValue.Create(5)));
        Assert.Null(P.TryLong(null));
        Assert.Null(P.TryLong(JsonValue.Create("abc")));
    }
}
