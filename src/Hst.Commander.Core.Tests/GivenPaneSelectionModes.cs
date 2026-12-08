namespace Hst.Commander.Core.Tests;

public class GivenPaneSelectionModes
{
    [Fact]
    public void When_BuiltInPluginsAreListed_Then_StandardIsFirstAndDirectoryOpus4ClickMarks()
    {
        // act
        var modes = PaneSelectionModes.All;

        // assert
        Assert.Same(PaneSelectionModes.Standard, modes[0]);
        Assert.False(modes[0].ClickMarks);
        var directoryOpus4 = Assert.Single(modes, mode => mode.Id == "DirectoryOpus4");
        Assert.True(directoryOpus4.ClickMarks);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NotLoaded")]
    public void When_FindingUnknownId_Then_StandardIsReturned(string? id) =>
        Assert.Same(PaneSelectionModes.Standard, PaneSelectionModes.Find(id));

    [Fact]
    public void When_FindingDirectoryOpus4_Then_ItIsReturned() =>
        Assert.Equal("Directory Opus 4", PaneSelectionModes.Find("DirectoryOpus4").Name);
}
