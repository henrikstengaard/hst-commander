using TuiEditor = Terminal.Gui.Editor.Editor;

namespace Hst.Commander.Tui;

/// <summary>
///     Multi-line text views: tui-cs/Editor's <see cref="TuiEditor" />, which replaces Terminal.Gui's obsolete
///     <see cref="TextView" />, with key bindings fitting a terminal and Hst Commander.
/// </summary>
public static class TextEditors
{
    /// <summary>A read-only text view of a text (e.g. a license or an error report), which Tab leaves.</summary>
    public static TuiEditor CreateReadOnly(string text)
    {
        var editor = new TuiEditor { ReadOnly = true, Text = text };
        RemoveTerminalConflicts(editor);
        UseTabForFocus(editor);
        return editor;
    }

    /// <summary>
    ///     Changes the key bindings a terminal can't tell from other keys: Ctrl+H (replace) is Backspace in many terminals,
    ///     so it deletes left, and Ctrl+M (fold) is Enter. F3 and Shift+F3 (next and previous match of the editor's own
    ///     search) are left to the views, as the editor searches with <c>EditorSearch</c>.
    /// </summary>
    public static void RemoveTerminalConflicts(TuiEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);

        editor.KeyBindings.Remove(Key.H.WithCtrl);
        editor.KeyBindings.Add(Key.H.WithCtrl, Command.DeleteCharLeft);
        editor.KeyBindings.Remove(Key.M.WithCtrl);
        editor.KeyBindings.Remove(Key.F3);
        editor.KeyBindings.Remove(Key.F3.WithShift);
    }

    /// <summary>Tab and Shift+Tab move the focus to the next and previous view instead of indenting.</summary>
    public static void UseTabForFocus(TuiEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);

        editor.KeyBindings.Remove(Key.Tab);
        editor.KeyBindings.Remove(Key.Tab.WithShift);
    }
}
