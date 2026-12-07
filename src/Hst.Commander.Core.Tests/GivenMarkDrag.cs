using Hst.Commander.Abstractions;

namespace Hst.Commander.Core.Tests;

public class GivenMarkDrag
{
    private readonly TestVolumeProvider volumeProvider = new(volume =>
    {
        volume.AddEntry([], new TestEntry("a.txt", EntryType.Item, 1));
        volume.AddEntry([], new TestEntry("b.txt", EntryType.Item, 2));
        volume.AddEntry([], new TestEntry("c.txt", EntryType.Item, 4));
        volume.AddEntry([], new TestEntry("d.txt", EntryType.Item, 8));
        volume.AddEntry([], new TestEntry("e.txt", EntryType.Item, 16));
    });

    private async Task<(NavigationContext NavigationContext, IReadOnlyList<IEntry> Entries)> CreateAsync()
    {
        var navigationContext = new NavigationContext(string.Empty);
        await navigationContext.ChangeVolumeProviderAsync(volumeProvider);
        var entries = (await navigationContext.ListEntriesAsync())
            .Where(entry => entry.Name != Paths.Parent)
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .ToList();
        return (navigationContext, entries);
    }

    private static string[] MarkedNames(NavigationContext navigationContext) =>
        navigationContext.MarkedEntries.Select(entry => entry.Name).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task When_StartingOnUnmarkedEntry_Then_EntryIsMarkedAndDragMarks()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;

        // act
        var markDrag = MarkDrag.Start(navigationContext, entries, 1);

        // assert
        Assert.True(markDrag.Marked);
        Assert.Equal(["b.txt"], MarkedNames(navigationContext));
    }

    [Fact]
    public async Task When_DraggingDownPastEntries_Then_SkippedEntriesAreMarkedToo()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;
        var markDrag = MarkDrag.Start(navigationContext, entries, 0);

        // act
        var changed = markDrag.MoveTo(3);

        // assert
        Assert.Equal(["b.txt", "c.txt", "d.txt"], changed.Select(entry => entry.Name));
        Assert.Equal(["a.txt", "b.txt", "c.txt", "d.txt"], MarkedNames(navigationContext));
        Assert.Equal("15B in 4 selected", navigationContext.MarkedSummary);
    }

    [Fact]
    public async Task When_DraggingUp_Then_EntriesAboveAreMarked()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;
        var markDrag = MarkDrag.Start(navigationContext, entries, 4);

        // act
        markDrag.MoveTo(2);

        // assert
        Assert.Equal(["c.txt", "d.txt", "e.txt"], MarkedNames(navigationContext));
    }

    [Fact]
    public async Task When_StartingOnMarkedEntry_Then_EntriesPassedAreUnmarked()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;
        navigationContext.MarkAll(entries);

        // act
        var markDrag = MarkDrag.Start(navigationContext, entries, 1);
        markDrag.MoveTo(3);

        // assert
        Assert.False(markDrag.Marked);
        Assert.Equal(["a.txt", "e.txt"], MarkedNames(navigationContext));
    }

    [Fact]
    public async Task When_DraggingBackAndBeyondEntries_Then_IndexIsClampedAndOnlyChangesAreReturned()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;
        var markDrag = MarkDrag.Start(navigationContext, entries, 2);
        markDrag.MoveTo(3);

        // act
        var changed = markDrag.MoveTo(10);

        // assert
        Assert.Equal(["e.txt"], changed.Select(entry => entry.Name));
        Assert.Equal(["c.txt", "d.txt", "e.txt"], MarkedNames(navigationContext));
    }

    [Fact]
    public async Task When_DraggingOverParent_Then_ParentIsNotMarked()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;
        IReadOnlyList<IEntry> withParent = [new TestEntry(Paths.Parent, EntryType.Container), ..entries];

        // act
        var markDrag = MarkDrag.Start(navigationContext, withParent, 0);
        markDrag.MoveTo(2);

        // assert
        Assert.True(markDrag.Marked);
        Assert.Equal(["a.txt", "b.txt"], MarkedNames(navigationContext));
    }

    [Fact]
    public async Task When_SettingMarkToCurrentState_Then_NothingChanges()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;
        navigationContext.ToggleMark(entries[0]);

        // act and assert
        Assert.False(navigationContext.SetMark(entries[0], true));
        Assert.False(navigationContext.SetMark(entries[1], false));
        Assert.True(navigationContext.SetMark(entries[0], false));
        Assert.False(navigationContext.SetMark(new TestEntry(Paths.Parent, EntryType.Container), true));
        Assert.Empty(navigationContext.MarkedEntries);
    }

    [Fact]
    public async Task When_MarkingRangeUpwards_Then_EntriesBetweenAreMarkedAndMarkedOnesStay()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;
        navigationContext.ToggleMark(entries[2]);

        // act
        var changed = navigationContext.MarkRange(entries, 3, 1);

        // assert
        Assert.Equal(["b.txt", "d.txt"], changed.Select(entry => entry.Name));
        Assert.Equal(["b.txt", "c.txt", "d.txt"], MarkedNames(navigationContext));
    }

    [Fact]
    public async Task When_MarkingRangeOverParentAndBeyondEntries_Then_ParentIsNotMarkedAndIndexesAreClamped()
    {
        // arrange
        var (navigationContext, entries) = await CreateAsync();
        using var _ = navigationContext;
        IReadOnlyList<IEntry> withParent = [new TestEntry(Paths.Parent, EntryType.Container), ..entries];

        // act
        navigationContext.MarkRange(withParent, -1, 2);

        // assert
        Assert.Equal(["a.txt", "b.txt"], MarkedNames(navigationContext));
        Assert.Empty(navigationContext.MarkRange([], 0, 3));
    }
}
