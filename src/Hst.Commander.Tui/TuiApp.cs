namespace Hst.Commander.Tui;

/// <summary>
///     The Terminal.Gui application the TUI runs in. Terminal.Gui's legacy static <c>Application</c> is obsolete, so
///     the TUI uses an instance created with <see cref="Application.Create" />. A new one is started each time the
///     TUI starts again, after a program has run in the terminal or the output screen was shown (Ctrl+O).
/// </summary>
public static class TuiApp
{
    // read from other threads, e.g. by UiThread.PostIfRunning from a timer
    private static volatile IApplication? _current;

    /// <summary>The running application, or null while the TUI is shut down.</summary>
    public static IApplication? Current => _current;

    /// <summary>The running application.</summary>
    /// <exception cref="InvalidOperationException">The TUI isn't running.</exception>
    public static IApplication App => _current ?? throw new InvalidOperationException("The TUI isn't running");

    /// <summary>Whether the TUI is running, i.e. started and not shut down.</summary>
    public static bool IsRunning => _current?.Initialized == true;

    /// <summary>Creates and initializes a new application.</summary>
    public static IApplication Start()
    {
        if (_current != null)
        {
            throw new InvalidOperationException("The TUI is already running");
        }

        var application = Application.Create().Init();
        _current = application;
        return application;
    }

    /// <summary>Shuts the application down and restores the terminal; does nothing when it isn't running.</summary>
    public static void Stop()
    {
        var application = _current;
        if (application == null)
        {
            return;
        }

        _current = null;
        application.Dispose();
    }
}
