using Hst.Commander.Tui;

namespace Hst.Commander.Core.Tests;

public class GivenEditorTextView
{
    [Theory]
    [InlineData("ab\ncd", 4, 4)]
    [InlineData("ab\r\ncd", 5, 4)]
    [InlineData("ab\r\ncd", 4, 3)]
    [InlineData("a\r\nb\r\nc", 6, 4)]
    [InlineData("a\rb", 2, 2)]
    [InlineData("ab", 9, 2)]
    public void When_DocumentOffsetIsMapped_Then_EachCrLfIsOneCharacter(string text, int offset, int expected) =>
        Assert.Equal(expected, EditorTextView.ToTextIndex(text, offset));

    [Theory]
    [InlineData("ab\ncd", 4, 4)]
    [InlineData("ab\r\ncd", 4, 5)]
    [InlineData("ab\r\ncd", 3, 4)]
    [InlineData("a\r\nb\r\nc", 4, 6)]
    [InlineData("a\rb", 2, 2)]
    [InlineData("ab", 9, 2)]
    public void When_TextIndexIsMapped_Then_EachCrLfIsTwoCharacters(string text, int index, int expected) =>
        Assert.Equal(expected, EditorTextView.ToDocumentOffset(text, index));

    [Fact]
    public void When_TextIsLoaded_Then_ItIsUnmodifiedAndCantBeUndone()
    {
        // arrange
        var view = new EditorTextView();

        // act
        view.Load("line 1\nline 2");

        // assert
        Assert.Equal("line 1\nline 2", view.EditedText);
        Assert.False(view.Document!.UndoStack.CanUndo);
        Assert.Equal((1, 1), view.CursorPosition);
    }

    [Fact]
    public void When_TextWithCrLfIsSelected_Then_SelectionIsOfTheTextWithLf()
    {
        // arrange
        var view = new EditorTextView();
        view.Load("one\r\ntwo\r\nthree");

        // act
        view.Select(4, 3);

        // assert
        Assert.Equal("one\ntwo\nthree", view.EditedText);
        Assert.Equal((4, 3), view.TextSelection);
        Assert.Equal("two", view.SelectedText);
        Assert.Equal((2, 4), view.CursorPosition);
    }

    [Fact]
    public void When_SelectionIsReplaced_Then_ItCanBeUndone()
    {
        // arrange
        var view = new EditorTextView();
        view.Load("hello world");
        view.Select(6, 5);

        // act
        view.ReplaceSelectedText("there");

        // assert
        Assert.Equal("hello there", view.EditedText);
        view.Document!.UndoStack.Undo();
        Assert.Equal("hello world", view.EditedText);
    }

    [Fact]
    public void When_NothingIsSelected_Then_ReplacingInsertsAtCursor()
    {
        // arrange
        var view = new EditorTextView();
        view.Load("ac");
        view.Select(1, 0);

        // act
        view.ReplaceSelectedText("b");

        // assert
        Assert.Equal("abc", view.EditedText);
    }

    [Fact]
    public void When_AllTextIsReplaced_Then_ItIsOneUndoStepAndCursorStaysNear()
    {
        // arrange
        var view = new EditorTextView();
        view.Load("a a a");
        view.Select(4, 0);

        // act
        view.ReplaceAllText("bb bb bb");

        // assert
        Assert.Equal("bb bb bb", view.EditedText);
        Assert.Equal((4, 0), view.TextSelection);
        view.Document!.UndoStack.Undo();
        Assert.Equal("a a a", view.EditedText);
    }
}
