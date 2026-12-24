using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Utopia;

/// <summary>The web view that is part of Windows: one engine for every page of this copy of the app.</summary>
internal static class WebviewEngine
{
    /// <summary>Where the engine is had from, on a PC that came without it.</summary>
    public const string Download = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    private static Task<CoreWebView2Environment>? shared;

    public static Task<CoreWebView2Environment> Environment()
    {
        // One that failed is tried again: the engine may have been installed meanwhile.
        if (shared is null || shared.IsFaulted || shared.IsCanceled) shared = Create();
        return shared;
    }

    /// <summary>The engine's own process ended; the next page starts another.</summary>
    public static void Forget() => shared = null;

    private static Task<CoreWebView2Environment> Create()
    {
        // Pages have an origin of their own, and count as secure ones, as they do in VS Code.
        var scheme = new CoreWebView2CustomSchemeRegistration(WebviewFiles.Scheme) { TreatAsSecure = true, HasAuthorityComponent = true };
        scheme.AllowedOrigins.Add(WebviewFiles.Scheme + "://*");
        var options = new CoreWebView2EnvironmentOptions(customSchemeRegistrations: [scheme]);
        return CoreWebView2Environment.CreateAsync(null, AppPaths.WebviewDirectory, options);
    }
}

/// <summary>
/// A page drawn by an extension: either a tab the extension opened (a webview
/// panel) or one of the views it declares for a side bar.
///
/// The page has an origin of its own, <c>utopia-webview://&lt;extension id&gt;</c>.
/// The only files it can read are those under the folders its extension
/// named, and the only way out of it is messages to that extension.
/// </summary>
internal sealed class WebviewPane : Pane
{
    private readonly Grid holder = new() { Focusable = true, FocusVisualStyle = null };
    /// <summary>Made when there is a page to show, so a tab that stays hidden costs little.</summary>
    private WebView2? web;
    private Task<CoreWebView2>? core;
    private readonly WebviewFiles files = new();
    private StartPromptView? notice;

    private string? label;
    private string? iconPath;
    private string? html;
    private string origin = "extension";
    private string? savedState;
    private bool scripts;
    /// <summary>Counts the pages shown, so that word from an earlier one is not taken for the latest.</summary>
    private int load;
    private bool ready;
    private bool disposed;
    private List<string> waiting = [];
    /// <summary>The page on show: its address, without what follows "?" or "#", and its contents.</summary>
    private (string Address, byte[] Data) page = ("", []);
    private string? startScript;
    private readonly List<DateTime> ends = [];

    /// <summary>True once the extension host knows this pane and fills it.</summary>
    public bool Attached;
    /// <summary>What the host was last told about where the pane is.</summary>
    public string Reported = "";

    public WebviewPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        holder.Children.Add(still);
        holder.Loaded += (_, _) =>
        {
            // Coming on screen with its workspace, and not by its tab, is being shown too.
            if (!disposed) Views.Attach(this);
            if (Overlays.Any) aside = true;
            Arrange();
            Views.Refresh();
        };
        holder.Unloaded += (_, _) => Views.Refresh();
        Overlays.Changed += StandAside;
    }

    private ExtensionViews Views => Workspace.ExtensionHost.Views;

    public override FrameworkElement View => holder;
    public override string Title => label ?? Ref.DefaultTitle;
    public ImageSource? Icon { get; private set; }
    public bool IsOnScreen => PresentationSource.FromVisual(holder) is not null;

    /// <summary>The engine behind the page. Null until it has started, and again from the moment it ends by itself.</summary>
    private CoreWebView2? Engine
    {
        get
        {
            try { return web?.CoreWebView2; }
            catch (Exception error) when (Expected(error)) { return null; }
        }
    }

    /// <summary>What the web view throws when its engine has gone, or will not do something. None of it is worth more than the page.</summary>
    private static bool Expected(Exception error) =>
        error is COMException or InvalidOperationException or ArgumentException or NotImplementedException or OperationCanceledException;

    // While there is no page yet, the pane itself keeps the keyboard for it.
    public override void Focus()
    {
        if (web is { IsVisible: true } page && Engine is not null) page.Focus(); else holder.Focus();
    }

    public override void DidShow() => Views.Attach(this);

    public override void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Overlays.Changed -= StandAside;
        Views.Closed(this);
        load++;
        EndWeb();
    }

    private void EndWeb()
    {
        var old = web;
        web = null;
        core = null;
        startScript = null;
        ready = false;
        if (old is null) return;
        holder.Children.Remove(old);
        try { old.Dispose(); }
        catch (Exception error) when (Expected(error)) { Log.Error("a page could not be closed", error); }
    }

    public override void ApplyTheme()
    {
        holder.Background = T.B(K.Bg);
        notice?.ApplyTheme();
        if (iconPath is not null) Icon = SvgIcon.Load(iconPath, T.Of(K.TabActiveFg));
        try
        {
            if (web is not null) web.DefaultBackgroundColor = Backdrop;
            if (Engine is { } view) view.Profile.PreferredColorScheme = Scheme;
        }
        catch (Exception error) when (Expected(error)) { }
        if (!ready) return;
        // A page without scripts cannot be told anything, so it is drawn again.
        if (scripts) Send("theme", WebviewTheme.Current); else ShowPage();
    }

    private static CoreWebView2PreferredColorScheme Scheme =>
        T.C.IsDark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;

    /// <summary>The pane's own colour, which shows until the page has drawn.</summary>
    private static System.Drawing.Color Backdrop
    {
        get
        {
            var color = T.Of(K.Bg);
            return System.Drawing.Color.FromArgb(255, color.R, color.G, color.B);
        }
    }

    // ----- From the extension -----

    public void SetTitle(string text)
    {
        if (label == text) return;
        label = text;
        Workspace.PaneChanged(this);
    }

    public void SetIcon(string? path)
    {
        iconPath = path;
        Icon = path is null ? null : SvgIcon.Load(path, T.Of(K.TabActiveFg));
        Workspace.PaneChanged(this);
    }

    public void SetOptions(bool allowScripts, IEnumerable<string> folders)
    {
        files.SetRoots(folders);
        var changed = allowScripts != scripts;
        scripts = allowScripts;
        if (changed && html is not null) ShowPage();
    }

    public void SetPage(string text, string from, string? state)
    {
        html = text;
        origin = from;
        savedState = state;
        ShowPage();
    }

    /// <summary>Hands the page a message, once it has loaded enough to listen.</summary>
    public void Post(string message)
    {
        if (ready) Send("receive", message); else waiting.Add(message);
    }

    /// <summary>The extension host stopped; the page has nobody to talk to.</summary>
    public void Detach()
    {
        Attached = false;
        ready = false;
        Reported = "";
        waiting = [];
        html = null;
        load++;
    }

    private async void ShowPage()
    {
        if (html is not { } text || disposed) return;
        HideNotice();
        var mine = ++load;
        ready = false;
        try
        {
            var view = await (core ??= MakeWeb());
            // Another page was asked for, or the pane closed, while the engine started.
            if (mine != load || disposed) return;
            if (startScript is { } old) view.RemoveScriptToExecuteOnDocumentCreated(old);
            startScript = null;
            var added = await view.AddScriptToExecuteOnDocumentCreatedAsync(WebviewBridge.Script(mine, savedState, WebviewTheme.Current));
            if (mine != load || disposed)
            {
                if (!disposed) view.RemoveScriptToExecuteOnDocumentCreated(added);
                return;
            }
            startScript = added;
            view.Settings.IsScriptEnabled = scripts;
            page = ($"{WebviewFiles.Scheme}://{origin}/page/{mine}", System.Text.Encoding.UTF8.GetBytes(text));
            var keyboard = holder.IsKeyboardFocused;
            view.Navigate(page.Address);
            if (keyboard) Focus();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            EndWeb();
            ShowNotice("Pages of extensions are drawn by Microsoft Edge WebView2, which this PC does not have. Install it, then open this again.",
                "Get WebView2…", () => Shell32.Open(WebviewEngine.Download));
        }
        catch (Exception error) when (Expected(error) || error is UnauthorizedAccessException or IOException)
        {
            if (mine != load || disposed) return;
            Log.Error("a page could not be shown", error);
            EndWeb();
            ShowNotice($"The page could not be shown: {error.Message}", "Try Again", ShowPage);
        }
    }

    // ----- The web view -----

    private async Task<CoreWebView2> MakeWeb()
    {
        // It is a window inside the app's, and leaves the edges free so that
        // the dividers beside it can still be taken hold of.
        var made = new WebView2 { DefaultBackgroundColor = Backdrop, Margin = new Thickness(3, 0, 3, 3), Visibility = Visibility.Hidden };
        web = made;
        holder.Children.Add(made);
        Arrange();
        // The engine starts once the view has a window, which it has when the pane is first on screen.
        await made.EnsureCoreWebView2Async(await WebviewEngine.Environment());
        var view = made.CoreWebView2;
        var settings = view.Settings;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        view.Profile.PreferredColorScheme = Scheme;
        view.AddWebResourceRequestedFilter(WebviewFiles.Scheme + "://*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        view.WebResourceRequested += Asked;
        view.WebMessageReceived += (_, e) => Heard(e.WebMessageAsJson);
        view.NavigationStarting += Leaving;
        view.DOMContentLoaded += (_, _) =>
        {
            Perf.SayOnce("a page of an extension's was shown");
            DressPlainPage(view);
        };
        view.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (e.IsUserInitiated) OpenOutside(e.Uri);
        };
        view.DownloadStarting += (_, e) => e.Cancel = true;
        view.PermissionRequested += (_, e) =>
        {
            // The extension itself may read the clipboard. Of the rest, only the
            // microphone is worth a question, which the web view then asks.
            if (e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead) e.State = CoreWebView2PermissionState.Allow;
            else if (e.PermissionKind != CoreWebView2PermissionKind.Microphone) e.State = CoreWebView2PermissionState.Deny;
        };
        view.ContextMenuRequested += MenuRequested;
        view.ProcessFailed += (_, e) =>
        {
            var kind = e.ProcessFailedKind;
            Ui.Post(() => Ended(kind));
        };
        // A click in the page is not one the app sees. The page taking the keyboard is.
        made.GotFocus += (_, _) =>
        {
            if (openMenu is { IsOpen: true } menu) menu.IsOpen = false;
            Ui.Ancestor<DockGroupView>(holder)?.NoteUse();
        };
        return view;
    }

    /// <summary>
    /// The script every page starts with does not run in one whose extension
    /// allows it none. What the app itself runs there does, once there is a
    /// document, and gives the page its colours all the same.
    /// </summary>
    private async void DressPlainPage(CoreWebView2 view)
    {
        if (scripts || disposed || page.Address.Length == 0) return;
        try { await view.ExecuteScriptAsync(WebviewBridge.Script(load, savedState, WebviewTheme.Current)); }
        catch (Exception error) when (Expected(error)) { }
    }

    private static string WithoutQuery(string address)
    {
        var end = address.IndexOfAny(['?', '#']);
        return end < 0 ? address : address[..end];
    }

    /// <summary>The pane shows the extension's page and nothing else. Links open in the browser.</summary>
    private void Leaving(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (WithoutQuery(e.Uri) == page.Address) return;
        e.Cancel = true;
        if (e.IsUserInitiated) OpenOutside(e.Uri);
    }

    private static void OpenOutside(string address)
    {
        // Only an address is handed to Windows to open: never a path, which could be a program.
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto")) return;
        // A scripted run says so, and leaves the browser alone.
        if (Environment.GetEnvironmentVariable("UTOPIA_RUN") is not null) Log.Info($"run: opens outside: {uri.AbsoluteUri}");
        else Shell32.Open(uri.AbsoluteUri);
    }

    /// <summary>Part of the engine ended by itself: show the page again as it last was, unless it keeps happening.</summary>
    private void Ended(CoreWebView2ProcessFailedKind kind)
    {
        if (disposed) return;
        if (kind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
        if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited) WebviewEngine.Forget();
        // The old view answers nothing from here on, not even to be given a page; a new one is made.
        EndWeb();
        Log.Info($"a page of an extension ended by itself: {kind}");
        ends.RemoveAll(time => DateTime.UtcNow - time > TimeSpan.FromMinutes(1));
        ends.Add(DateTime.UtcNow);
        if (ends.Count <= 3)
        {
            ShowPage();
            return;
        }
        ShowNotice("The page stopped working several times.", "Try Again", () =>
        {
            ends.Clear();
            ShowPage();
        });
    }

    // ----- What the page reads -----

    /// <summary>Serves the page and the files it may read.</summary>
    private void Asked(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (sender is not CoreWebView2 view) return;
        var address = e.Request.Uri;
        if (WithoutQuery(address) == page.Address)
        {
            e.Response = Answer(view, 200, "text/html; charset=utf-8", page.Data);
            return;
        }
        if (WebviewFiles.Named(address) is not { } file)
        {
            e.Response = Answer(view, 403, "text/plain", []);
            return;
        }
        var deferral = e.GetDeferral();
        Core.Background(() =>
        {
            var (status, data) = files.Read(file);
            Ui.Post(() =>
            {
                try
                {
                    if (!disposed) e.Response = Answer(view, status, WebviewFiles.TypeOf(file), data);
                    deferral.Complete();
                }
                // The page went away while its file was read.
                catch (Exception error) when (Expected(error)) { }
            });
        });
    }

    private static CoreWebView2WebResourceResponse Answer(CoreWebView2 view, int status, string type, byte[] data) =>
        view.Environment.CreateWebResourceResponse(new MemoryStream(data), status, status switch { 200 => "OK", 403 => "Forbidden", _ => "Not Found" },
            $"Content-Type: {type}\r\nContent-Length: {data.Length}\r\nCache-Control: no-cache\r\nX-Content-Type-Options: nosniff");

    // ----- Between the page and its extension -----

    private void Heard(string message)
    {
        if (JsonX.Parse(message) is not JsonObject said || said.Int("load") != load || disposed) return;
        switch (said.Str("kind"))
        {
            case "ready":
                ready = true;
                var held = waiting;
                waiting = [];
                foreach (var text in held) Post(text);
                break;
            case "message":
                Views.Send("webview.message", new JsonObject { ["id"] = Ref.Id, ["message"] = said.Str("body") ?? "null" });
                break;
            case "state":
                savedState = said.Str("body");
                Views.Send("webview.saveState", new JsonObject { ["id"] = Ref.Id, ["state"] = savedState ?? "null" });
                break;
        }
    }

    private void Send(string kind, JsonNode? body)
    {
        if (Engine is not { } view) return;
        try { view.PostWebMessageAsJson(new JsonObject { ["load"] = load, ["kind"] = kind, ["body"] = body }.ToJsonString()); }
        catch (Exception error) when (Expected(error))
        {
            Workspace.Intelligence.Log("Extensions", $"[webview] {error.Message}\n");
        }
    }

    /// <summary>Runs a script in the page and gives what it returns, as JSON, for checking a build.</summary>
    public async void Evaluate(string script, Action<string> completion)
    {
        if (Engine is not { } view)
        {
            completion("error: no page yet");
            return;
        }
        try
        {
            var ask = new JsonObject { ["expression"] = $"(async () => {{ {script} }})()", ["awaitPromise"] = true, ["returnByValue"] = true };
            var answer = JsonX.Parse(await view.CallDevToolsProtocolMethodAsync("Runtime.evaluate", ask.ToJsonString()));
            completion(answer.Obj("exceptionDetails") is { } wrong
                ? $"error: {wrong.Obj("exception").Str("description") ?? wrong.Str("text")}"
                : answer.Obj("result").Get("value")?.ToJsonString(Core.Json) ?? "null");
        }
        catch (Exception error) when (Expected(error)) { completion($"error: {error.Message}"); }
    }

    // ----- The page's menu -----

    private ContextMenu? openMenu;

    /// <summary>What a pane has a use for, of all that a browser would offer.</summary>
    private static readonly HashSet<string> Wanted =
        ["undo", "redo", "cut", "copy", "paste", "pasteAndMatchStyle", "selectAll", "copyLinkLocation", "copyImage", "copyImageLocation"];

    /// <summary>The page's own menu is drawn as every pane's is, with what extensions offer below.</summary>
    private void MenuRequested(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        if (Ui.Ancestor<DockGroupView>(holder) is not { } group) return;
        e.Handled = true;
        var deferral = e.GetDeferral();
        var menu = new ContextMenu();
        var line = false;
        foreach (var item in e.MenuItems)
        {
            if (item.Kind == CoreWebView2ContextMenuItemKind.Separator)
            {
                line = menu.Items.Count > 0;
                continue;
            }
            if (!Wanted.Contains(item.Name)) continue;
            if (line) menu.Items.Add(new Separator());
            line = false;
            var id = item.CommandId;
            menu.Items.Add(Make.Item(item.Label.Replace("&", ""), () => e.SelectedCommandId = id, item.ShortcutKeyDescription, item.IsEnabled));
        }
        if (menu.Items.Count > 0) group.AddExtensionItems(menu); else menu = group.MakeMenu();
        // An item runs just after its menu has closed, and the page is told once it has.
        menu.Closed += (_, _) => Ui.Idle(() =>
        {
            if (ReferenceEquals(openMenu, menu)) openMenu = null;
            try { deferral.Complete(); }
            catch (Exception error) when (Expected(error)) { }
        });
        openMenu = menu;
        Make.PopUpAtMouse(menu, holder);
    }

    // ----- Standing in for the page -----

    public void ShowNotice(string text, string button = "", Action? action = null)
    {
        HideNotice();
        notice = new StartPromptView(Title, text, button, action ?? (() => { }));
        holder.Children.Add(notice);
        Arrange();
    }

    private void HideNotice()
    {
        if (notice is null) return;
        holder.Children.Remove(notice);
        notice = null;
        Arrange();
    }

    /// <summary>A picture of the page, shown while the page itself stands aside.</summary>
    private readonly Image still = new() { Stretch = Stretch.Fill, Margin = new Thickness(3, 0, 3, 3), Visibility = Visibility.Hidden };
    private bool aside;

    /// <summary>
    /// The web view covers whatever the app draws where it is, so it shows
    /// only when nothing else has to be seen there.
    /// </summary>
    private void Arrange()
    {
        // A page that was not on show when the app began to draw over its panes waits until that is over.
        if (Overlays.Any && web is { Visibility: not Visibility.Visible }) aside = true;
        still.Visibility = aside && notice is null ? Visibility.Visible : Visibility.Hidden;
        if (web is not null) web.Visibility = aside || notice is not null ? Visibility.Hidden : Visibility.Visible;
    }

    /// <summary>The app began, or stopped, drawing over its panes: see <see cref="Overlays"/>.</summary>
    private async void StandAside()
    {
        if (!Overlays.Any)
        {
            if (!aside) return;
            aside = false;
            Arrange();
            still.Source = null;
            return;
        }
        if (aside || web is not { IsVisible: true } || Engine is not { } view) return;
        BitmapImage? picture = null;
        try
        {
            var stream = new MemoryStream();
            var taken = view.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            // What is to be seen over the page does not wait long for its picture.
            if (await Task.WhenAny(taken, Task.Delay(300)) == taken)
            {
                await taken;
                stream.Position = 0;
                picture = new BitmapImage();
                picture.BeginInit();
                picture.CacheOption = BitmapCacheOption.OnLoad;
                picture.StreamSource = stream;
                picture.EndInit();
                picture.Freeze();
            }
        }
        catch (Exception error) when (Expected(error) || error is NotSupportedException or IOException) { picture = null; }
        if (disposed || !Overlays.Any) return;
        still.Source = picture;
        aside = true;
        Arrange();
    }
}
