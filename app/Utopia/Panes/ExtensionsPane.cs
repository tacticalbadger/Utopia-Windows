using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;

namespace Utopia;

internal sealed record VsxFiles(string? Download, string? Icon, string? Sha256);

internal sealed record VsxExtension(string Namespace, string Name, string? Version, string? DisplayName, string? Description, long? DownloadCount, VsxFiles? Files)
{
    public string Id => $"{Namespace}.{Name}";
    public string Title => DisplayName ?? Name;
}

/// <summary>Searches the Open VSX registry and installs extensions from it.</summary>
internal sealed class ExtensionsModel
{
    private sealed record VsxSearch(List<VsxExtension> Extensions);

    /// <summary>One extension's own page in the registry, which names its downloads.</summary>
    private sealed record VsxDetail(VsxFiles? Files);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public string Query = "";
    public bool ThemesOnly = true;
    public List<VsxExtension> Results { get; private set; } = [];
    public string Status { get; private set; } = "Loading…";
    public HashSet<string> Busy { get; } = [];
    public Dictionary<string, InstalledExtension> Installed { get; } = [];
    public bool ShowBorrowable;
    /// <summary>The extensions that have something of their own to open, by id.</summary>
    public HashSet<string> Openable { get; private set; } = [];
    private readonly WorkspaceController workspace;
    private int generation;

    /// <summary>Something the view shows has changed.</summary>
    public event Action? Changed;

    public ExtensionsModel(WorkspaceController workspace)
    {
        this.workspace = workspace;
        Notices.ExtensionMenusChanged += ReadMenus;
        ReadMenus(workspace);
        Search();
    }

    public void Dispose() => Notices.ExtensionMenusChanged -= ReadMenus;

    private void ReadMenus(WorkspaceController changed)
    {
        if (!ReferenceEquals(changed, workspace)) return;
        var now = workspace.ExtensionHost.Views.Menus.Where(menu => menu.HasPages).Select(menu => menu.Id).ToHashSet();
        if (now.SetEquals(Openable)) return;
        Openable = now;
        Changed?.Invoke();
    }

    public void Open(string id) => workspace.ExtensionHost.Views.Open(id);

    /// <summary>Whether the programs extensions need are there, in a sentence.</summary>
    public static string RuntimeNote =>
        ExtensionCatalog.Node is { } node
            ? $"Extensions run with Node.js at {Paths.AbbreviatingTilde(node)}."
            : "Node.js was not found, so extensions that run code cannot start. Install it (for example with “winget install OpenJS.NodeJS.LTS”).";

    /// <summary>The registry's name for this PC's kind of processor.</summary>
    private static string Platform => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win32-arm64" : "win32-x64";

    /// <summary>
    /// Extensions with programs inside publish one build per platform; the
    /// one for this PC is used when there is one, else the universal build.
    /// </summary>
    private static (string Link, string? Checksum)? Download(VsxExtension ext)
    {
        var address = $"https://open-vsx.org/api/{Uri.EscapeDataString(ext.Namespace)}/{Uri.EscapeDataString(ext.Name)}/{Platform}";
        try
        {
            var text = Http.GetStringAsync(address).GetAwaiter().GetResult();
            if (JsonSerializer.Deserialize<VsxDetail>(text, Core.Json) is { Files.Download: { Length: > 0 } link } detail) return (link, detail.Files.Sha256);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { }
        return ext.Files?.Download is { Length: > 0 } general ? (general, ext.Files.Sha256) : null;
    }

    /// <summary>Only the registry's own addresses are fetched, and only over a secure connection.</summary>
    private static bool Trusted(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("open-vsx.org", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".open-vsx.org", StringComparison.OrdinalIgnoreCase));

    public void Search()
    {
        generation++;
        var stamp = generation;
        var text = Query.Trim();
        var address = "https://open-vsx.org/api/-/search?query=" + Uri.EscapeDataString(text) + "&size=40&sortBy="
            + (text.Length == 0 ? "downloadCount" : "relevance") + "&sortOrder=desc" + (ThemesOnly ? "&category=Themes" : "");
        Status = "Searching…";
        Changed?.Invoke();
        Core.Background(() =>
        {
            VsxSearch? reply = null;
            var failure = "";
            try { reply = JsonSerializer.Deserialize<VsxSearch>(Http.GetStringAsync(address).GetAwaiter().GetResult(), Core.Json); }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { failure = error.Message; }
            Ui.Post(() =>
            {
                if (generation != stamp) return;
                if (reply?.Extensions is { } found)
                {
                    Results = found;
                    Status = found.Count == 0 ? "Nothing found." : "";
                }
                else
                {
                    Results = [];
                    Status = $"The registry could not be reached. {failure}";
                }
                Changed?.Invoke();
            });
        });
    }

    public void Install(VsxExtension ext)
    {
        if (!Busy.Add(ext.Id)) return;
        Changed?.Invoke();
        Core.Background(() =>
        {
            InstalledExtension? info = null;
            var failure = "";
            string? file = null;
            try
            {
                if (Download(ext) is not var (link, checksum)) throw new CoreFailure("The registry lists no download for this extension.");
                if (!Trusted(link)) throw new CoreFailure("The registry named a download that is not on its own servers, so it was not fetched.");
                var data = Http.GetByteArrayAsync(link).GetAwaiter().GetResult();
                // The registry publishes a checksum beside each package.
                if (checksum is { Length: > 0 } && Trusted(checksum))
                {
                    string expected;
                    try { expected = Http.GetStringAsync(checksum).GetAwaiter().GetResult(); }
                    catch (Exception error) when (error is HttpRequestException or TaskCanceledException) { expected = ""; }
                    var wanted = expected.Split(' ', '\n', '\r', '\t').FirstOrDefault(part => part.Length > 0)?.ToLowerInvariant() ?? "";
                    var actual = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                    if (wanted.Length > 0 && wanted != actual)
                    {
                        throw new CoreFailure("The download did not match the registry's checksum, so it was not installed.");
                    }
                }
                file = Path.Combine(Path.GetTempPath(), $"utopia-{Guid.NewGuid():N}.vsix");
                File.WriteAllBytes(file, data);
                info = Core.Call<InstalledExtension>("vsix.install", new { vsix = file, dest = AppPaths.ExtensionsDirectory });
            }
            catch (Exception error) when (error is CoreFailure or HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or JsonException)
            {
                failure = error.Message;
            }
            finally
            {
                try
                {
                    if (file is not null) File.Delete(file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            Ui.Post(() =>
            {
                Busy.Remove(ext.Id);
                if (info is not null)
                {
                    Installed[ext.Id] = info;
                    ThemeManager.Shared.ReloadCatalog();
                    Notices.PostThemeChanged();
                    // Extensions that run code start in every open workspace.
                    ExtensionCatalog.Invalidate();
                }
                else
                {
                    Dialog.Error($"{ext.Title} could not be installed", failure);
                }
                Changed?.Invoke();
            });
        });
    }
}

internal sealed class ExtensionsView : ScrollViewer
{
    private readonly ExtensionsModel model;
    private readonly StackPanel page = new();
    private bool building;

    public ExtensionsView(ExtensionsModel model)
    {
        this.model = model;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Content = page;
        Focusable = false;
        model.Changed += Rebuild;
        Loaded += (_, _) =>
        {
            Unhook();
            Notices.ThemeChanged += Rebuild;
            Notices.ExtensionsChanged += Rebuild;
            // What is installed is read on another thread, and may arrive while the list is on show.
            Notices.ExtensionListChanged += Rebuild;
            Rebuild();
            // An extension put in the folder by hand since it was read is found now.
            ExtensionCatalog.LookAgain();
        };
        Unloaded += (_, _) => Unhook();
        Rebuild();
    }

    private void Unhook()
    {
        Notices.ThemeChanged -= Rebuild;
        Notices.ExtensionsChanged -= Rebuild;
        Notices.ExtensionListChanged -= Rebuild;
    }

    private Border Box(StackPanel inside) => new()
    {
        Child = inside, Padding = new Thickness(10), Background = T.B(K.SidebarBg), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 10, 0, 0),
    };

    private static CheckBox Switch(bool on, Action<bool> changed, string name)
    {
        var box = new CheckBox { IsChecked = on, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        box.Checked += (_, _) => changed(true);
        box.Unchecked += (_, _) => changed(false);
        System.Windows.Automation.AutomationProperties.SetName(box, name);
        return box;
    }

    /// <summary>The button that opens what an extension has to show, when it has something.</summary>
    private void AddOpen(DockPanel row, InstalledCode ext)
    {
        if (!model.Openable.Contains(ext.Id)) return;
        var open = Make.Button("Open", () => model.Open(ext.Id));
        open.MinHeight = 22;
        open.FontSize = 11.5;
        open.Margin = new Thickness(6, 0, 6, 0);
        System.Windows.Automation.AutomationProperties.SetName(open, $"Open {ext.Name}");
        DockPanel.SetDock(open, Dock.Right);
        row.Children.Add(open);
    }

    private void Rebuild()
    {
        if (building) return;
        building = true;
        var scroll = VerticalOffset;
        var queryHadFocus = Keyboard.FocusedElement is TextBox { Tag: "query" };
        try
        {
            page.Children.Clear();
            Background = T.B(K.Bg);
            var top = new StackPanel { Margin = new Thickness(16) };
            top.Children.Add(Make.Label("Extensions", 15, FontWeights.SemiBold));
            var about = Make.Label("From the Open VSX registry of VS Code extensions. To open one that has pages of its own, such as a chat, press Open beside it here, or right-click in any pane and choose Extensions.", 12, color: K.Muted, wrap: true);
            about.Margin = new Thickness(0, 10, 0, 0);
            top.Children.Add(about);
            var runtime = Make.Label(ExtensionsModel.RuntimeNote, 11.5, color: K.Muted, wrap: true);
            runtime.Margin = new Thickness(0, 10, 0, 0);
            top.Children.Add(runtime);

            var onDisk = ExtensionCatalog.Installed();
            if (onDisk.Count > 0)
            {
                var list = new StackPanel();
                list.Children.Add(Make.Label("INSTALLED", 10.5, FontWeights.SemiBold, K.Muted));
                foreach (var ext in onDisk)
                {
                    var held = ext;
                    var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
                    var remove = Make.Button("Remove", () => ExtensionCatalog.Uninstall(held));
                    remove.MinHeight = 22;
                    remove.FontSize = 11.5;
                    DockPanel.SetDock(remove, Dock.Right);
                    row.Children.Add(remove);
                    AddOpen(row, held);
                    row.Children.Add(Switch(ext.IsEnabled, on => ExtensionCatalog.SetEnabled(held.Id, on), ext.Name));
                    var name = Make.Label(ext.Name, 12.5, FontWeights.Medium);
                    name.Margin = new Thickness(0, 0, 8, 0);
                    row.Children.Add(name);
                    var version = Make.Label(ext.Version, 11, color: K.Muted);
                    version.Margin = new Thickness(0, 0, 8, 0);
                    row.Children.Add(version);
                    row.Children.Add(Make.Label(ext.Summary, 11, color: K.Muted));
                    list.Children.Add(row);
                }
                top.Children.Add(Box(list));
            }

            var borrowable = ExtensionCatalog.Borrowable();
            if (borrowable.Count > 0)
            {
                var list = new StackPanel();
                var heading = Make.Label(
                    $"{(model.ShowBorrowable ? "▾" : "▸")} FROM THE VS CODE ON THIS PC  {borrowable.Count(ext => ext.IsEnabled)} of {borrowable.Count} on",
                    10.5, FontWeights.SemiBold, K.Muted);
                heading.Cursor = Cursors.Hand;
                heading.MouseLeftButtonUp += (_, _) =>
                {
                    model.ShowBorrowable = !model.ShowBorrowable;
                    Rebuild();
                };
                list.Children.Add(heading);
                if (model.ShowBorrowable)
                {
                    var note = Make.Label("These are used where VS Code keeps them, and only the ones you switch on. Some publishers, Microsoft among them, license their extensions for use in their own products only.", 11, color: K.Muted, wrap: true);
                    note.Margin = new Thickness(0, 4, 0, 2);
                    list.Children.Add(note);
                    foreach (var ext in borrowable)
                    {
                        var held = ext;
                        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
                        AddOpen(row, held);
                        row.Children.Add(Switch(ext.IsEnabled, on => ExtensionCatalog.SetBorrowed(held.Id, on), ext.Name));
                        var name = Make.Label(ext.Name, 12.5, FontWeights.Medium);
                        name.Margin = new Thickness(0, 0, 8, 0);
                        row.Children.Add(name);
                        row.Children.Add(Make.Label(ext.Origin == ExtensionOrigin.VsCodeBundled ? "built into VS Code" : ext.Id, 11, color: K.Muted));
                        list.Children.Add(row);
                    }
                }
                top.Children.Add(Box(list));
            }

            var search = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            var kind = new ComboBox { Width = 120, FontFamily = Ui.Font, FontSize = 12.5, Margin = new Thickness(10, 0, 0, 0) };
            kind.Items.Add("Themes");
            kind.Items.Add("Everything");
            kind.SelectedIndex = model.ThemesOnly ? 0 : 1;
            kind.SelectionChanged += (_, _) =>
            {
                if (building) return;
                model.ThemesOnly = kind.SelectedIndex == 0;
                model.Search();
            };
            DockPanel.SetDock(kind, Dock.Right);
            search.Children.Add(kind);
            var field = Make.Field("Search Open VSX");
            field.Tag = "query";
            field.Text = model.Query;
            field.TextChanged += (_, _) => model.Query = field.Text;
            field.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                model.Search();
                e.Handled = true;
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(field, "ExtensionSearch");
            search.Children.Add(field);
            top.Children.Add(search);
            if (queryHadFocus)
            {
                Ui.Post(() =>
                {
                    field.Focus();
                    field.CaretIndex = field.Text.Length;
                });
            }
            if (model.Status.Length > 0)
            {
                var status = Make.Label(model.Status, 12, color: K.Muted, wrap: true);
                status.Margin = new Thickness(0, 10, 0, 0);
                top.Children.Add(status);
            }
            page.Children.Add(top);
            foreach (var ext in model.Results) page.Children.Add(RowFor(ext));
        }
        finally { building = false; }
        ScrollToVerticalOffset(scroll);
    }

    private static string Compact(long count) => count switch
    {
        >= 1_000_000 => $"{count / 1_000_000.0:0.#}M",
        >= 1_000 => $"{count / 1_000.0:0.#}K",
        _ => count.ToString(),
    };

    private FrameworkElement RowFor(VsxExtension ext)
    {
        var row = new DockPanel { Margin = new Thickness(16, 10, 16, 10) };
        var icon = new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(6), Background = T.B(K.SidebarBg), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Top };
        if (ext.Files?.Icon is { Length: > 0 } address && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = uri;
                image.DecodePixelWidth = 76;
                image.EndInit();
                icon.Child = new Image { Source = image, Stretch = Stretch.Uniform };
            }
            catch (Exception error) when (error is NotSupportedException or IOException or ArgumentException or InvalidOperationException) { }
        }
        row.Children.Add(icon);

        FrameworkElement? action = null;
        if (model.Busy.Contains(ext.Id))
        {
            action = Make.Label("Installing…", 12, color: K.Muted);
        }
        else if (!model.Installed.ContainsKey(ext.Id))
        {
            var install = Make.Button("Install", () => model.Install(ext));
            System.Windows.Automation.AutomationProperties.SetName(install, $"Install {ext.Title}");
            action = install;
        }
        if (action is not null)
        {
            action.VerticalAlignment = VerticalAlignment.Top;
            action.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(action, Dock.Right);
            row.Children.Add(action);
        }

        var text = new StackPanel();
        var title = new TextBlock { FontFamily = Ui.Font, TextTrimming = TextTrimming.CharacterEllipsis };
        title.Inlines.Add(new System.Windows.Documents.Run(ext.Title) { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = T.B(K.Fg) });
        title.Inlines.Add(new System.Windows.Documents.Run("  " + ext.Namespace) { FontSize = 11.5, Foreground = T.B(K.Muted) });
        if (ext.DownloadCount is { } count) title.Inlines.Add(new System.Windows.Documents.Run($"  ↓ {Compact(count)}") { FontSize = 11, Foreground = T.B(K.Muted) });
        text.Children.Add(title);
        if (!string.IsNullOrEmpty(ext.Description))
        {
            var description = Make.Label(ext.Description, 12, color: K.Muted, wrap: true);
            description.MaxHeight = 34;
            description.Margin = new Thickness(0, 3, 0, 0);
            text.Children.Add(description);
        }
        if (model.Installed.TryGetValue(ext.Id, out var info))
        {
            if (info.Themes.Count == 0)
            {
                var done = Make.Label(info.RunsCode ? "Installed and started in the open workspaces." : "Installed.", 11.5, color: K.Added);
                done.Margin = new Thickness(0, 3, 0, 0);
                text.Children.Add(done);
            }
            else
            {
                var apply = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                var label = Make.Label("Installed. Apply:", 11.5, color: K.Muted);
                label.Margin = new Thickness(0, 0, 6, 0);
                apply.Children.Add(label);
                foreach (var theme in info.Themes.Take(6))
                {
                    var held = theme;
                    var button = Make.Button(theme.Name, () => ThemeManager.Shared.Select(held));
                    button.MinHeight = 22;
                    button.FontSize = 11.5;
                    button.Margin = new Thickness(0, 0, 6, 4);
                    apply.Children.Add(button);
                }
                text.Children.Add(apply);
            }
        }
        row.Children.Add(text);
        var holder = new StackPanel();
        holder.Children.Add(row);
        holder.Children.Add(new Border { Height = 1, Background = T.B(K.Border), Opacity = 0.35 });
        return holder;
    }
}

internal sealed class ExtensionsPane : Pane
{
    public ExtensionsModel Model { get; }
    private readonly ExtensionsView view;

    public ExtensionsPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        Model = new ExtensionsModel(workspace);
        view = new ExtensionsView(Model);
    }

    public override void Dispose() => Model.Dispose();

    public override FrameworkElement View => view;
}
