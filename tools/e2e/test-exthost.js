#!/usr/bin/env node
// Checks the extension host without the app: this program plays Utopia's part
// on the host's stdin and stdout, with the extension in tools/e2e/fixtures.
//
//   node tools/e2e/test-exthost.js
//
// Where there is no Node.js, VS Code's own copy does: set ELECTRON_RUN_AS_NODE=1
// and run Code.exe in place of node.
'use strict';

const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

const root = path.join(__dirname, '../..');
const when = require(path.join(root, 'Resources/exthost/when.js'));
const { encode, decode } = require(path.join(root, 'Resources/exthost/views.js'));
const { Uri } = require(path.join(root, 'Resources/exthost/types.js')).classes;
let failed = 0; let count = 0;
function check(what, ok, got) {
  count += 1;
  if (!ok) failed += 1;
  console.log(`  ${ok ? 'ok   ' : 'FAIL '} ${what}${ok || got === undefined ? '' : ` — got ${JSON.stringify(got)}`}`);
}

console.log('conditions');
const context = { a: true, b: false, scheme: 'file', n: 5, list: ['x', 'y'], map: { k: 1 }, 'config.c.t': false, id: 'claudePanel', 'c-v.look': true, words: ' resume open ' };
for (const [clause, expected] of [
  ['a', true], ['!a', false], ['missing', false], ['!missing', true], ['true', true], ['false', false], [undefined, true],
  ['!config.c.t && !b', true], ['b || a && scheme == file', true], ['(b || a) && scheme != file', false], ['!(a && b)', true],
  ["scheme == 'file'", true], ['a == true', true], ['missing == false', true], ['missing == x', false], ['n > 4 && n <= 5', true], ['n < 5', false],
  ["'x' in list", true], ["'z' in list", false], ["'z' not in list", true], ["'k' in map", true], ['c-v.look', true],
  ['id =~ /^claude(Panel|View)$/ && a', true], ['words =~ / resume /', true], ['id =~ /PANEL/i', true], ['missing =~ /[#"/]/', false],
]) check(String(clause), when(clause, (k) => context[k], (e) => console.log(`        ${e.message}`)) === expected);
let reports = 0;
for (let i = 0; i < 2; i += 1) when('a && (b', () => true, () => { reports += 1; });
check('a clause that cannot be read is reported once', reports === 1, reports);
check('and does not hold', when('a && (b', () => true) === false);

console.log('messages');
const back = decode(encode({ bytes: new Uint8Array([1, 2, 255]), floats: new Float32Array([1.5]), node: Buffer.from('hi'), raw: new ArrayBuffer(2), text: 'é' }));
check('buffers survive the trip', back.bytes instanceof Uint8Array && back.bytes[2] === 255 && back.floats[0] === 1.5 && back.node.length === 2 && back.raw.byteLength === 2);
check('text survives the trip', back.text === 'é');
check('undefined is sent as null', decode(encode(undefined)) === null);

// ------------------------------------------------------------------ the host

const work = fs.mkdtempSync(path.join(os.tmpdir(), 'utopia-exthost-'));
const fixture = path.join(__dirname, 'fixtures/webview-extension');
/// A path as it is written in an address.
const encoded = (file) => Uri.file(file).toString().slice('file://'.length);

/// Writes an extension into the work folder and gives where it is.
function extension(name, contributes, activationEvents, code) {
  const folder = path.join(work, 'extensions', name);
  fs.mkdirSync(folder, { recursive: true });
  fs.writeFileSync(path.join(folder, 'package.json'), JSON.stringify({ name, publisher: 'utopia-checks', version: '1.0.0', main: './main.js', activationEvents, contributes }));
  fs.writeFileSync(path.join(folder, 'main.js'), `const vscode = require('vscode'); const fs = require('fs'); const out = vscode.window.createOutputChannel('Fixture');\n${code}`);
  return folder;
}

function startHost(webviews, tabs, configuration = {}, extensions = [fixture]) {
  const child = spawn(process.execPath, [path.join(root, 'Resources/exthost/host.js')], { stdio: ['pipe', 'pipe', 'pipe'] });
  const log = []; const pending = new Map(); const replies = {};
  let inbox = Buffer.alloc(0); let next = 1;
  const send = (m) => { const body = Buffer.from(JSON.stringify({ jsonrpc: '2.0', ...m })); child.stdin.write(`Content-Length: ${body.length}\r\n\r\n`); child.stdin.write(body); };
  child.stderr.on('data', (d) => { if (process.env.VERBOSE) process.stderr.write(d); });
  child.stdout.on('data', (chunk) => {
    inbox = Buffer.concat([inbox, chunk]);
    for (;;) {
      const end = inbox.indexOf('\r\n\r\n');
      if (end < 0) return;
      const length = Number(/(\d+)/.exec(inbox.slice(0, end).toString())[1]);
      if (inbox.length < end + 4 + length) return;
      const m = JSON.parse(inbox.slice(end + 4, end + 4 + length).toString());
      inbox = inbox.slice(end + 4 + length);
      if (!m.method) { const p = pending.get(m.id); pending.delete(m.id); if (!p) continue; if (m.error) p.reject(new Error(m.error.message)); else p.resolve(m.result); continue; }
      log.push({ method: m.method, ...m.params });
      if (m.id) send({ id: m.id, result: replies[m.method] ? replies[m.method](m.params) : true });
    }
  });
  const host = {
    log, replies, send: (method, params) => send({ method, params }),
    ask: (method, params) => new Promise((resolve, reject) => { const id = next++; pending.set(id, { resolve, reject }); send({ id, method, params }); }),
    all: (method) => log.filter((m) => m.method === method),
    async until(what, test) {
      const limit = Date.now() + 5000;
      while (Date.now() < limit) { const found = log.filter(test).pop(); if (found) { check(what, true); return found; } await new Promise((r) => setTimeout(r, 20)); }
      check(what, false);
      return {};
    },
    said: (text) => host.until(`the extension notes “${text}”`, (m) => m.method === 'output.append' && m.channel === 'Fixture' && m.text.includes(text)),
    vanish: () => new Promise((resolve) => { child.on('exit', resolve); child.stdin.end(); child.stdout.destroy(); child.stderr.destroy(); }),
    stop: () => new Promise((resolve) => { child.on('exit', resolve); send({ id: next++, method: 'shutdown' }); }),
  };
  host.ready = host.ask('initialize', {
    folders: [{ path: work, name: 'work' }], configuration, extensions: extensions.map((e) => ({ path: e })), themeKind: 1, webviews, tabs,
    env: { globalStorage: path.join(work, 'global'), workspaceStorage: path.join(work, 'workspace'), logs: path.join(work, 'logs'), machineId: 'm', appRoot: '' },
  });
  return host;
}

(async () => {
  console.log('menu');
  let host = startHost([]);
  await host.ready;
  await host.said('theme 1');
  let menu = (await host.until('the menu arrives', (m) => m.method === 'extensions.menu')).extensions[0];
  check('it offers the command from the editor title', menu.openers.length === 1 && menu.openers[0].id === 'fixture.open', menu.openers);
  check('it offers the web view, not the tree or the one switched off', menu.views.length === 1 && menu.views[0].title === 'Fixture: Side View', menu.views);
  check('it leaves out what is hidden or not enabled', menu.commands.map((c) => c.id).join() === 'fixture.open,fixture.diff', menu.commands);

  console.log('panel');
  await host.ask('command.execute', { command: 'fixture.open' });
  const made = await host.until('a panel is created', (m) => m.method === 'webview.create');
  const html = await host.until('its page is sent', (m) => m.method === 'webview.html' && m.id === made.id);
  check('files are named under the page’s own origin', html.html.includes(`utopia-webview://utopia-checks.webview-fixture/file${encoded(fixture)}/page.js`), html.html);
  check('its folder is the only one it may read', html.origin === 'utopia-checks.webview-fixture' && made.roots.join() === Uri.file(fixture).fsPath, made.roots);
  await host.said('panel posted true');
  host.send('webview.message', { id: made.id, message: encode({ type: 'hello', opened: 1, bytes: new Uint8Array([1, 2, 255]) }) });
  await host.said('panel hello 1 bytes 1,2,255');
  host.send('webview.state', { id: made.id, visible: true, active: false, column: 1 });
  await host.said('panel visible=true active=false');
  host.send('webview.saveState', { id: made.id, state: '{"opened":4}' });

  console.log('view');
  await host.ask('webview.attach', { id: 'fixtureView', view: 'fixtureView' });
  await host.until('its page is sent', (m) => m.method === 'webview.html' && m.id === 'fixtureView');
  host.send('webview.disposed', { id: 'fixtureView' });
  await host.said('view disposed');
  check('a view nobody provides is reported gone', (await host.ask('webview.attach', { id: 'nothing', view: 'nothing' })).gone === true);
  await host.ask('command.execute', { command: 'fixtureView.focus' });
  check('“view.focus” shows the view', host.all('view.show').some((m) => m.id === 'fixtureView'));

  console.log('diff');
  let shown;
  host.replies['diff.show'] = (p) => {
    shown = p;
    host.send('tabs.update', { groups: [{ active: true, tabs: [{ kind: 'webview', id: made.id, label: 'Fixture', active: false }, { kind: 'extensionDiff', id: p.id, label: p.title, active: true }] }] });
    return true;
  };
  host.replies['tabs.close'] = () => { host.send('tabs.update', { groups: [{ active: true, tabs: [{ kind: 'webview', id: made.id, label: 'Fixture', active: true }] }] }); return true; };
  await host.ask('command.execute', { command: 'fixture.diff' });
  check('both texts come from the extension’s documents', shown && shown.before === 'one\ntwo\nthree\n' && shown.after === 'one\nTWO\nthree\n', shown);
  await host.said('diff open=true');
  menu = (await host.until('the menu follows the diff', (m) => m.method === 'extensions.menu' && m.extensions[0].openers.length === 2)).extensions[0];
  check('and offers what is for this diff', menu.openers && menu.openers[1].id === 'fixture.closeDiff');
  await host.ask('command.execute', { command: 'fixture.closeDiff' });
  await host.said('tab closed: a.txt (proposed)');
  await host.said('diff closed=true left=false');
  const refused = await host.ask('command.execute', { command: '_workbench.diff' }).then(() => false, () => true);
  check('a private command of VS Code’s is refused, not swallowed', refused);
  await host.stop();

  console.log('restart');
  // Until its page is shown, a tab knows only what kind of thing it is.
  host = startHost([made.id, 'fixtureView'], [{ active: true, tabs: [{ kind: 'webview', id: made.id, label: 'Extension', active: false }] }]);
  await host.ready;
  await host.said('tabs at the start: Fixture, Renamed (mainThreadWebview-fixturePanel)');
  await host.until('a tab has its name before its page is shown', (m) => m.method === 'webview.title' && m.id === made.id && m.title === 'Fixture, Renamed');
  await host.until('and its icon', (m) => m.method === 'webview.icon' && m.id === made.id && m.path === Uri.file(path.join(fixture, 'page.svg')).fsPath);
  await host.until('and so has a side view', (m) => m.method === 'webview.title' && m.id === 'fixtureView' && m.title === 'Side View');
  await host.ask('webview.attach', { id: made.id });
  await host.said('panel restored opened=4');
  const again = await host.until('the page is sent again', (m) => m.method === 'webview.html' && m.id === made.id);
  check('with what it had saved', again.state === '{"opened":4}', again.state);
  host.send('webview.saveState', { id: made.id, state: '{"opened":5}' });
  const goodbye = path.join(work, 'global/utopia-checks.webview-fixture/goodbye');
  fs.rmSync(goodbye, { force: true });
  const from = Date.now();
  await host.vanish();
  check('when Utopia goes without a word, extensions still end properly', fs.existsSync(goodbye));
  check('and the host goes soon after', Date.now() - from < 3000, Date.now() - from);
  host = startHost([made.id]);
  await host.ready;
  await host.ask('webview.attach', { id: made.id });
  await host.said('panel restored opened=5');
  host.send('webview.disposed', { id: made.id });
  await host.said('panel disposed');
  await host.stop();
  host = startHost([made.id]);
  await host.ready;
  check('a panel the user closed does not come back', (await host.ask('webview.attach', { id: made.id })).gone === true);
  await host.stop();

  host = startHost([], [], { fixture: { stuck: true } });
  await host.ready;
  await host.said('theme 1');
  fs.rmSync(`${goodbye}-all`, { force: true });
  const stuck = Date.now();
  await host.vanish();
  check('one that never finishes still has its things cleared away', fs.existsSync(`${goodbye}-all`));
  check('and does not keep the host from ending', Date.now() - stuck < 5000, Date.now() - stuck);

  console.log('extensions that take their time');
  // It asks for nothing when VS Code would start it, as most have since views do that by themselves.
  const late = extension('late', { views: { late: [{ type: 'webview', id: 'lateView', name: 'Late' }] } }, [], `
    exports.activate = async (context) => {
      await new Promise((r) => setTimeout(r, 400));
      context.subscriptions.push(vscode.window.registerWebviewViewProvider('lateView', { resolveWebviewView(view) { view.webview.html = 'late page'; } }));
    };`);
  const never = extension('never', {}, ['onStartupFinished'], 'exports.activate = () => new Promise(() => {});');
  host = startHost([], [], {}, [late, never]);
  await host.ready;
  const closedEarly = host.ask('webview.attach', { id: 'lateView', view: 'lateView' });
  host.send('webview.disposed', { id: 'lateView' });
  check('a view closed before its extension has started is let go', (await closedEarly).gone === undefined && host.all('webview.html').length === 0);
  await host.ask('webview.attach', { id: 'lateView', view: 'lateView' });
  check('showing a view starts its extension, whatever another one is doing', host.all('webview.html').some((m) => m.html === 'late page'), host.all('webview.html'));
  await host.stop();

  console.log('what is shown is how things are now');
  const told = path.join(work, 'told.txt');
  const now = extension('now', { commands: [] }, ['onStartupFinished'], `
    exports.activate = (context) => {
      let proposed = 'first'; const memory = new Map();
      const { fs: files } = vscode.workspace;
      vscode.workspace.registerTextDocumentContentProvider('now', { provideTextDocumentContent: () => proposed });
      vscode.workspace.registerFileSystemProvider('memory', { readFile: (uri) => memory.get(uri.path), writeFile: (uri, data) => { memory.set(uri.path, data); }, delete: (uri) => { memory.delete(uri.path); } });
      vscode.commands.registerCommand('now.diff', (file, text) => { proposed = text; return vscode.commands.executeCommand('vscode.diff', vscode.Uri.file(file), vscode.Uri.parse('now:/told.txt'), 'told'); });
      vscode.commands.registerCommand('now.copy', async (file) => {
        const held = vscode.Uri.parse('memory:/held.txt');
        await files.copy(vscode.Uri.file(file), held);
        await files.copy(held, vscode.Uri.file(file + '.back'));
        await files.rename(held, vscode.Uri.file(file + '.moved'));
        return memory.size;
      });
      vscode.commands.registerCommand('now.icon', () => {
        const panel = vscode.window.createWebviewPanel('now', 'Now', vscode.ViewColumn.Active, {});
        panel.iconPath = { light: vscode.Uri.file('/light.svg'), dark: vscode.Uri.file('/dark.svg') };
      });
    };`);
  host = startHost([], [], {}, [now]);
  await host.ready;
  host.replies['workspace.openDocument'] = () => ({ text: fs.readFileSync(told, 'utf8'), languageId: 'plaintext', version: 1 });
  let compared;
  host.replies['diff.show'] = (p) => { if (p.open) compared = `${p.before} / ${p.after}`; return true; };
  fs.writeFileSync(told, 'old');
  await host.ask('command.execute', { command: 'now.diff', arguments: [told, 'first'] });
  check('a diff has both texts', compared === 'old / first', compared);
  fs.writeFileSync(told, 'newer');
  await host.ask('command.execute', { command: 'now.diff', arguments: [told, 'second'] });
  check('asked for again, it has them as they are by then', compared === 'newer / second', compared);
  const left = await host.ask('command.execute', { command: 'now.copy', arguments: [told] });
  check('files are copied and moved between an extension’s own file system and the disk',
    left === 0 && fs.readFileSync(`${told}.back`, 'utf8') === 'newer' && fs.readFileSync(`${told}.moved`, 'utf8') === 'newer', left);
  await host.ask('command.execute', { command: 'now.icon' });
  await host.until('a page’s icon is the one for a light theme', (m) => m.method === 'webview.icon' && /light\.svg$/.test(m.path));
  host.send('theme.changed', { kind: 2 });
  await host.until('and follows the theme', (m) => m.method === 'webview.icon' && /dark\.svg$/.test(m.path));
  await host.stop();

  fs.rmSync(work, { recursive: true, force: true });
  console.log(failed ? `\n${failed} of ${count} checks failed` : `\nAll ${count} checks passed`);
  process.exit(failed ? 1 : 0);
})().catch((e) => { console.error(e); process.exit(1); });
