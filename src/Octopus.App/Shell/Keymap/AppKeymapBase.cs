using Avalonia.Input;
using Octopus.Storage;

namespace Octopus.App.Shell.Keymap;

/// <summary>A keymap is a table of gestures; the two platforms only differ in the defaults and in how they print them.</summary>
public abstract class AppKeymapBase : IAppKeymap, IDisposable
{
    private sealed class KeymapSnapshot(
        IReadOnlyList<(KeyGesture Gesture, AppCommand Command)> activeEntries,
        IReadOnlyList<(KeyGesture Gesture, AppCommand Command)> activeHints,
        IReadOnlyDictionary<AppCommand, IReadOnlyList<KeyGesture>> gesturesByCommand,
        IReadOnlySet<AppCommand> overriddenCommands,
        IReadOnlySet<AppCommand> hintOnlyCommands)
    {
        public IReadOnlyList<(KeyGesture Gesture, AppCommand Command)> ActiveEntries { get; } = activeEntries;
        public IReadOnlyList<(KeyGesture Gesture, AppCommand Command)> ActiveHints { get; } = activeHints;
        public IReadOnlyDictionary<AppCommand, IReadOnlyList<KeyGesture>> GesturesByCommand { get; } = gesturesByCommand;
        public IReadOnlySet<AppCommand> OverriddenCommands { get; } = overriddenCommands;
        public IReadOnlySet<AppCommand> HintOnlyCommands { get; } = hintOnlyCommands;
    }

    private readonly ISettingsStore? _settings;
    private readonly Lock _gate = new();
    private readonly List<(KeyGesture Gesture, AppCommand Command)> _defaultEntries = [];
    private readonly List<(KeyGesture Gesture, AppCommand Command)> _defaultHints = [];
    private KeymapSnapshot? _snapshot;
    private bool _dirty = true;
    private bool _disposed;

    protected AppKeymapBase(ISettingsStore? settings = null)
    {
        _settings = settings;
        _settings?.Changed += OnSettingsChanged;
    }

    public event EventHandler? Changed;

    public bool IsCaptureSuspended { get; set; }

    /// <summary>
    /// A shortcut that something other than the window handles (the terminal's own Find): shown by <see cref="Hint"/>
    /// and <see cref="Combos"/>, never matched, so the window does not swallow the key before the terminal sees it.
    /// </summary>
    protected void AddHint(AppCommand command, Key key, KeyModifiers modifiers)
    {
        _defaultHints.Add((new KeyGesture(key, modifiers), command));
        _dirty = true;
    }

    protected void Add(AppCommand command, Key key, KeyModifiers modifiers)
    {
        _defaultEntries.Add((new KeyGesture(key, modifiers), command));
        _dirty = true;
    }

    public AppCommand? Match(KeyEventArgs e)
    {
        var snapshot = GetSnapshot();
        foreach (var (gesture, command) in snapshot.ActiveEntries)
        {
            if (gesture.Matches(e))
            {
                return command;
            }
        }
        return null;
    }

    public string Hint(AppCommand command)
    {
        var gestures = GetGestures(command);
        return gestures.Count > 0 ? Format(gestures[0]) : "";
    }

    public IReadOnlyList<IReadOnlyList<string>> Combos(AppCommand command)
    {
        var gestures = GetGestures(command);
        var combos = new List<IReadOnlyList<string>>(gestures.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gesture in gestures)
        {
            var parts = Parts(gesture);
            if (seen.Add(string.Join('\0', parts)))
            {
                combos.Add(parts);
            }
        }
        return combos;
    }

    public IReadOnlyList<KeyGesture> GetGestures(AppCommand command)
    {
        var snapshot = GetSnapshot();
        return snapshot.GesturesByCommand.TryGetValue(command, out var gestures) ? gestures : [];
    }

    public IReadOnlyList<KeyGesture> GetDefaultGestures(AppCommand command)
    {
        var list = new List<KeyGesture>();
        foreach (var (gesture, entry) in _defaultEntries.Concat(_defaultHints))
        {
            if (entry == command)
            {
                list.Add(gesture);
            }
        }
        return list;
    }

    public bool IsOverridden(AppCommand command) => GetSnapshot().OverriddenCommands.Contains(command);

    public bool IsHintOnly(AppCommand command) => GetSnapshot().HintOnlyCommands.Contains(command);

    public IReadOnlyList<AppCommand> FindConflicts(KeyGesture gesture, AppCommand? excluding = null)
    {
        var snapshot = GetSnapshot();
        var conflicts = new List<AppCommand>();
        var seen = new HashSet<AppCommand>();

        foreach (var (active, command) in snapshot.ActiveEntries.Concat(snapshot.ActiveHints))
        {
            if (excluding is { } ex && command == ex)
            {
                continue;
            }
            if (ShortcutGesture.Equals(active, gesture) && seen.Add(command))
            {
                conflicts.Add(command);
            }
        }
        return conflicts;
    }

    public IReadOnlyList<string> FormatParts(KeyGesture gesture) => Parts(gesture);

    public string FormatHint(KeyGesture gesture) => Format(gesture);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _settings?.Changed -= OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            _dirty = true;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private KeymapSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            if (!_dirty && _snapshot is not null)
            {
                return _snapshot;
            }

            var matchableSet = new HashSet<AppCommand>(_defaultEntries.Select(e => e.Command));
            var hintOnlySet = new HashSet<AppCommand>(_defaultHints.Select(h => h.Command));
            hintOnlySet.ExceptWith(matchableSet);

            var overrides = ResolveOverrides(_settings?.Current.ShortcutOverrides);
            var activeEntries = new List<(KeyGesture, AppCommand)>();
            var activeHints = new List<(KeyGesture, AppCommand)>();
            var gesturesByCommand = new Dictionary<AppCommand, IReadOnlyList<KeyGesture>>();
            var overridden = new HashSet<AppCommand>();

            foreach (var command in Enum.GetValues<AppCommand>())
            {
                var isHintOnly = hintOnlySet.Contains(command);
                var defaults = GetDefaultGestures(command);

                if (overrides.TryGetValue(command, out var overrideText))
                {
                    if (string.IsNullOrWhiteSpace(overrideText))
                    {
                        overridden.Add(command);
                        gesturesByCommand[command] = [];
                        continue;
                    }
                    if (ShortcutGesture.TryParseList(overrideText, out var customGestures))
                    {
                        overridden.Add(command);
                        gesturesByCommand[command] = customGestures;
                        var target = isHintOnly ? activeHints : activeEntries;
                        foreach (var g in customGestures)
                        {
                            target.Add((g, command));
                        }
                        continue;
                    }
                }

                gesturesByCommand[command] = defaults;
                foreach (var (g, c) in _defaultEntries)
                {
                    if (c == command) activeEntries.Add((g, c));
                }
                foreach (var (g, c) in _defaultHints)
                {
                    if (c == command) activeHints.Add((g, c));
                }
            }

            _snapshot = new KeymapSnapshot(activeEntries, activeHints, gesturesByCommand, overridden, hintOnlySet);
            _dirty = false;
            return _snapshot;
        }
    }

    private static Dictionary<AppCommand, string> ResolveOverrides(Dictionary<string, string>? raw)
    {
        var result = new Dictionary<AppCommand, string>();
        if (raw is null || raw.Count == 0)
        {
            return result;
        }
        foreach (var (key, value) in raw)
        {
            if (Enum.TryParse<AppCommand>(key, ignoreCase: true, out var command) && Enum.IsDefined(command))
            {
                result[command] = value ?? "";
            }
        }
        return result;
    }

    protected abstract string Format(KeyGesture gesture);

    /// <summary>The gesture as separate key names, in the order the shortcuts list shows them.</summary>
    protected abstract IReadOnlyList<string> Parts(KeyGesture gesture);

    protected static string KeyName(Key key) => key switch
    {
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemQuestion => "/",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemTilde => "`",
        Key.OemBackslash or Key.OemPipe => "\\",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + ((int)key - (int)Key.NumPad0),
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Return => "Enter",
        Key.Back => "Backspace",
        _ => key.ToString(),
    };
}
