// An extension that only draws: a page in a tab, a page in a side bar, and a
// diff between documents of its own. tools/e2e/test-panes.ps1 opens each of them.
const fs = require('fs');
const path = require('path');
const vscode = require('vscode');

const out = vscode.window.createOutputChannel('Fixture');
const note = (text) => out.appendLine(text);
let panel;
let goodbye;
let flooded = 0;
// A real picture that is in none of the folders the page may read.
let outside;

function page(webview, uri, name) {
  const file = (f) => webview.asWebviewUri(vscode.Uri.joinPath(uri, f));
  const nonce = 'abc123';
  return `<!DOCTYPE html><html><head>
    <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${webview.cspSource}; img-src ${webview.cspSource}; script-src 'nonce-${nonce}'">
    <link rel="stylesheet" href="${file('page.css')}"></head>
    <body><h1>${name}</h1><p id="said"></p><img id="picture" width="40" src="${file('page.svg')}">
    <img id="outside" src="${webview.asWebviewUri(outside)}">
    <a id="link" href="https://example.com/">a link</a>
    <script type="module" nonce="${nonce}" src="${file('page.js')}"></script></body></html>`;
}

function listen(webview, name) {
  webview.onDidReceiveMessage((m) => {
    // The page's answers to a flood are counted, not written down one by one.
    if (m.type === 'flooded') { flooded += 1; if (m.last) note(`flood answered ${flooded} of ${m.of}, state kept ${m.kept}`); return; }
    const bytes = m.bytes instanceof Uint8Array ? `bytes ${[...m.bytes].join(',')}` : 'no bytes';
    note(`${name} ${m.type} ${m.opened || m.text || ''} ${bytes}`);
  });
  // Sent before the page has loaded: it must wait for the page, not be lost.
  webview.postMessage({ text: `welcome to ${name}`, bytes: new Uint8Array([9, 8]) }).then((ok) => note(`${name} posted ${ok}`));
}

function fill(p, uri, name) {
  panel = p;
  p.title = 'Fixture, Renamed';
  p.iconPath = vscode.Uri.joinPath(uri, 'page.svg');
  p.webview.options = { enableScripts: true, localResourceRoots: [uri] };
  p.webview.html = page(p.webview, uri, name);
  listen(p.webview, name);
  p.onDidDispose(() => { note(`${name} disposed`); panel = undefined; });
  p.onDidChangeViewState(() => note(`${name} visible=${p.visible} active=${p.active}`));
}

exports.activate = (context) => {
  const uri = context.extensionUri;
  goodbye = path.join(context.globalStorageUri.fsPath, 'goodbye');
  outside = vscode.Uri.joinPath(context.globalStorageUri, 'outside.svg');
  // Two workspaces may start this at once.
  if (!fs.existsSync(outside.fsPath)) fs.copyFileSync(path.join(context.extensionPath, 'page.svg'), outside.fsPath);
  const texts = { 'fixture-old': 'one\ntwo\nthree\n', 'fixture-new': 'one\nTWO\nthree\n' };
  for (const [scheme, text] of Object.entries(texts)) {
    context.subscriptions.push(vscode.workspace.registerTextDocumentContentProvider(scheme, { provideTextDocumentContent: () => text }));
  }
  const diffTab = () => vscode.window.tabGroups.all.flatMap((g) => g.tabs).find((t) => t.input instanceof vscode.TabInputTextDiff);
  context.subscriptions.push(
    { dispose: () => fs.writeFileSync(`${goodbye}-all`, '') },
    // As extensions do, it closes its own page on the way out. That is not the user closing it.
    { dispose: () => panel && panel.dispose() },
    vscode.commands.registerCommand('fixture.open', () => {
      if (panel) { panel.reveal(); return; }
      const p = vscode.window.createWebviewPanel('fixturePanel', 'Fixture', vscode.ViewColumn.Active, { enableScripts: true, localResourceRoots: [uri] });
      fill(p, uri, 'panel');
    }),
    vscode.commands.registerCommand('fixture.diff', async () => {
      await vscode.commands.executeCommand('vscode.diff', vscode.Uri.parse('fixture-old:/a.txt'), vscode.Uri.parse('fixture-new:/a.txt'), 'a.txt (proposed)');
      await vscode.commands.executeCommand('setContext', 'fixture.diffOpen', true);
      note(`diff open=${!!diffTab()}`);
    }),
    vscode.commands.registerCommand('fixture.closeDiff', async () => note(`diff closed=${await vscode.window.tabGroups.close(diffTab())} left=${!!diffTab()}`)),
    vscode.commands.registerCommand('fixture.hidden', () => {}),
    // What a chat does while an answer arrives: the page is sent the whole of a
    // long conversation again and again, a few times a second for a while,
    // and keeps its state each time; and a channel is written to line by line.
    // "fixture.flood" takes how many messages, how many characters in each,
    // and how many lines of output.
    vscode.commands.registerCommand('fixture.flood', async (count = 120, size = 400000, lines = 4000) => {
      if (!panel) { note('flood: no page is open'); return; }
      flooded = 0;
      const words = 'what was said, and what was answered. ';
      const body = words.repeat(Math.ceil(size / words.length)).slice(0, size);
      note(`flood begins: ${count} messages of ${size} characters, ${lines} lines`);
      for (let i = 0; i < lines; i++) out.appendLine(`flood line ${i}: a line such as a language server writes when it is asked to say everything`);
      for (let i = 0; i < count; i++) {
        panel.webview.postMessage({ type: 'flood', number: i, of: count, last: i === count - 1, body });
        await new Promise((resolve) => setTimeout(resolve, 8));
      }
      note('flood sent');
    }),
    // What a language server does when it has read a whole workspace: problems
    // reported for many files one after another, and a line in the status bar
    // that changes as it goes. "fixture.problems" takes how many files, how
    // many problems in each, and how many times over.
    vscode.commands.registerCommand('fixture.problems', async (files = 600, each = 5, rounds = 3) => {
      const found = vscode.languages.createDiagnosticCollection('fixture');
      const status = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 1);
      status.show();
      const folder = vscode.workspace.workspaceFolders[0].uri;
      note(`problems begin: ${files} files, ${each} in each, ${rounds} times`);
      for (let round = 0; round < rounds; round++) {
        for (let i = 0; i < files; i++) {
          const list = [];
          for (let j = 0; j < each; j++) {
            list.push(new vscode.Diagnostic(new vscode.Range(j, 0, j, 5), `problem ${j} of round ${round} in file ${i}`, j % 2 ? vscode.DiagnosticSeverity.Warning : vscode.DiagnosticSeverity.Error));
          }
          found.set(vscode.Uri.joinPath(folder, `made-up/file${i}.py`), list);
          if (i % 10 === 0) status.text = `Checking ${i} of ${files}`;
        }
        await new Promise((resolve) => setTimeout(resolve, 50));
      }
      found.clear();
      status.dispose();
      note('problems done');
    }),
    vscode.window.registerWebviewPanelSerializer('fixturePanel', {
      async deserializeWebviewPanel(p, state) { note(`panel restored opened=${state && state.opened}`); fill(p, uri, 'panel'); },
    }),
    vscode.window.registerWebviewViewProvider('fixtureView', {
      resolveWebviewView(view) {
        view.webview.options = { enableScripts: true };
        view.webview.html = page(view.webview, uri, 'view');
        listen(view.webview, 'view');
        view.onDidDispose(() => note('view disposed'));
      },
    }),
    vscode.window.tabGroups.onDidChangeTabs(({ closed }) => { for (const t of closed) note(`tab closed: ${t.label}`); }),
  );
  note(`theme ${vscode.window.activeColorTheme.kind}`);
  note(`tabs at the start: ${vscode.window.tabGroups.all.flatMap((g) => g.tabs).map((t) => `${t.label} (${t.input && t.input.viewType})`).join(', ')}`);
};

// Takes a moment, as an extension with programs of its own to end would, or
// never finishes when the setting fixture.stuck says so.
exports.deactivate = () => new Promise((resolve) => {
  if (!vscode.workspace.getConfiguration('fixture').get('stuck')) setTimeout(() => { fs.writeFileSync(goodbye, ''); resolve(); }, 200);
});
