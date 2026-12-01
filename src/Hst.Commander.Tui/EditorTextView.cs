using System.Text;
using Hst.Commander.Core;
using Terminal.Gui.Editor.Document;
using TuiEditor = Terminal.Gui.Editor.Editor;

namespace Hst.Commander.Tui;

/// <summary>
///     The text view of the built-in editor: tui-cs/Editor's <see cref="TuiEditor" />, with the cursor and selection as
///     indexes in its text with LF line breaks, the positions <see cref="EditorSearch" /> and <see cref="EditorSession" />
///     use. The editor's document keeps the line breaks inserted (Enter inserts the document's, a paste those of the
///     clipboard), so its offsets are mapped to and from the text with LF line breaks.
/// </summary>
public sealed class EditorTextView : TuiEditor
{
    public EditorTextView() => TextEditors.RemoveTerminalConflicts(this);

    /// <summary>The document, which the editor always has (an empty one when created).</summary>
    private TextDocument CurrentDocument =>
        Document ?? throw new InvalidOperationException("The editor has no document");

    /// <summary>The text with LF line breaks; <see cref="TuiEditor.Text" /> has the line breaks inserted.</summary>
    public string EditedText => EditorDocument.NormalizeLineBreaks(CurrentDocument.Text);

    /// <summary>One-based line and column of the cursor, where columns count runes like the cells of a line.</summary>
    public (int Line, int Column) CursorPosition
    {
        get
        {
            var line = CurrentDocument.GetLineByOffset(CaretOffset);
            var text = CurrentDocument.GetText(line.Offset, CaretOffset - line.Offset);
            var column = 1;
            for (var index = 0; index < text.Length; column++)
            {
                index += Rune.TryGetRuneAt(text, index, out var rune) ? rune.Utf16SequenceLength : 1;
            }

            return (line.LineNumber, column);
        }
    }

    /// <summary>Index and length of the selected text in <see cref="EditedText" />, the cursor when nothing is selected.</summary>
    public (int Index, int Length) TextSelection
    {
        get
        {
            var text = CurrentDocument.Text;
            if (!HasSelection)
            {
                return (ToTextIndex(text, CaretOffset), 0);
            }

            var start = ToTextIndex(text, SelectionStart);
            return (start, ToTextIndex(text, SelectionEnd) - start);
        }
    }

    /// <summary>Replaces the text, which can't be undone and is unmodified, moving the cursor to the start.</summary>
    public void Load(string text) => Document = new TextDocument(text);

    /// <summary>Selects text (moving the cursor to its end) and scrolls it into view; a zero length moves the cursor.</summary>
    public void Select(int index, int length)
    {
        var text = CurrentDocument.Text;
        var start = ToDocumentOffset(text, index);
        if (length <= 0)
        {
            ClearSelection();
            CaretOffset = start;
        }
        else
        {
            // the start and length of the selection in the document
            SelectRange(start, ToDocumentOffset(text, index + length) - start);
        }

        SetNeedsDraw();
    }

    /// <summary>Replaces the selected text (or inserts at the cursor), so it can be undone.</summary>
    public void ReplaceSelectedText(string replacement)
    {
        if (HasSelection)
        {
            ReplaceSelection(replacement);
        }
        else
        {
            CurrentDocument.Insert(CaretOffset, replacement);
        }
    }

    /// <summary>Replaces all text in one step that can be undone, keeping the cursor near where it was.</summary>
    public void ReplaceAllText(string text)
    {
        var (cursor, _) = TextSelection;
        ClearSelection();
        CurrentDocument.Replace(0, CurrentDocument.TextLength, text);
        Select(Math.Min(cursor, text.Length), 0);
    }

    /// <summary>
    ///     Index in the text with LF line breaks of an offset in the document's text, where each CR LF is one character
    ///     (a lone CR stays one character).
    /// </summary>
    public static int ToTextIndex(string documentText, int offset)
    {
        offset = Math.Clamp(offset, 0, documentText.Length);
        var index = offset;
        for (var i = 0; i + 1 < offset; i++)
        {
            if (documentText[i] == '\r' && documentText[i + 1] == '\n')
            {
                index--;
                i++;
            }
        }

        return index;
    }

    /// <summary>Offset in the document's text of an index in the text with LF line breaks, see <see cref="ToTextIndex" />.</summary>
    public static int ToDocumentOffset(string documentText, int index)
    {
        var offset = 0;
        for (var position = 0; position < index && offset < documentText.Length; position++)
        {
            offset += documentText[offset] == '\r' && offset + 1 < documentText.Length && documentText[offset + 1] == '\n'
                ? 2
                : 1;
        }

        return offset;
    }
}
