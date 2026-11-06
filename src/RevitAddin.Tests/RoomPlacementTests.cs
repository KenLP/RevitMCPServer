using RevitMCPAddin.Commands;
using Xunit;

namespace RevitMCPAddin.Tests;

public class RoomPlacementTests
{
    private static readonly string[] Phases = { "Existing", "New Construction", "ANNOTATION" };

    [Theory]
    [InlineData("New Construction", "New Construction")]
    [InlineData("new construction", "New Construction")]
    [InlineData("  ANNOTATION ", "ANNOTATION")]
    public void Pick_finds_the_phase_ignoring_case_and_padding(string want, string expected) =>
        Assert.Equal(expected, RoomPlacement.Pick(Phases, want));

    [Theory]
    [InlineData("Demolition")]
    [InlineData("New")]
    public void Pick_returns_null_for_a_phase_that_does_not_exist(string want) =>
        Assert.Null(RoomPlacement.Pick(Phases, want));
}
