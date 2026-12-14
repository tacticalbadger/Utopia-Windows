namespace Utopia;

/// <summary>A key with modifiers, such as Ctrl+Shift+P. Written in settings as "ctrl+shift+p".</summary>
internal readonly record struct Shortcut
{
    /// <summary>
    /// The unshifted key: a letter, digit or punctuation mark, or a name
    /// such as "escape", "left" or "f12".
    /// </summary>
    public string Key { get; }
    public ModifierKeys Modifiers { get; }

    private const ModifierKeys Relevant = ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt | ModifierKeys.Windows;

    /// <summary>Named keys and how each is shown in a menu.</summary>
    private static readonly (string Name, string Shown)[] Named =
    [
        ("return", "Enter"), ("tab", "Tab"), ("space", "Space"), ("escape", "Esc"),
        ("delete", "Backspace"), ("forwarddelete", "Del"), ("insert", "Ins"),
        ("up", "Up"), ("down", "Down"), ("left", "Left"), ("right", "Right"),
        ("home", "Home"), ("end", "End"), ("pageup", "PgUp"), ("pagedown", "PgDn"),
        ("f1", "F1"), ("f2", "F2"), ("f3", "F3"), ("f4", "F4"), ("f5", "F5"), ("f6", "F6"),
        ("f7", "F7"), ("f8", "F8"), ("f9", "F9"), ("f10", "F10"), ("f11", "F11"), ("f12", "F12"),
    ];

    private static readonly Dictionary<Key, string> KeyNames = new()
    {
        [System.Windows.Input.Key.Enter] = "return", [System.Windows.Input.Key.Tab] = "tab", [System.Windows.Input.Key.Space] = "space",
        [System.Windows.Input.Key.Escape] = "escape", [System.Windows.Input.Key.Back] = "delete", [System.Windows.Input.Key.Delete] = "forwarddelete",
        [System.Windows.Input.Key.Insert] = "insert",
        [System.Windows.Input.Key.Up] = "up", [System.Windows.Input.Key.Down] = "down", [System.Windows.Input.Key.Left] = "left", [System.Windows.Input.Key.Right] = "right",
        [System.Windows.Input.Key.Home] = "home", [System.Windows.Input.Key.End] = "end", [System.Windows.Input.Key.PageUp] = "pageup", [System.Windows.Input.Key.PageDown] = "pagedown",
        [System.Windows.Input.Key.OemTilde] = "`", [System.Windows.Input.Key.OemMinus] = "-", [System.Windows.Input.Key.OemPlus] = "=",
        [System.Windows.Input.Key.OemOpenBrackets] = "[", [System.Windows.Input.Key.OemCloseBrackets] = "]", [System.Windows.Input.Key.OemPipe] = "\\",
        [System.Windows.Input.Key.OemSemicolon] = ";", [System.Windows.Input.Key.OemQuotes] = "'", [System.Windows.Input.Key.OemComma] = ",",
        [System.Windows.Input.Key.OemPeriod] = ".", [System.Windows.Input.Key.OemQuestion] = "/", [System.Windows.Input.Key.OemBackslash] = "\\",
        [System.Windows.Input.Key.Add] = "=", [System.Windows.Input.Key.Subtract] = "-", [System.Windows.Input.Key.Divide] = "/",
    };

    public Shortcut(string key, ModifierKeys modifiers)
    {
        Key = key;
        Modifiers = modifiers & Relevant;
    }

    /// <summary>Reads "ctrl+shift+p". Returns null for an empty or unreadable string.</summary>
    public static Shortcut? Parse(string? text)
    {
        var flags = ModifierKeys.None;
        var rest = (text ?? "").Trim().ToLowerInvariant();
        // "+" itself can be the key ("ctrl++"), so take the modifiers off the front.
        while (rest.IndexOf('+') is var plus and > 0)
        {
            ModifierKeys? flag = rest[..plus] switch
            {
                "ctrl" or "control" => ModifierKeys.Control,
                "shift" => ModifierKeys.Shift,
                "alt" or "opt" or "option" => ModifierKeys.Alt,
                "win" or "windows" or "meta" => ModifierKeys.Windows,
                _ => null,
            };
            if (flag is null) break;
            flags |= flag.Value;
            rest = rest[(plus + 1)..];
        }
        return rest.Length == 0 ? null : new Shortcut(rest, flags);
    }

    /// <summary>The name of the key an event is about, or null for one that is no key of its own (Shift, Ctrl).</summary>
    public static string? NameOf(KeyEventArgs e)
    {
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey
            : e.Key == System.Windows.Input.Key.ImeProcessed ? e.ImeProcessedKey
            : e.Key;
        if (KeyNames.TryGetValue(key, out var name)) return name;
        if (key is >= System.Windows.Input.Key.A and <= System.Windows.Input.Key.Z) return ((char)('a' + (key - System.Windows.Input.Key.A))).ToString();
        if (key is >= System.Windows.Input.Key.D0 and <= System.Windows.Input.Key.D9) return ((char)('0' + (key - System.Windows.Input.Key.D0))).ToString();
        if (key is >= System.Windows.Input.Key.NumPad0 and <= System.Windows.Input.Key.NumPad9) return ((char)('0' + (key - System.Windows.Input.Key.NumPad0))).ToString();
        if (key is >= System.Windows.Input.Key.F1 and <= System.Windows.Input.Key.F12) return "f" + (1 + (key - System.Windows.Input.Key.F1));
        return null;
    }

    /// <summary>
    /// Reads a key press. Plain typing (no Ctrl or Alt, and not a function
    /// key) is not a shortcut.
    /// </summary>
    public static Shortcut? From(KeyEventArgs e)
    {
        if (NameOf(e) is not { } key) return null;
        var flags = Keyboard.Modifiers & Relevant;
        var isFunctionKey = key.Length > 1 && key[0] == 'f' && int.TryParse(key[1..], out _);
        if ((flags & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0 && !isFunctionKey) return null;
        return new Shortcut(key, flags);
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("win");
        parts.Add(Key);
        return string.Join('+', parts);
    }

    /// <summary>As it is shown in menus: Ctrl+Alt+Shift then the key.</summary>
    public string Display
    {
        get
        {
            var parts = new List<string>();
            if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
            var key = Key;
            parts.Add(Named.FirstOrDefault(named => named.Name == key).Shown ?? key.ToUpperInvariant());
            return string.Join('+', parts);
        }
    }

    /// <summary>
    /// Whether a terminal that has the keyboard keeps this key for the
    /// program running in it. A shell and Claude Code use Ctrl with a letter
    /// for their own things (Ctrl+C, Ctrl+R, Ctrl+P and the rest), so those
    /// are never the app's while a terminal is being typed in. Ctrl with a
    /// digit, a comma or a backquote means nothing to a terminal and stays
    /// the app's, as does anything with Shift or Alt, and every function key.
    /// </summary>
    public bool IsTerminals
    {
        get
        {
            if (Modifiers != ModifierKeys.Control || Key.Length != 1) return false;
            var c = Key[0];
            return c is (>= 'a' and <= 'z') or '[' or ']' or '\\' or '/';
        }
    }
}

/// <summary>One command that can have a shortcut: a leaf of the menu bar.</summary>
internal sealed class KeyCommand(string id, string title, string path, Shortcut? defaultShortcut, Action run, MenuItem? item)
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Path { get; } = path;
    public Shortcut? DefaultShortcut { get; } = defaultShortcut;
    public Shortcut? Shortcut { get; internal set; } = defaultShortcut;
    internal MenuItem? Item { get; } = item;

    public bool IsCustom => Shortcut != DefaultShortcut;

    /// <summary>Runs the command as choosing it from the menu would.</summary>
    public void Perform() => run();
}

/// <summary>
/// Every command's shortcut. The menu bar is the list of commands; what the
/// user changes is kept in the settings as command id → "ctrl+shift+p", with
/// an empty string meaning "no shortcut".
/// </summary>
internal sealed class Keymap
{
    public static Keymap Shared { get; } = new();

    public List<KeyCommand> Commands { get; private set; } = [];

    public event Action? Changed;

    public static string Slug(string text)
    {
        var slug = new System.Text.StringBuilder();
        var dash = false;
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (dash && slug.Length > 0) slug.Append('-');
                dash = false;
                slug.Append(ch);
            }
            else
            {
                dash = true;
            }
        }
        return slug.ToString();
    }

    private readonly HashSet<string> seen = [];

    /// <summary>
    /// Adds a command as the menu bar is built: its place in the menus names
    /// it ("view.command-palette"), as on the Mac.
    /// </summary>
    public KeyCommand Register(IReadOnlyList<string> path, string title, string? shortcut, Action run, MenuItem? item)
    {
        var id = string.Join('.', path.Append(title).Select(Slug));
        while (!seen.Add(id)) id += "-2";
        var command = new KeyCommand(id, title, string.Join(" › ", path), Utopia.Shortcut.Parse(shortcut), run, item);
        Commands.Add(command);
        return command;
    }

    public KeyCommand? Command(string id) => Commands.FirstOrDefault(command => command.Id == id);

    /// <summary>The other command already using a shortcut, if any.</summary>
    public KeyCommand? HolderOf(Shortcut shortcut, string exceptId) =>
        Commands.FirstOrDefault(command => command.Id != exceptId && command.Shortcut == shortcut);

    /// <summary>Lays the user's choices over the defaults and updates the menu bar.</summary>
    public void Apply()
    {
        var overrides = AppState.Shared.Settings.Keybindings;
        foreach (var command in Commands)
        {
            if (overrides.TryGetValue(command.Id, out var text))
            {
                command.Shortcut = text.Length == 0 ? null : Utopia.Shortcut.Parse(text) ?? command.DefaultShortcut;
            }
            else
            {
                command.Shortcut = command.DefaultShortcut;
            }
            if (command.Item is not null) command.Item.InputGestureText = command.Shortcut?.Display ?? "";
        }
        Changed?.Invoke();
    }

    /// <summary>Gives a command a shortcut, or none.</summary>
    public void Set(Shortcut? shortcut, string id)
    {
        if (Command(id) is not { } command) return;
        AppState.Shared.Update(settings =>
        {
            if (shortcut == command.DefaultShortcut) settings.Keybindings.Remove(id);
            else settings.Keybindings[id] = shortcut?.ToString() ?? "";
        });
        Apply();
    }

    public void Reset(string id)
    {
        AppState.Shared.Update(settings => settings.Keybindings.Remove(id));
        Apply();
    }

    public void ResetAll()
    {
        AppState.Shared.Update(settings => settings.Keybindings.Clear());
        Apply();
    }

    /// <summary>
    /// While set, key presses go here and to nothing else: the Keyboard
    /// Shortcuts pane is waiting for the keys of a new shortcut.
    /// </summary>
    public Func<KeyEventArgs, bool>? Recorder;

    /// <summary>
    /// A key was pressed in one of the app's windows. Runs the command that
    /// has it, and says whether one did.
    /// </summary>
    public bool Handle(KeyEventArgs e)
    {
        if (Recorder is { } recorder) return recorder(e);
        if (Utopia.Shortcut.From(e) is not { } shortcut) return false;
        if (shortcut.IsTerminals && Keyboard.FocusedElement is DependencyObject focused && Ui.Ancestor<Terminal.TerminalView>(focused) is not null)
        {
            return false;
        }
        var command = Commands.FirstOrDefault(candidate => candidate.Shortcut == shortcut);
        if (command is null) return false;
        if (command.Item is { IsEnabled: false }) return false;
        command.Perform();
        return true;
    }
}

/// <summary>The Keyboard Shortcuts pane: every command, with the shortcut it has now.</summary>
internal sealed class KeysPane : Pane
{
    private readonly Grid container = new();
    private readonly TextBox field = Make.Field("Filter commands or shortcuts");
    private readonly TextBlock hint = Make.Label("", 11.5, color: K.Muted);
    private readonly RowList list = new() { RowHeight = 26, TextSize = 13, TextColor = K.Fg };
    private KeyCommand? recording;

    public KeysPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var top = new DockPanel { Margin = new Thickness(12, 12, 12, 6), LastChildFill = false };
        var reset = Make.Button("Reset All", ResetAll);
        DockPanel.SetDock(reset, Dock.Right);
        field.Width = 360;
        field.TextChanged += (_, _) => Reload();
        top.Children.Add(reset);
        top.Children.Add(field);
        hint.Margin = new Thickness(14, 0, 14, 8);
        Grid.SetRow(top, 0);
        Grid.SetRow(hint, 1);
        Grid.SetRow(list, 2);
        container.Children.Add(top);
        container.Children.Add(hint);
        container.Children.Add(list);
        list.DoubleClicked = row => StartRecording((KeyCommand)row.Tag!);
        list.ReturnPressed = row => StartRecording((KeyCommand)row.Tag!);
        list.MenuProvider = row => row?.Tag is KeyCommand command ? MenuFor(command) : null;
        // The pane can be restored at launch before the menu bar exists.
        Keymap.Shared.Changed += Reload;
        Reload();
    }

    public override FrameworkElement View => container;

    public override void Focus() => field.Focus();

    public override void DidShow() => Reload();

    public override void Dispose()
    {
        StopRecording();
        Keymap.Shared.Changed -= Reload;
    }

    public override void ApplyTheme()
    {
        container.Background = T.B(K.Bg);
        ShowHint();
        Reload();
    }

    private void ShowHint()
    {
        if (recording is not null)
        {
            hint.Foreground = T.B(K.Accent);
            hint.Text = $"Press the new shortcut for “{recording.Title}”.  Esc cancels · Backspace removes the shortcut";
        }
        else
        {
            hint.Foreground = T.B(K.Muted);
            hint.Text = "Double-click a command, or press Enter, to change its shortcut. Right-click for more.";
        }
    }

    private void Reload()
    {
        var query = field.Text.Trim().ToLowerInvariant();
        var theme = T.C;
        var rows = new List<Row>();
        foreach (var command in Keymap.Shared.Commands)
        {
            var matches = query.Length == 0
                || command.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || command.Path.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (command.Shortcut?.Display.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                || (command.Shortcut?.ToString().Contains(query, StringComparison.Ordinal) ?? false);
            if (!matches) continue;
            var row = new Row { Tag = command, Indent = 10 };
            row.Text.Add(new Span(command.Title, theme.B(K.Fg)));
            row.Text.Add(new Span("   " + command.Path, theme.B(K.Muted), Size: 11.5));
            if (ReferenceEquals(recording, command))
            {
                row.Trailing = "press keys…";
                row.TrailingBrush = theme.B(K.Accent);
            }
            else if (command.Shortcut is { } shortcut)
            {
                row.Trailing = shortcut.Display;
                row.TrailingBrush = command.IsCustom ? theme.B(K.Accent) : theme.B(K.Fg);
            }
            else
            {
                row.Trailing = command.IsCustom ? "removed" : "—";
                row.TrailingBrush = theme.B(K.Muted);
            }
            rows.Add(row);
        }
        list.SetRows(rows);
    }

    private ContextMenu MenuFor(KeyCommand command) => Make.Menu(
        Make.Item("Change Shortcut…", () => StartRecording(command)),
        Make.Item("Remove Shortcut", () =>
        {
            Keymap.Shared.Set(null, command.Id);
            Reload();
        }, enabled: command.Shortcut is not null),
        Make.Item("Reset to Default", () =>
        {
            Keymap.Shared.Reset(command.Id);
            Reload();
        }, enabled: command.IsCustom));

    // ----- Recording -----

    public void StartRecording(KeyCommand command)
    {
        StopRecording();
        recording = command;
        ShowHint();
        Reload();
        // Seen before the menu bar gets the key, so the old shortcut does not fire.
        Keymap.Shared.Recorder = Recorded;
    }

    private void StopRecording()
    {
        if (recording is not null) Keymap.Shared.Recorder = null;
        recording = null;
    }

    private bool Recorded(KeyEventArgs e)
    {
        if (recording is not { } command) return false;
        // Shift, Ctrl and Alt by themselves are the start of a shortcut, not one.
        if (Shortcut.NameOf(e) is not { } name) return true;
        var plain = Keyboard.Modifiers == ModifierKeys.None;
        if (plain && name == "escape")
        {
            Finish();
            return true;
        }
        if (plain && name == "delete")
        {
            Keymap.Shared.Set(null, command.Id);
            Finish();
            return true;
        }
        if (Shortcut.From(e) is not { } shortcut)
        {
            Ui.Beep();
            return true;
        }
        Assign(shortcut, command);
        return true;
    }

    /// <summary>Gives a command a shortcut, asking first if another command has it.</summary>
    public void Assign(Shortcut shortcut, KeyCommand command, bool askAboutConflicts = true)
    {
        if (Keymap.Shared.HolderOf(shortcut, command.Id) is { } other)
        {
            if (askAboutConflicts)
            {
                StopRecording();
                if (!Dialog.Confirm($"{shortcut.Display} is already used by “{other.Title}”",
                        $"Give it to “{command.Title}” instead? “{other.Title}” will have no shortcut.", "Reassign"))
                {
                    Finish();
                    return;
                }
            }
            Keymap.Shared.Set(null, other.Id);
        }
        Keymap.Shared.Set(shortcut, command.Id);
        Finish();
    }

    private void Finish()
    {
        StopRecording();
        ShowHint();
        Reload();
    }

    private void ResetAll()
    {
        if (!Dialog.Confirm("Reset every shortcut to its default?", "Your own shortcuts will be forgotten.", "Reset All")) return;
        Keymap.Shared.ResetAll();
        Reload();
    }
}
