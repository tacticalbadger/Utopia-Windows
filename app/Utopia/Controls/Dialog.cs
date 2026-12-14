namespace Utopia;

/// <summary>The questions the app asks in a small window of its own.</summary>
internal static class Dialog
{
    /// <summary>The window a question belongs to: the one in use, else the main one.</summary>
    private static Window? Owner()
    {
        var app = Application.Current;
        if (app is null) return null;
        return app.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive && window.IsVisible)
            ?? (app.MainWindow is { IsVisible: true } main ? main : null);
    }

    /// <summary>
    /// Shows a question and returns the index of the button chosen, or -1
    /// when the window was closed without choosing. The first button is the
    /// one Enter presses; "Cancel" is the one Escape presses.
    /// </summary>
    private static (int Choice, string Text) Ask(string title, string detail, string[] buttons, bool destructive = false,
        bool field = false, string value = "", string placeholder = "", Window? owner = null)
    {
        var theme = T.C;
        var window = new Window
        {
            Title = "Utopia",
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = theme.B(K.Bg),
            MinWidth = 380,
            MaxWidth = 560,
        };
        owner ??= Owner();
        if (owner is not null && !ReferenceEquals(owner, window)) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var stack = new StackPanel { Margin = new Thickness(22, 20, 22, 18) };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontFamily = Ui.Font,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = theme.B(K.Fg),
            TextWrapping = TextWrapping.Wrap,
        });
        if (detail.Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = detail.Length > 1500 ? detail[..1500] : detail,
                FontFamily = Ui.Font,
                FontSize = 12.5,
                Foreground = theme.B(K.Muted),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
                MaxHeight = 320,
            });
        }
        TextBox? box = null;
        if (field)
        {
            box = Make.Field(placeholder, 13);
            box.Text = value;
            box.Width = 340;
            box.HorizontalAlignment = HorizontalAlignment.Left;
            box.Margin = new Thickness(0, 12, 0, 0);
            stack.Children.Add(box);
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var choice = -1;
        for (var i = buttons.Length - 1; i >= 0; i--)
        {
            var index = i;
            var button = Make.Button(buttons[i], () =>
            {
                choice = index;
                window.Close();
            }, primary: i == 0);
            button.MinWidth = 84;
            button.Margin = new Thickness(8, 0, 0, 0);
            button.IsCancel = buttons[i] == "Cancel" || (buttons.Length == 1);
            if (i == 0 && destructive) button.Foreground = theme.B(K.Error);
            System.Windows.Automation.AutomationProperties.SetName(button, buttons[i]);
            row.Children.Add(button);
        }
        stack.Children.Add(row);
        window.Content = stack;
        window.Loaded += (_, _) =>
        {
            if (box is not null)
            {
                box.Focus();
                box.SelectAll();
            }
        };
        window.ShowDialog();
        return (choice, box?.Text ?? "");
    }

    public static void Error(string title, string detail, Window? owner = null)
    {
        Log.Info($"dialog: {title}: {detail}");
        Ask(title, detail, ["OK"], owner: owner);
    }

    /// <summary>Says something that is no fault: a title, a line or two, and OK.</summary>
    public static void Message(string title, string detail, Window? owner = null) => Ask(title, detail, ["OK"], owner: owner);

    public static bool Confirm(string title, string detail, string button, bool destructive = false) =>
        Ask(title, detail, [button, "Cancel"], destructive).Choice == 0;

    /// <summary>
    /// A message with buttons of the asker's own, and "Dismiss". Returns the
    /// index of the button chosen, or -1 when it was dismissed.
    /// </summary>
    public static int Options(string title, string detail, IReadOnlyList<string> items, Window? owner = null)
    {
        var choice = Ask(title, detail, [.. items, "Dismiss"], owner: owner).Choice;
        return choice >= 0 && choice < items.Count ? choice : -1;
    }

    /// <summary>One of three: the first button (0), the second (1), or Cancel (-1 or 2).</summary>
    public static int Choose(string title, string detail, string first, string second) =>
        Ask(title, detail, [first, second, "Cancel"]).Choice;

    /// <summary>Asks for one line of text. Returns null when cancelled or left empty.</summary>
    public static string? Prompt(string title, string detail = "", string value = "", string placeholder = "", string button = "OK")
    {
        var (choice, text) = Ask(title, detail, [button, "Cancel"], field: true, value: value, placeholder: placeholder);
        if (choice != 0) return null;
        var trimmed = text.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>As <see cref="Prompt"/>, for an answer that may be nothing at all: whether it was given, and what it was.</summary>
    public static (bool Given, string Text) PromptAllowingEmpty(string title, string detail, string button)
    {
        var (choice, text) = Ask(title, detail, [button, "Cancel"], field: true);
        return (choice == 0, text);
    }

    /// <summary>Asks for several lines of text, starting from what there is. Null when cancelled.</summary>
    public static string? PromptLong(string title, string detail, string value, string button = "OK")
    {
        var theme = T.C;
        var window = new Window
        {
            Title = "Utopia",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = theme.B(K.Bg),
        };
        if (Owner() is { } owner) window.Owner = owner; else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var stack = new StackPanel { Margin = new Thickness(22, 20, 22, 18) };
        stack.Children.Add(new TextBlock { Text = title, FontFamily = Ui.Font, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = theme.B(K.Fg), TextWrapping = TextWrapping.Wrap });
        if (detail.Length > 0)
        {
            stack.Children.Add(new TextBlock { Text = detail, FontFamily = Ui.Font, FontSize = 12.5, Foreground = theme.B(K.Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        }
        var box = Make.Field("", 13);
        box.Text = value;
        box.AcceptsReturn = true;
        box.TextWrapping = TextWrapping.Wrap;
        box.VerticalContentAlignment = VerticalAlignment.Top;
        box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        box.Height = 150;
        box.Margin = new Thickness(0, 12, 0, 0);
        stack.Children.Add(box);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var accepted = false;
        var cancel = Make.Button("Cancel", window.Close);
        cancel.IsCancel = true;
        cancel.MinWidth = 84;
        var ok = Make.Button(button, () =>
        {
            accepted = true;
            window.Close();
        });
        ok.MinWidth = 84;
        ok.Margin = new Thickness(8, 0, 0, 0);
        row.Children.Add(cancel);
        row.Children.Add(ok);
        stack.Children.Add(row);
        window.Content = stack;
        window.Loaded += (_, _) => box.Focus();
        window.ShowDialog();
        return accepted ? box.Text : null;
    }

    public static string? ChooseFolder(string title, string button = "Choose")
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
        var owner = Owner();
        var chosen = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return chosen == true ? Paths.Canonical(dialog.FolderName) : null;
    }

    public static string? ChooseFile(string title, string filter = "All files|*.*")
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter };
        var owner = Owner();
        var chosen = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return chosen == true ? Paths.Canonical(dialog.FileName) : null;
    }
}

/// <summary>What the app does with a file or a folder outside itself.</summary>
internal static class Shell32
{
    /// <summary>Shows a file or a folder in File Explorer, selected.</summary>
    public static void Reveal(string path)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            start.ArgumentList.Add("/select," + path);
            System.Diagnostics.Process.Start(start)?.Dispose();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Error($"explorer could not show {path}", error);
        }
    }

    /// <summary>Opens a file, a folder or an address with whatever Windows opens it with.</summary>
    public static void Open(string target)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Log.Error($"{target} could not be opened", error);
        }
    }

    public static void Copy(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException error) { Log.Error("the clipboard could not be written", error); }
    }
}
