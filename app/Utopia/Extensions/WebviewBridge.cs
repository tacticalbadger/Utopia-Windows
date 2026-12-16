namespace Utopia;

/// <summary>
/// What every page starts with: <c>acquireVsCodeApi</c>, the theme's colours
/// as <c>--vscode-...</c> variables, and the styles VS Code gives a bare
/// page. It works through the DOM alone, so a page's content policy does not
/// stop it. It is the Mac's, but for how the two sides reach each other.
/// </summary>
internal static class WebviewBridge
{
    /// <summary>The script for one showing of a page: its number, what it saved before (as JSON), and the theme.</summary>
    public static string Script(int load, string? state, JsonObject theme) =>
        $"({Source})({load}, {Literal(state)}, {theme.ToJsonString()});";

    /// <summary>What a page saved, as it is written in a script. Anything that is not JSON is nothing.</summary>
    private static string Literal(string? state) => JsonX.Parse(state)?.ToJsonString() ?? "undefined";

    private const string Source = """
        (load, state, theme) => {
          // A frame inside the page is not the page.
          if (window !== window.top) return;
          const port = window.chrome.webview;
          const tell = (kind, body) => port.postMessage({ load, kind, body });
          const BYTES = '$utopia.bytes';
          const base64 = (buffer, at, length) => {
            const bytes = new Uint8Array(buffer, at, length);
            let text = '';
            for (let i = 0; i < bytes.length; i += 32768) text += String.fromCharCode.apply(null, bytes.subarray(i, i + 32768));
            return btoa(text);
          };
          const encode = (value) => JSON.stringify(value, function (name, converted) {
            const raw = this[name];
            if (raw instanceof ArrayBuffer) return { [BYTES]: base64(raw), type: 'ArrayBuffer' };
            if (ArrayBuffer.isView(raw)) return { [BYTES]: base64(raw.buffer, raw.byteOffset, raw.byteLength), type: raw.constructor.name };
            return converted;
          }) ?? 'null';
          const VIEWS = { Uint8Array, Int8Array, Uint8ClampedArray, Uint16Array, Int16Array, Uint32Array, Int32Array, Float32Array, Float64Array, BigInt64Array, BigUint64Array, DataView };
          const decode = (text) => JSON.parse(text, (name, value) => {
            if (!value || typeof value !== 'object' || typeof value[BYTES] !== 'string') return value;
            const { buffer } = Uint8Array.from(atob(value[BYTES]), (c) => c.charCodeAt(0));
            return VIEWS[value.type] ? new VIEWS[value.type](buffer) : buffer;
          });

          let acquired = false;
          window.acquireVsCodeApi = () => {
            if (acquired) throw new Error('An instance of the VS Code API has already been acquired');
            acquired = true;
            return Object.freeze({
              postMessage: (message) => tell('message', encode(message)),
              setState: (next) => { state = next; tell('state', JSON.stringify(next) ?? 'null'); return next; },
              getState: () => state ?? undefined,
            });
          };

          const dressBody = () => {
            const { body } = document;
            if (!body) return false;
            body.classList.remove('vscode-dark', 'vscode-light');
            body.classList.add(`vscode-${theme.kind}`);
            // On the body and not the document: there, the engine would paint a
            // dark of its own behind the page in place of the pane's colour.
            body.style.colorScheme = theme.kind;
            body.dataset.vscodeThemeKind = `vscode-${theme.kind}`;
            body.dataset.vscodeThemeName = theme.name;
            body.dataset.vscodeThemeId = theme.id;
            return true;
          };
          const dress = (next) => {
            theme = next;
            // This runs before the document has any element at all.
            if (!document.documentElement) return false;
            for (const [name, value] of Object.entries(theme.variables)) document.documentElement.style.setProperty(name, value);
            return dressBody();
          };
          if (!dress(theme)) {
            const observer = new MutationObserver(() => { if (dress(theme)) observer.disconnect(); });
            observer.observe(document, { childList: true, subtree: true });
          }
          const sheet = new CSSStyleSheet();
          sheet.replaceSync(`@layer {
            body { margin: 0; padding: 0 20px; color: var(--vscode-foreground); background: transparent;
                   font-family: var(--vscode-font-family); font-size: var(--vscode-font-size); font-weight: var(--vscode-font-weight); overscroll-behavior: none; }
            img, video { max-width: 100%; max-height: 100%; }
            a, a code { color: var(--vscode-textLink-foreground); }
            a:hover { color: var(--vscode-textLink-activeForeground); }
            a:focus, input:focus, select:focus, textarea:focus { outline: 1px solid -webkit-focus-ring-color; outline-offset: -1px; }
            code { font-family: var(--vscode-editor-font-family); color: var(--vscode-textPreformat-foreground); background: var(--vscode-textPreformat-background); padding: 1px 3px; border-radius: 4px; }
            pre code { padding: 0; }
            blockquote { background: var(--vscode-textBlockQuote-background); border-color: var(--vscode-textBlockQuote-border); }
            ::-webkit-scrollbar { width: 10px; height: 10px; }
            ::-webkit-scrollbar-thumb { background: var(--vscode-scrollbarSlider-background); }
            ::-webkit-scrollbar-thumb:hover { background: var(--vscode-scrollbarSlider-hoverBackground); }
            ::-webkit-scrollbar-corner { background: transparent; }
          }`);
          document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];

          port.addEventListener('message', ({ data }) => {
            if (!data || data.load !== load) return;
            if (data.kind === 'theme') dress(data.body);
            else window.dispatchEvent(new MessageEvent('message', { data: decode(data.body), origin: location.origin }));
          });
          if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', () => tell('ready'));
          else tell('ready');
        }
        """;
}
