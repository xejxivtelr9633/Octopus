using Avalonia.Input;

namespace Octopus.App.Shell.Keymap;

/// <summary>The application shortcuts of this platform (design 03 section 5).</summary>
public interface IAppKeymap
{
    /// <summary>Raised when custom shortcut overrides change.</summary>
    event EventHandler? Changed;

    /// <summary>True while the Shortcuts settings page is capturing a key press so global shortcuts do not fire.</summary>
    bool IsCaptureSuspended { get; set; }

    /// <summary>The command a key press stands for, or null when it is not an application shortcut.</summary>
    AppCommand? Match(KeyEventArgs e);

    /// <summary>The shortcut as text for a menu or a tooltip, such as "⌘T" or "Ctrl+Shift+T".</summary>
    string Hint(AppCommand command);

    /// <summary>The key combinations of a command as lists of key names, one list per distinct alternative, for a shortcuts list.</summary>
    IReadOnlyList<IReadOnlyList<string>> Combos(AppCommand command);

    /// <summary>Active gestures currently bound to <paramref name="command"/> (empty when cleared).</summary>
    IReadOnlyList<KeyGesture> GetGestures(AppCommand command);

    /// <summary>Default gestures for <paramref name="command"/> before any user override.</summary>
    IReadOnlyList<KeyGesture> GetDefaultGestures(AppCommand command);

    /// <summary>True when <paramref name="command"/> has a user override (customized or cleared) in settings.</summary>
    bool IsOverridden(AppCommand command);

    /// <summary>True when <paramref name="command"/> is handled by a child control (terminal/editor) rather than the window.</summary>
    bool IsHintOnly(AppCommand command);

    /// <summary>Returns commands other than <paramref name="excluding"/> whose active gestures match <paramref name="gesture"/>.</summary>
    IReadOnlyList<AppCommand> FindConflicts(KeyGesture gesture, AppCommand? excluding = null);

    /// <summary>Formats a gesture as key part tokens for display in the shortcuts UI.</summary>
    IReadOnlyList<string> FormatParts(KeyGesture gesture);

    /// <summary>Formats a gesture as a compact hint string (e.g. "⌘P" or "Ctrl+P").</summary>
    string FormatHint(KeyGesture gesture);
}
