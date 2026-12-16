namespace Utopia;

/// <summary>The theme in use, under the names VS Code's pages know its colours by.</summary>
internal static class WebviewTheme
{
    public static JsonObject Current => Of(T.C);

    public static JsonObject Of(Theme theme) => new()
    {
        ["kind"] = theme.IsDark ? "dark" : "light",
        ["name"] = theme.Name,
        ["id"] = theme.Id,
        ["variables"] = Variables(theme),
    };

    private static readonly (K Key, string[] Names)[] Names =
    [
        (K.Fg, ["foreground", "editor-foreground", "editorWidget-foreground", "icon-foreground", "menu-foreground", "dropdown-foreground",
            "charts-foreground", "settings-textInputForeground", "settings-dropdownForeground", "quickInput-foreground", "notifications-foreground",
            "breadcrumb-foreground", "editorHoverWidget-foreground", "editorSuggestWidget-foreground", "chat-slashCommandForeground",
            "textPreformat-foreground"]),
        (K.Bg, ["editor-background", "editorPane-background", "editorGutter-background", "panel-background", "editorStickyScroll-background",
            "terminal-background", "notebook-editorBackground"]),
        (K.SidebarBg, ["sideBar-background", "activityBar-background", "sideBarSectionHeader-background", "editorWidget-background",
            "menu-background", "dropdown-background", "dropdown-listBackground", "quickInput-background", "notifications-background",
            "editorHoverWidget-background", "editorSuggestWidget-background", "textCodeBlock-background", "textBlockQuote-background",
            "textPreformat-background", "editorGroupHeader-tabsBackground", "settings-dropdownBackground",
            "editorMarkerNavigationInfo-headerBackground"]),
        (K.SidebarFg, ["sideBar-foreground", "sideBarTitle-foreground", "sideBarSectionHeader-foreground", "activityBar-foreground"]),
        (K.Muted, ["descriptionForeground", "disabledForeground", "input-placeholderForeground", "editorCodeLens-foreground",
            "tab-inactiveForeground", "editorInlayHint-foreground", "breadcrumb-focusForeground"]),
        (K.Border, ["panel-border", "sideBar-border", "widget-border", "editorWidget-border", "menu-border", "menu-separatorBackground",
            "dropdown-border", "editorGroup-border", "textSeparator-foreground", "textBlockQuote-border", "diffEditor-border",
            "sideBarActivityBarTop-border", "editorHoverWidget-border", "tree-indentGuidesStroke", "settings-dropdownBorder",
            "diffEditor-diagonalFill", "editorStickyScroll-border", "inlineChatInput-border", "chat-requestBorder", "commandCenter-border"]),
        (K.Accent, ["focusBorder", "textLink-foreground", "textLink-activeForeground", "progressBar-background", "inputOption-activeBorder",
            "charts-blue", "panelTitle-activeBorder", "list-highlightForeground", "sash-hoverBorder", "activityBarBadge-background",
            "notificationLink-foreground"]),
        (K.InputBg, ["input-background", "settings-textInputBackground", "checkbox-background"]),
        (K.InputFg, ["input-foreground", "checkbox-foreground"]),
        (K.InputBorder, ["input-border", "settings-textInputBorder", "checkbox-border"]),
        (K.ButtonBg, ["button-background"]),
        (K.ButtonFg, ["button-foreground", "activityBarBadge-foreground"]),
        (K.ListActiveBg, ["list-activeSelectionBackground", "menu-selectionBackground", "quickInputList-focusBackground", "list-focusBackground",
            "editorSuggestWidget-selectedBackground", "badge-background", "inputOption-activeBackground"]),
        (K.ListActiveFg, ["list-activeSelectionForeground", "menu-selectionForeground", "quickInputList-focusForeground", "badge-foreground",
            "inputOption-activeForeground", "list-inactiveSelectionForeground"]),
        (K.ListHoverBg, ["list-hoverBackground", "toolbar-hoverBackground", "list-inactiveSelectionBackground", "button-secondaryBackground",
            "editorStickyScrollHover-background", "list-dropBackground", "editorGroup-dropBackground", "chat-slashCommandBackground"]),
        (K.Selection, ["editor-selectionBackground", "selection-background"]),
        (K.LineHighlight, ["editor-lineHighlightBackground", "editor-rangeHighlightBackground"]),
        (K.LineNumber, ["editorLineNumber-foreground"]),
        (K.LineNumberActive, ["editorLineNumber-activeForeground"]),
        (K.Cursor, ["editorCursor-foreground"]),
        (K.TabActiveBg, ["tab-activeBackground"]),
        (K.TabInactiveBg, ["tab-inactiveBackground"]),
        (K.TabActiveFg, ["tab-activeForeground", "panelTitle-activeForeground"]),
        (K.StatusBg, ["statusBar-background"]),
        (K.StatusFg, ["statusBar-foreground"]),
        (K.TitleBg, ["titleBar-activeBackground"]),
        (K.TitleFg, ["titleBar-activeForeground"]),
        (K.Added, ["gitDecoration-addedResourceForeground", "editorGutter-addedBackground", "charts-green", "testing-iconPassed"]),
        (K.Untracked, ["gitDecoration-untrackedResourceForeground"]),
        (K.Modified, ["gitDecoration-modifiedResourceForeground", "editorGutter-modifiedBackground"]),
        (K.Deleted, ["gitDecoration-deletedResourceForeground", "editorGutter-deletedBackground", "charts-red"]),
        (K.Conflict, ["gitDecoration-conflictingResourceForeground"]),
        (K.Error, ["errorForeground", "editorError-foreground", "inputValidation-errorBorder", "testing-iconFailed", "problemsErrorIcon-foreground"]),
        (K.Warning, ["editorWarning-foreground", "inputValidation-warningBorder", "charts-yellow", "charts-orange", "problemsWarningIcon-foreground",
            "notificationsWarningIcon-foreground"]),
        (K.DiffAddBg, ["diffEditor-insertedTextBackground", "diffEditor-insertedLineBackground", "diffEditorGutter-insertedLineBackground"]),
        (K.DiffDelBg, ["diffEditor-removedTextBackground", "diffEditor-removedLineBackground", "diffEditorGutter-removedLineBackground"]),
        (K.TermFg, ["terminal-foreground"]),
    ];

    private static readonly string[] AnsiNames = ["Black", "Red", "Green", "Yellow", "Blue", "Magenta", "Cyan", "White"];

    private static JsonObject Variables(Theme theme)
    {
        var variables = new JsonObject();
        void Set(string name, string value) => variables["--vscode-" + name] = value;
        foreach (var (key, names) in Names)
        {
            var color = Css(theme[key]);
            foreach (var name in names) Set(name, color);
        }
        var ansi = theme.Ansi;
        for (var i = 0; i < ansi.Length; i++) Set($"terminal-ansi{(i < 8 ? "" : "Bright")}{AnsiNames[i % 8]}", Css(ansi[i]));
        Set("charts-purple", Css(ansi[5]));
        Set("button-hoverBackground", Css(theme[K.ButtonBg].Mixed(theme[K.Fg], 0.12)));
        Set("button-secondaryForeground", Css(theme[K.Fg]));
        Set("button-secondaryHoverBackground", Css(theme[K.ListHoverBg].Mixed(theme[K.Fg], 0.08)));
        foreach (var (name, strength) in new[] { ("background", 0.2), ("hoverBackground", 0.35), ("activeBackground", 0.45) })
        {
            Set("scrollbarSlider-" + name, Css(theme[K.Fg].WithAlpha(strength)));
        }
        foreach (var name in new[] { "scrollbar-shadow", "widget-shadow", "editorStickyScroll-shadow" })
        {
            Set(name, theme.IsDark ? "rgba(0,0,0,0.4)" : "rgba(0,0,0,0.16)");
        }
        Set("editor-findMatchHighlightBackground", Css(theme[K.Warning].WithAlpha(0.3)));
        Set("editor-findMatchBackground", Css(theme[K.Warning].WithAlpha(0.5)));
        // What VS Code gives its pages on Windows.
        Set("font-family", "\"Segoe WPC\", \"Segoe UI\", sans-serif");
        Set("font-size", "13px");
        Set("font-weight", "normal");
        Set("editor-font-family", FontStack(ThemeManager.Shared.EditorFont.Source));
        Set("editor-font-size", $"{Math.Round(ThemeManager.Shared.EditorFontSize)}px");
        Set("editor-font-weight", "normal");
        return variables;
    }

    /// <summary>A list of fonts as Windows' own views take one, written as a style sheet does.</summary>
    public static string FontStack(string fonts) =>
        string.Join(", ", fonts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => $"\"{name.Replace("\"", "").Replace("\\", "")}\"").Append("monospace"));

    public static string Css(Color color) => color.A == 255
        ? color.HexString()
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"rgba({color.R},{color.G},{color.B},{color.A / 255.0:0.000})");
}
