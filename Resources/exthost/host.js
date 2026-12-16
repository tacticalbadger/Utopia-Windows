// Utopia's extension host. It runs VS Code extensions in this Node process
// and gives them a `vscode` module that talks to Utopia over stdin/stdout
// (JSON-RPC with Content-Length framing, as language servers use).
//
// It covers what language, linter and formatter extensions need (documents,
// configuration, commands, diagnostics, the language-feature providers, output
// channels, messages, status-bar items, debug-adapter registration) and, in
// views.js, the web pages an extension draws and the diffs it shows. Tree
// views, custom editors and notebooks are accepted and ignored, so an
// extension that also has those still loads.
'use strict';

const fs = require('fs');
const path = require('path');
const util = require('util');
const Module = require('module');
const crypto = require('crypto');
const { classes, enums, lsp } = require('./types');
const createViews = require('./views');

const {
  Disposable, EventEmitter, CancellationTokenSource, Uri, Position, Range, Selection, Location, WorkspaceEdit, TextEdit,
  MarkdownString, CodeActionKind, FileSystemError, RelativePattern, Diagnostic,
} = classes;

// ------------------------------------------------------------------ wire

// Extensions print to stdout freely; the protocol must not be mixed with that.
const rawWrite = process.stdout.write.bind(process.stdout);
process.stdout.write = (chunk, encoding, callback) => process.stderr.write(chunk, encoding, callback);
for (const name of ['log', 'info', 'debug', 'warn', 'error', 'trace']) {
  console[name] = (...args) => process.stderr.write(util.format(...args) + '\n');
}

function send(message) {
  const body = Buffer.from(JSON.stringify(message), 'utf8');
  rawWrite(`Content-Length: ${body.length}\r\n\r\n`);
  rawWrite(body);
}

let nextRequest = 1;
const pending = new Map();
const handlers = Object.create(null);

function request(method, params) {
  return new Promise((resolve, reject) => {
    const id = nextRequest++;
    pending.set(id, { resolve, reject });
    send({ jsonrpc: '2.0', id, method, params });
  });
}
function notify(method, params) { send({ jsonrpc: '2.0', method, params }); }
function log(text) { process.stderr.write(text.endsWith('\n') ? text : text + '\n'); }

function receive(message) {
  if (message.method) {
    const handler = handlers[message.method];
    const hasId = message.id !== undefined && message.id !== null;
    if (!handler) {
      if (hasId) send({ jsonrpc: '2.0', id: message.id, error: { code: -32601, message: `${message.method} is not supported` } });
      return;
    }
    Promise.resolve()
      .then(() => handler(message.params || {}))
      .then((result) => { if (hasId) send({ jsonrpc: '2.0', id: message.id, result: result === undefined ? null : result }); })
      .catch((error) => {
        log(`[${message.method}] ${error && error.stack || error}`);
        if (hasId) send({ jsonrpc: '2.0', id: message.id, error: { code: -32000, message: String(error && error.message || error) } });
      });
  } else if (pending.has(message.id)) {
    const { resolve, reject } = pending.get(message.id);
    pending.delete(message.id);
    if (message.error) reject(new Error(message.error.message || 'The request failed')); else resolve(message.result === null ? undefined : message.result);
  }
}

let inbox = Buffer.alloc(0);
process.stdin.on('data', (chunk) => {
  inbox = inbox.length ? Buffer.concat([inbox, chunk]) : chunk;
  for (;;) {
    const headerEnd = inbox.indexOf('\r\n\r\n');
    if (headerEnd < 0) return;
    const match = /content-length:\s*(\d+)/i.exec(inbox.slice(0, headerEnd).toString('ascii'));
    const length = match ? Number(match[1]) : 0;
    if (inbox.length < headerEnd + 4 + length) return;
    const body = inbox.slice(headerEnd + 4, headerEnd + 4 + length).toString('utf8');
    inbox = inbox.slice(headerEnd + 4 + length);
    try { receive(JSON.parse(body)); } catch (e) { log(`[wire] ${e && e.stack || e}`); }
  }
});
// Utopia has quit, and its ends of the pipes are closed. Extensions still get a
// moment to end their programs and remove what they left about.
process.stdin.on('end', () => {
  setTimeout(() => process.exit(0), PATIENCE + 1000);
  handlers.shutdown();
});
for (const stream of [process.stdout, process.stderr]) stream.on('error', () => {});
process.on('uncaughtException', (e) => log(`[uncaught] ${e && e.stack || e}`));
process.on('unhandledRejection', (e) => log(`[unhandled rejection] ${e && e.stack || e}`));

// ----------------------------------------------------------------- state

const state = {
  folders: [],            // [{ uri: Uri, name, index }]
  config: {},             // the user's and workspace's settings, nested
  defaults: {},           // defaults from extensions' manifests, nested
  env: {},
  extensions: new Map(),  // id → extension record
  documents: new Map(),   // uri string → TextDocument
  editors: new Map(),     // uri string → TextEditor
  activeEditor: undefined,
  commands: new Map(),    // id → { fn, thisArg }
  context: new Map(),     // setContext keys
  providers: Object.create(null),
  collections: new Set(),
  watchers: new Set(),
  debugProviders: [],     // { type, provider }
  debugFactories: [],     // { type, factory }
  debugSessions: new Map(),
  terminals: new Map(),
  fileSystems: new Map(),       // scheme → an extension's file system
  contentProviders: new Map(),  // scheme → an extension's source of documents
  themeKind: 2,
  handles: new Map(),     // things (commands, items) that cannot cross the wire
};
let nextHandle = 1;
const missingNoted = new Set();
const noopEvent = () => new Disposable(() => {});
const key = (uri) => (typeof uri === 'string' ? Uri.parse(uri) : uri).toString();

function keep(value) {
  const handle = nextHandle++;
  state.handles.set(handle, value);
  // Old handles are dropped so the table cannot grow without bound.
  if (state.handles.size > 20000) { for (const h of state.handles.keys()) { state.handles.delete(h); if (state.handles.size <= 10000) break; } }
  return handle;
}

const emitters = {};
for (const name of [
  'didOpenTextDocument', 'didCloseTextDocument', 'didChangeTextDocument', 'didSaveTextDocument', 'willSaveTextDocument',
  'didChangeConfiguration', 'didChangeWorkspaceFolders', 'didChangeActiveTextEditor', 'didChangeVisibleTextEditors',
  'didChangeTextEditorSelection', 'didChangeTextEditorVisibleRanges', 'didChangeDiagnostics', 'didChangeExtensions',
  'didStartDebugSession', 'didTerminateDebugSession', 'didChangeActiveDebugSession', 'didReceiveDebugSessionCustomEvent',
  'didOpenTerminal', 'didCloseTerminal', 'didChangeWindowState', 'didCreateFiles', 'didDeleteFiles', 'didRenameFiles', 'didChangeActiveColorTheme',
]) emitters[name] = new EventEmitter();

/// What extensions show for themselves, and the menu that opens it.
const views = createViews({
  state, handlers, emitters, notify, request, log,
  localize: (ext, text) => localize(ext, text),
  activateByEvent: (event) => activateByEvent(event),
  openTextDocument: (uri) => api.workspace.openTextDocument(uri),
  currentText: (uri) => currentText(uri),
  setting: (name) => dig(merge(state.defaults, state.config), name),
  /// Settles once an extension that is starting has started. Nobody waits for another's.
  started: async (id) => { const ext = state.extensions.get(id); if (ext) await ext.activating; },
});

// ----------------------------------------------------------------- globs

function globToRegExp(glob) {
  let re = '';
  let group = 0;
  for (let i = 0; i < glob.length;) {
    const c = glob[i];
    if (c === '*') {
      if (glob[i + 1] === '*') {
        if (glob[i + 2] === '/') { re += '(?:.*/)?'; i += 3; } else { re += '.*'; i += 2; }
      } else { re += '[^/]*'; i += 1; }
    } else if (c === '?') { re += '[^/]'; i += 1;
    } else if (c === '{') { group += 1; re += '(?:'; i += 1;
    } else if (c === '}' && group) { group -= 1; re += ')'; i += 1;
    } else if (c === ',' && group) { re += '|'; i += 1;
    } else if (c === '[' && glob.indexOf(']', i) > i) {
      const end = glob.indexOf(']', i);
      re += glob.slice(i, end + 1).replace('[!', '[^'); i = end + 1;
    } else { re += c.replace(/[.+^$()|\\/]/g, '\\$&'); i += 1; }
  }
  return new RegExp('^' + re + '$');
}

const globCache = new Map();
function compiled(glob) {
  if (!globCache.has(glob)) globCache.set(glob, globToRegExp(glob));
  return globCache.get(glob);
}

/// A path as a glob and VS Code's API write one: with "/", on Windows too.
function slashed(p) { return path.sep === '\\' ? p.replace(/\\/g, '/') : p; }

/// Does a pattern (a glob string or a RelativePattern) match a file path?
function matchesPattern(pattern, fsPath) {
  if (!pattern) return true;
  if (typeof pattern === 'string') {
    const re = compiled(pattern);
    if (re.test(slashed(fsPath)) || re.test(path.basename(fsPath))) return true;
    for (const folder of state.folders) {
      const rel = path.relative(folder.uri.fsPath, fsPath);
      if (!rel.startsWith('..') && re.test(slashed(rel))) return true;
    }
    return false;
  }
  const base = pattern.base || (pattern.baseUri && pattern.baseUri.fsPath) || '';
  const rel = path.relative(base, fsPath);
  return !rel.startsWith('..') && compiled(pattern.pattern).test(slashed(rel));
}

// ------------------------------------------------------------- documents

class TextDocument {
  constructor(uri, languageId, version, text) {
    this.uri = uri; this.fileName = uri.fsPath; this.languageId = languageId; this.version = version;
    this._text = text; this._starts = null; this.isClosed = false; this.isDirty = false;
    this.isUntitled = uri.scheme === 'untitled'; this.eol = text.includes('\r\n') ? 2 : 1; this.encoding = 'utf8';
  }
  _update(text, version) { this._text = text; this._starts = null; this.version = version; }
  get _lineStarts() {
    if (!this._starts) {
      const starts = [0];
      const text = this._text;
      for (let i = text.indexOf('\n'); i >= 0; i = text.indexOf('\n', i + 1)) starts.push(i + 1);
      this._starts = starts;
    }
    return this._starts;
  }
  get lineCount() { return this._lineStarts.length; }
  getText(range) {
    if (!range) return this._text;
    return this._text.slice(this.offsetAt(range.start), this.offsetAt(range.end));
  }
  _lineText(line) {
    const starts = this._lineStarts;
    const end = line + 1 < starts.length ? starts[line + 1] : this._text.length;
    return this._text.slice(starts[line], end).replace(/\r?\n$/, '');
  }
  lineAt(lineOrPosition) {
    let line = typeof lineOrPosition === 'number' ? lineOrPosition : lineOrPosition.line;
    line = Math.min(Math.max(0, line), this.lineCount - 1);
    const text = this._lineText(line);
    const first = text.search(/\S/);
    return {
      lineNumber: line, text, range: new Range(line, 0, line, text.length),
      rangeIncludingLineBreak: line + 1 < this.lineCount ? new Range(line, 0, line + 1, 0) : new Range(line, 0, line, text.length),
      firstNonWhitespaceCharacterIndex: first < 0 ? text.length : first, isEmptyOrWhitespace: first < 0,
    };
  }
  offsetAt(position) {
    const p = this.validatePosition(position);
    return this._lineStarts[p.line] + p.character;
  }
  positionAt(offset) {
    const starts = this._lineStarts;
    const at = Math.min(Math.max(0, offset), this._text.length);
    let low = 0; let high = starts.length - 1;
    while (low < high) { const mid = (low + high + 1) >> 1; if (starts[mid] <= at) low = mid; else high = mid - 1; }
    return new Position(low, at - starts[low]);
  }
  validatePosition(position) {
    const line = Math.min(Math.max(0, position.line), this.lineCount - 1);
    const max = this._lineText(line).length;
    return new Position(line, Math.min(Math.max(0, position.character), max));
  }
  validateRange(range) { return new Range(this.validatePosition(range.start), this.validatePosition(range.end)); }
  getWordRangeAtPosition(position, regex) {
    const p = this.validatePosition(position);
    const text = this._lineText(p.line);
    const source = regex ? regex.source : '(-?\\d*\\.\\d\\w*)|([^\\s`~!@#%^&*()\\-=+[{\\]}\\\\|;:\'",.<>/?]+)';
    const re = new RegExp(source, (regex && regex.flags ? regex.flags.replace('g', '') : '') + 'g');
    for (let m = re.exec(text); m; m = re.exec(text)) {
      if (m[0].length === 0) { re.lastIndex += 1; continue; }
      if (m.index <= p.character && p.character <= m.index + m[0].length) return new Range(p.line, m.index, p.line, m.index + m[0].length);
      if (m.index > p.character) break;
    }
    return undefined;
  }
  save() { return request('workspace.save', { uri: this.uri.toString() }).then(Boolean); }
}

class TextEditor {
  constructor(document) {
    this.document = document; this.selections = [new Selection(0, 0, 0, 0)];
    this.visibleRanges = [new Range(0, 0, Math.max(0, Math.min(document.lineCount - 1, 60)), 0)];
    this.options = { tabSize: 4, insertSpaces: true, cursorStyle: 1, lineNumbers: 1 }; this.viewColumn = 1;
  }
  get selection() { return this.selections[0]; }
  set selection(value) { this.selections = [value]; }
  edit(callback) {
    const edit = new WorkspaceEdit();
    const uri = this.document.uri;
    callback({
      replace: (location, value) => edit.replace(uri, Range.isRange(location) ? location : new Range(location, location), value),
      insert: (position, value) => edit.insert(uri, position, value),
      delete: (range) => edit.delete(uri, range),
      setEndOfLine: () => {},
    });
    return request('workspace.applyEdit', { edit: lsp.workspaceEdit(edit) }).then(Boolean);
  }
  insertSnippet(snippet, location) {
    const where = location ? (Array.isArray(location) ? location[0] : location) : this.selection;
    const range = Range.isRange(where) ? where : new Range(where, where);
    const edit = new WorkspaceEdit();
    edit.replace(this.document.uri, range, snippet.value.replace(/\$\{\d+:([^}]*)\}/g, '$1').replace(/\$\{?\d+\}?/g, ''));
    return request('workspace.applyEdit', { edit: lsp.workspaceEdit(edit) }).then(Boolean);
  }
  setDecorations() {}
  revealRange(range) { notify('editor.reveal', { uri: this.document.uri.toString(), range: lsp.range(range) }); }
  show() {}
  hide() {}
}

function editorFor(document) {
  const k = key(document.uri);
  if (!state.editors.has(k)) state.editors.set(k, new TextEditor(document));
  return state.editors.get(k);
}

// ---------------------------------------------------------- configuration

function nest(flat) {
  const out = {};
  for (const [name, value] of Object.entries(flat)) {
    const parts = name.split('.');
    let node = out;
    for (let i = 0; i < parts.length - 1; i += 1) {
      if (typeof node[parts[i]] !== 'object' || node[parts[i]] === null || Array.isArray(node[parts[i]])) node[parts[i]] = {};
      node = node[parts[i]];
    }
    node[parts[parts.length - 1]] = value;
  }
  return out;
}
function merge(base, over) {
  if (over === undefined) return base;
  if (typeof base !== 'object' || base === null || Array.isArray(base) || typeof over !== 'object' || over === null || Array.isArray(over)) return over;
  const out = { ...base };
  for (const [k, v] of Object.entries(over)) out[k] = merge(base[k], v);
  return out;
}
function dig(tree, dotted) {
  if (!dotted) return tree;
  let node = tree;
  for (const part of dotted.split('.')) {
    if (node === null || typeof node !== 'object') return undefined;
    node = node[part];
  }
  return node;
}

function getConfiguration(section) {
  const prefix = section ? section + '.' : '';
  const value = () => merge(dig(state.defaults, section), dig(state.config, section));
  const api = {
    get(name, fallback) {
      const found = name === undefined || name === '' ? value() : dig(value(), name);
      return found === undefined ? fallback : found;
    },
    has(name) { return dig(value(), name) !== undefined; },
    inspect(name) {
      const full = prefix + name;
      const user = dig(state.config, full);
      return { key: full, defaultValue: dig(state.defaults, full), globalValue: user, workspaceValue: undefined, workspaceFolderValue: undefined };
    },
    update(name, newValue, target) {
      return request('configuration.update', { key: prefix + name, value: newValue === undefined ? null : newValue, workspace: target === 2 || target === 3 || target === false });
    },
  };
  return new Proxy(api, {
    get(target, prop) {
      if (prop in target) return target[prop];
      if (typeof prop !== 'string') return undefined;
      const tree = value();
      return tree && typeof tree === 'object' ? tree[prop] : undefined;
    },
    has(target, prop) { const tree = value(); return prop in target || (!!tree && typeof tree === 'object' && prop in tree); },
  });
}

// -------------------------------------------------------------- providers

/// The features Utopia asks about, and the provider method that answers each.
const FEATURES = {
  completion: 'provideCompletionItems', hover: 'provideHover', definition: 'provideDefinition',
  typeDefinition: 'provideTypeDefinition', implementation: 'provideImplementation', references: 'provideReferences',
  documentSymbol: 'provideDocumentSymbols', workspaceSymbol: 'provideWorkspaceSymbols', codeAction: 'provideCodeActions',
  formatting: 'provideDocumentFormattingEdits', rename: 'provideRenameEdits', signatureHelp: 'provideSignatureHelp',
};

function selectorLanguages(selector) {
  if (Array.isArray(selector)) return [...new Set(selector.flatMap(selectorLanguages))];
  if (typeof selector === 'string') return [selector];
  if (selector && typeof selector.language === 'string') return [selector.language];
  return ['*'];
}

function score(selector, document) {
  if (Array.isArray(selector)) return Math.max(0, ...selector.map((s) => score(s, document)));
  if (typeof selector === 'string') return selector === '*' ? 5 : (selector === document.languageId ? 10 : 0);
  if (!selector) return 0;
  let total = 5;
  if (selector.language !== undefined) { if (selector.language === '*') total = 5; else if (selector.language === document.languageId) total = 10; else return 0; }
  if (selector.scheme !== undefined && selector.scheme !== '*' && selector.scheme !== document.uri.scheme) return 0;
  if (selector.notebookType) return 0;
  if (selector.pattern !== undefined && !matchesPattern(selector.pattern, document.uri.fsPath)) return 0;
  return total;
}

let providersTimer = null;
function providersChanged() {
  if (providersTimer) return;
  providersTimer = setTimeout(() => {
    providersTimer = null;
    const features = {};
    for (const feature of Object.keys(FEATURES)) {
      // A formatter for ranges can format a whole document too.
      const entries = feature === 'formatting' ? [...(state.providers.formatting || []), ...(state.providers.rangeFormatting || [])] : (state.providers[feature] || []);
      features[feature] = entries.map((entry) => ({ languages: selectorLanguages(entry.selector), triggers: entry.triggers || [] }));
    }
    notify('providers.changed', { features });
  }, 30);
}

function registerProvider(kind, selector, provider, triggers) {
  const entry = { selector, provider, triggers };
  (state.providers[kind] = state.providers[kind] || []).push(entry);
  providersChanged();
  return new Disposable(() => {
    const list = state.providers[kind] || [];
    const i = list.indexOf(entry);
    if (i >= 0) list.splice(i, 1);
    providersChanged();
  });
}

function matching(kind, document) {
  return (state.providers[kind] || [])
    .map((entry) => ({ entry, score: document ? score(entry.selector, document) : 1 }))
    .filter((x) => x.score > 0)
    .sort((a, b) => b.score - a.score)
    .map((x) => x.entry);
}

async function attempt(what, fn) {
  try { return await fn(); } catch (e) { log(`[${what}] ${e && e.stack || e}`); return undefined; }
}

function commandToWire(command) {
  if (!command || !command.command) return undefined;
  return { title: command.title || '', command: command.command, tooltip: command.tooltip, _h: keep(command) };
}

function completionItemToWire(item, provider) {
  const label = typeof item.label === 'string' ? item.label : (item.label && item.label.label) || '';
  const out = { label, data: { _h: keep({ item, provider }) } };
  if (item.label && typeof item.label === 'object') out.labelDetails = { detail: item.label.detail, description: item.label.description };
  if (item.kind !== undefined) out.kind = item.kind + 1;
  if (item.detail) out.detail = item.detail;
  if (item.documentation !== undefined) out.documentation = lsp.documentation(item.documentation);
  if (item.sortText) out.sortText = item.sortText;
  if (item.filterText) out.filterText = item.filterText;
  if (item.preselect) out.preselect = true;
  if (item.tags) out.tags = item.tags;
  if (item.commitCharacters) out.commitCharacters = item.commitCharacters;
  let text = label;
  if (item.insertText !== undefined) {
    if (typeof item.insertText === 'string') text = item.insertText; else { text = item.insertText.value; out.insertTextFormat = 2; }
  }
  out.insertText = text;
  const range = item.range;
  if (range) {
    if (Range.isRange(range)) out.textEdit = { range: lsp.range(range), newText: text };
    else if (range.inserting) out.textEdit = { insert: lsp.range(range.inserting), replace: lsp.range(range.replacing || range.inserting), newText: text };
  } else if (item.textEdit) {
    out.textEdit = lsp.textEdit(item.textEdit);
  }
  if (item.additionalTextEdits) out.additionalTextEdits = lsp.textEdits(item.additionalTextEdits);
  if (item.command) out.command = commandToWire(item.command);
  return out;
}

function codeActionToWire(action, provider) {
  // A provider may return a bare command instead of an action.
  if (typeof action.command === 'string') return commandToWire(action);
  const out = { title: action.title, data: { _h: keep({ action, provider }) } };
  if (action.kind) out.kind = action.kind.value;
  if (action.isPreferred) out.isPreferred = true;
  if (action.disabled) out.disabled = action.disabled;
  if (action.diagnostics) out.diagnostics = action.diagnostics.map(lsp.diagnostic);
  if (action.edit) out.edit = lsp.workspaceEdit(action.edit);
  if (action.command) out.command = commandToWire(action.command);
  return out;
}

/// Finds the extension's own Diagnostic objects for the ones Utopia sent,
/// because providers often look for extra data they attached to them.
function reviveDiagnostics(uri, list) {
  const own = [];
  for (const collection of state.collections) own.push(...(collection.get(uri) || []));
  return (list || []).map((d) => {
    const range = lsp.toRange(d.range);
    return own.find((o) => o.message === d.message && o.range.isEqual(range)) || lsp.toDiagnostic(d);
  });
}

handlers.provide = async ({ feature, params }) => {
  const method = FEATURES[feature];
  if (!method) return null;
  const token = new CancellationTokenSource().token;
  if (feature === 'workspaceSymbol') {
    const all = [];
    for (const entry of matching(feature, null)) {
      const found = await attempt(feature, () => entry.provider.provideWorkspaceSymbols(params.query || '', token));
      for (const symbol of found || []) all.push(lsp.symbol(symbol));
    }
    return all;
  }
  const document = state.documents.get(key(params.textDocument.uri));
  if (!document) return null;
  const entries = matching(feature, document);
  if (!entries.length && feature !== 'formatting') return null;
  const position = params.position ? lsp.toPosition(params.position) : undefined;

  switch (feature) {
    case 'completion': {
      const context = { triggerKind: ((params.context && params.context.triggerKind) || 1) - 1, triggerCharacter: params.context && params.context.triggerCharacter };
      let incomplete = false;
      const items = [];
      for (const entry of entries) {
        if (context.triggerKind === 1 && !(entry.triggers || []).includes(context.triggerCharacter)) continue;
        const result = await attempt(feature, () => entry.provider.provideCompletionItems(document, position, token, context));
        if (!result) continue;
        const list = Array.isArray(result) ? result : (result.items || []);
        if (!Array.isArray(result) && result.isIncomplete) incomplete = true;
        for (const item of list) items.push(completionItemToWire(item, entry.provider));
      }
      return { isIncomplete: incomplete, items };
    }
    case 'hover': {
      const parts = [];
      let range;
      for (const entry of entries) {
        const hover = await attempt(feature, () => entry.provider.provideHover(document, position, token));
        if (!hover) continue;
        const text = lsp.markup(hover.contents);
        if (text) parts.push(text);
        range = range || hover.range;
      }
      return parts.length ? { contents: { kind: 'markdown', value: parts.join('\n\n---\n\n') }, range: lsp.range(range) } : null;
    }
    case 'definition': case 'typeDefinition': case 'implementation': case 'references': {
      const out = [];
      for (const entry of entries) {
        const found = await attempt(feature, () => (feature === 'references'
          ? entry.provider.provideReferences(document, position, { includeDeclaration: !params.context || params.context.includeDeclaration !== false }, token)
          : entry.provider[method](document, position, token)));
        out.push(...lsp.locations(found));
      }
      return out;
    }
    case 'documentSymbol': {
      for (const entry of entries) {
        const found = await attempt(feature, () => entry.provider.provideDocumentSymbols(document, token));
        if (found && found.length) return found.map(lsp.symbol);
      }
      return null;
    }
    case 'codeAction': {
      const range = lsp.toRange(params.range);
      const context = {
        diagnostics: reviveDiagnostics(document.uri, params.context && params.context.diagnostics),
        only: params.context && params.context.only && params.context.only[0] ? new CodeActionKind(params.context.only[0]) : undefined,
        triggerKind: (params.context && params.context.triggerKind) || 1,
      };
      const out = [];
      for (const entry of entries) {
        const found = await attempt(feature, () => entry.provider.provideCodeActions(document, new Selection(range.start, range.end), context, token));
        for (const action of found || []) { const wire = action && codeActionToWire(action, entry.provider); if (wire) out.push(wire); }
      }
      return out;
    }
    case 'formatting': {
      const options = { tabSize: 4, insertSpaces: true, ...(params.options || {}) };
      for (const entry of entries) {
        const edits = await attempt(feature, () => entry.provider.provideDocumentFormattingEdits(document, options, token));
        if (edits && edits.length) return lsp.textEdits(edits);
      }
      // No formatter for whole documents: one for ranges is given the whole range.
      const last = document.lineCount - 1;
      const whole = new Range(0, 0, last, document._lineText(last).length);
      for (const entry of matching('rangeFormatting', document)) {
        const edits = await attempt(feature, () => entry.provider.provideDocumentRangeFormattingEdits(document, whole, options, token));
        if (edits && edits.length) return lsp.textEdits(edits);
      }
      return null;
    }
    case 'rename': {
      for (const entry of entries) {
        const edit = await attempt(feature, () => entry.provider.provideRenameEdits(document, position, params.newName, token));
        if (edit) return lsp.workspaceEdit(edit);
      }
      return null;
    }
    case 'signatureHelp': {
      const context = { triggerKind: (params.context && params.context.triggerKind) || 1, triggerCharacter: params.context && params.context.triggerCharacter, isRetrigger: !!(params.context && params.context.isRetrigger) };
      for (const entry of entries) {
        const help = await attempt(feature, () => entry.provider.provideSignatureHelp(document, position, token, context));
        if (help && help.signatures && help.signatures.length) return lsp.signatureHelp(help);
      }
      return null;
    }
    default:
      return null;
  }
};

handlers.resolveCompletion = async ({ item }) => {
  const kept = item && item.data && state.handles.get(item.data._h);
  if (!kept || typeof kept.provider.resolveCompletionItem !== 'function') return item;
  const token = new CancellationTokenSource().token;
  const resolved = await attempt('resolveCompletion', () => kept.provider.resolveCompletionItem(kept.item, token));
  return completionItemToWire(resolved || kept.item, kept.provider);
};

handlers.resolveCodeAction = async ({ action }) => {
  const kept = action && action.data && state.handles.get(action.data._h);
  if (!kept || typeof kept.provider.resolveCodeAction !== 'function') return action;
  const token = new CancellationTokenSource().token;
  const resolved = await attempt('resolveCodeAction', () => kept.provider.resolveCodeAction(kept.action, token));
  return codeActionToWire(resolved || kept.action, kept.provider);
};

// --------------------------------------------------------------- commands

async function executeCommand(id, ...args) {
  if (!state.commands.has(id)) await activateByEvent(`onCommand:${id}`);
  const entry = state.commands.get(id);
  if (entry) return entry.fn.apply(entry.thisArg, args);
  const own = views.builtin(id, args);
  if (own) return own();
  // VS Code's private commands: extensions that try one have another way when it is missing.
  if (id.startsWith('_workbench.')) throw new Error(`command '${id}' not found`);
  switch (id) {
    case 'setContext': state.context.set(args[0], args[1]); views.menuChanged(); return undefined;
    case 'vscode.open': case 'vscode.openWith':
      return request('window.showDocument', { uri: lsp.uri(args[0]) });
    case 'vscode.executeFormatDocumentProvider':
      return handlers.provide({ feature: 'formatting', params: { textDocument: { uri: lsp.uri(args[0]) }, options: args[1] } })
        .then((edits) => (edits || []).map((e) => new TextEdit(lsp.toRange(e.range), e.newText)));
    case 'vscode.executeDocumentSymbolProvider':
      return handlers.provide({ feature: 'documentSymbol', params: { textDocument: { uri: lsp.uri(args[0]) } } });
    default:
      return request('command.builtin', { id, args: args.map((a) => (Uri.isUri(a) ? a.toString() : a)).filter((a) => a === null || ['string', 'number', 'boolean'].includes(typeof a)) });
  }
}

handlers['command.execute'] = async ({ command, arguments: wireArgs, fromMenu, _h }) => {
  const kept = _h ? state.handles.get(_h) : undefined;
  // A command in an editor's menu is given the document that the menu is for.
  if (fromMenu) { const uri = views.activeResource(); return serializable(await executeCommand(command, ...(uri ? [uri] : []))); }
  if (kept && kept.command) return serializable(await executeCommand(kept.command, ...(kept.arguments || [])));
  return serializable(await executeCommand(command, ...(wireArgs || [])));
};

function serializable(value) {
  if (value === undefined || value === null) return null;
  try { JSON.stringify(value); return value; } catch (e) { return null; }
}

// ------------------------------------------------------------- extensions

function localize(ext, text) {
  if (typeof text !== 'string') return text || '';
  const m = /^%(.+)%$/.exec(text);
  if (!m) return text;
  if (ext.nls === undefined) {
    try { ext.nls = JSON.parse(fs.readFileSync(path.join(ext.path, 'package.nls.json'), 'utf8')); } catch (e) { ext.nls = {}; }
  }
  const value = ext.nls[m[1]];
  return typeof value === 'string' ? value : (value && value.message) || m[1];
}

function activationEvents(ext) {
  const pkg = ext.packageJSON;
  const events = new Set(pkg.activationEvents || []);
  const contributes = pkg.contributes || {};
  for (const language of contributes.languages || []) if (language.id) events.add(`onLanguage:${language.id}`);
  for (const command of contributes.commands || []) if (command.command) events.add(`onCommand:${command.command}`);
  for (const views of Object.values(contributes.views || {})) for (const view of Array.isArray(views) ? views : []) if (view && view.id) events.add(`onView:${view.id}`);
  for (const debuggerInfo of contributes.debuggers || []) if (debuggerInfo.type) { events.add(`onDebugResolve:${debuggerInfo.type}`); events.add(`onDebugDynamicConfigurations:${debuggerInfo.type}`); }
  return events;
}

function memento(file) {
  let data = {};
  try { data = JSON.parse(fs.readFileSync(file, 'utf8')); } catch (e) { /* first use */ }
  return {
    get(name, fallback) { return name in data ? data[name] : fallback; },
    update(name, value) {
      if (value === undefined) delete data[name]; else data[name] = value;
      try { fs.mkdirSync(path.dirname(file), { recursive: true }); fs.writeFileSync(file, JSON.stringify(data)); } catch (e) { log(`[state] ${e.message}`); }
      return Promise.resolve();
    },
    keys() { return Object.keys(data); },
    setKeysForSync() {},
  };
}

function createContext(ext) {
  const globalDir = path.join(state.env.globalStorage, ext.id);
  const workspaceDir = path.join(state.env.workspaceStorage, ext.id);
  const logDir = path.join(state.env.logs, ext.id);
  for (const dir of [globalDir, workspaceDir, logDir]) { try { fs.mkdirSync(dir, { recursive: true }); } catch (e) { /* ignore */ } }
  // Secrets are kept only while the host runs; nothing is written to disk.
  const secrets = new Map();
  const secretsChanged = new EventEmitter();
  return {
    subscriptions: [],
    extensionPath: ext.path, extensionUri: Uri.file(ext.path), extension: ext.api, extensionMode: 1,
    globalState: memento(path.join(globalDir, 'state.json')), workspaceState: memento(path.join(workspaceDir, 'state.json')),
    secrets: {
      get: async (name) => secrets.get(name),
      store: async (name, value) => { secrets.set(name, value); secretsChanged.fire({ key: name }); },
      delete: async (name) => { secrets.delete(name); secretsChanged.fire({ key: name }); },
      keys: async () => [...secrets.keys()],
      onDidChange: secretsChanged.event,
    },
    storageUri: Uri.file(workspaceDir), storagePath: workspaceDir,
    globalStorageUri: Uri.file(globalDir), globalStoragePath: globalDir,
    logUri: Uri.file(logDir), logPath: logDir,
    asAbsolutePath: (relative) => path.join(ext.path, relative),
    environmentVariableCollection: stub('environmentVariableCollection'),
    languageModelAccessInformation: { onDidChange: noopEvent, canSendRequest: () => false },
  };
}

function loadManifest(info) {
  const packageJSON = JSON.parse(fs.readFileSync(path.join(info.path, 'package.json'), 'utf8'));
  const id = `${packageJSON.publisher}.${packageJSON.name}`;
  const ext = { id, path: info.path, realPath: fs.realpathSync(info.path), packageJSON, active: false, activating: null, exports: undefined };
  ext.api = {
    id, extensionUri: Uri.file(info.path), extensionPath: info.path, packageJSON, extensionKind: 1,
    get isActive() { return ext.active; },
    get exports() { return ext.exports; },
    activate: () => activate(ext, 'api').then(() => ext.exports),
  };
  ext.events = activationEvents(ext);
  // Defaults for the settings this extension declares.
  const configuration = (packageJSON.contributes && packageJSON.contributes.configuration) || [];
  const flat = {};
  for (const section of Array.isArray(configuration) ? configuration : [configuration]) {
    for (const [name, schema] of Object.entries((section && section.properties) || {})) {
      if (schema && schema.default !== undefined) flat[name] = schema.default;
    }
  }
  state.defaults = merge(state.defaults, nest(flat));
  return ext;
}

function activate(ext, reason) {
  if (ext.activating) return ext.activating;
  ext.activating = (async () => {
    const pkg = ext.packageJSON;
    for (const dependency of pkg.extensionDependencies || []) {
      const other = [...state.extensions.values()].find((e) => e.id.toLowerCase() === String(dependency).toLowerCase());
      if (other) await activate(other, `needed by ${ext.id}`);
    }
    if (!pkg.main) { ext.active = true; return; }
    const started = Date.now();
    try {
      const entry = require(path.join(ext.path, pkg.main));
      ext.module = entry;
      ext.context = createContext(ext);
      if (typeof entry.activate === 'function') ext.exports = await entry.activate(ext.context);
      ext.active = true;
      log(`Activated ${ext.id} (${reason}) in ${Date.now() - started} ms`);
      views.menuChanged();
    } catch (e) {
      log(`Could not activate ${ext.id}: ${e && e.stack || e}`);
      notify('extension.failed', { id: ext.id, message: String(e && e.message || e) });
    }
  })();
  return ext.activating;
}

async function activateByEvent(event) {
  const waits = [];
  for (const ext of state.extensions.values()) {
    if (!ext.active && !ext.activating && ext.events.has(event)) waits.push(activate(ext, event));
    else if (ext.activating && !ext.active && ext.events.has(event)) waits.push(ext.activating);
  }
  if (waits.length) await Promise.all(waits);
}

// `require('vscode')` from an extension gives the API below. It is one API for
// all of them, except where it matters which extension is asking.
let api;
/// A document's text as it is now, whatever was read of it before. Set with the API.
let currentText;
const originalLoad = Module._load;
Module._load = function load(requested, parent, isMain) {
  if (requested === 'vscode') return apiFor(parent && parent.filename);
  return originalLoad.call(this, requested, parent, isMain);
};

/// Whether a file is in a folder. Windows does not tell capitals from small letters in a path.
function inside(file, folder) {
  const same = process.platform === 'win32' ? (p) => p.toLowerCase() : (p) => p;
  return same(file).startsWith(same(folder + path.sep));
}

function apiFor(file) {
  const ext = file && [...state.extensions.values()].find((e) => inside(file, e.path) || inside(file, e.realPath));
  if (!ext) return api;
  if (!ext.vscode) {
    const own = {
      createWebviewPanel: (viewType, title, show, options) => views.createWebviewPanel(ext, viewType, title, show, options),
      registerWebviewViewProvider: (id, provider) => views.registerWebviewViewProvider(ext, id, provider),
    };
    const window = new Proxy(api.window, { get: (target, prop) => (Object.hasOwn(own, prop) ? own[prop] : target[prop]) });
    ext.vscode = new Proxy(api, { get: (target, prop) => (prop === 'window' ? window : target[prop]) });
  }
  return ext.vscode;
}

// ------------------------------------------------------------- stand-ins

/// An object that accepts any call or property, for the parts of the API
/// (tree views, notebooks, tests…) that Utopia does not show.
function stub(name) {
  const target = function stubbed() {};
  const proxy = new Proxy(target, {
    get(_, prop) {
      if (prop === 'then' || prop === Symbol.iterator || prop === Symbol.asyncIterator) return undefined;
      if (prop === Symbol.toPrimitive) return () => '';
      if (prop === 'dispose') return () => {};
      if (prop === 'toString') return () => '';
      if (prop === 'toJSON') return () => null;
      if (typeof prop === 'string' && /^on[A-Z]/.test(prop)) return noopEvent;
      if (prop === 'webview') return stub(`${name}.webview`);
      if (prop === 'visible' || prop === 'active') return false;
      if (prop === 'selection' || prop === 'items' || prop === 'all' || prop === 'tabs') return [];
      return proxy;
    },
    set() { return true; },
    apply() { return proxy; },
    construct() { return proxy; },
  });
  return proxy;
}

function namespace(name, implementation) {
  return new Proxy(implementation, {
    get(target, prop) {
      if (prop in target) return target[prop];
      if (typeof prop !== 'string') return undefined;
      const full = `${name}.${prop}`;
      if (!missingNoted.has(full)) { missingNoted.add(full); log(`[api] ${full} is not provided by Utopia; a stand-in was used`); }
      if (/^on(Did|Will)[A-Z]/.test(prop)) return noopEvent;
      if (/^(register|create|show|add|get|set|remove|update|open|close|save|start|stop|run|execute|fetch|select|invoke|is|match|send|reveal)/.test(prop)) return (...args) => stub(full);
      return undefined;
    },
  });
}

// ------------------------------------------------------------------- API

function buildApi() {
  // ---- commands
  const commands = namespace('commands', {
    registerCommand(id, fn, thisArg) {
      state.commands.set(id, { fn, thisArg });
      return new Disposable(() => state.commands.delete(id));
    },
    registerTextEditorCommand(id, fn, thisArg) {
      return commands.registerCommand(id, (...args) => {
        const editor = state.activeEditor;
        if (!editor) return undefined;
        return editor.edit((builder) => fn.call(thisArg, editor, builder, ...args));
      });
    },
    executeCommand,
    getCommands: async (filterInternal) => [...state.commands.keys()].filter((id) => !filterInternal || !id.startsWith('_')),
  });

  // ---- output
  function outputChannel(name, options) {
    const isLog = options === 'log' || (options && typeof options === 'object' && options.log);
    const append = (text) => notify('output.append', { channel: name, text: String(text) });
    const channel = {
      name, append, appendLine: (text) => append(String(text) + '\n'), replace: (text) => { notify('output.clear', { channel: name }); append(text); },
      clear: () => notify('output.clear', { channel: name }), show: () => notify('output.show', { channel: name }), hide() {}, dispose() {},
    };
    if (isLog) {
      const level = (label) => (message, ...rest) => append(`${new Date().toISOString().slice(11, 23)} [${label}] ${util.format(message, ...rest)}\n`);
      Object.assign(channel, { trace: level('trace'), debug: level('debug'), info: level('info'), warn: level('warning'), error: level('error'), logLevel: 3, onDidChangeLogLevel: noopEvent });
    }
    return channel;
  }

  // ---- messages
  async function message(severity, text, rest) {
    let options = {};
    let items = rest;
    if (rest.length && rest[0] && typeof rest[0] === 'object' && !('title' in rest[0])) { options = rest[0]; items = rest.slice(1); }
    const titles = items.map((item) => (typeof item === 'string' ? item : item.title));
    if (!titles.length) { notify('window.note', { severity, message: String(text) }); return undefined; }
    const chosen = await request('window.message', { severity, message: String(text), detail: options.detail, modal: !!options.modal, items: titles });
    return typeof chosen === 'number' ? items[chosen] : undefined;
  }

  async function showQuickPick(itemsOrPromise, options = {}) {
    const items = (await itemsOrPromise) || [];
    const visible = items.filter((item) => typeof item === 'string' || item.kind !== -1);
    const wire = visible.map((item) => (typeof item === 'string' ? { label: item } : { label: item.label, description: item.description, detail: item.detail }));
    const chosen = await request('window.quickPick', { items: wire, placeholder: options.placeHolder || options.title || '' });
    if (typeof chosen !== 'number') return undefined;
    return options.canPickMany ? [visible[chosen]] : visible[chosen];
  }

  function createQuickPick() {
    const accept = new EventEmitter(); const hide = new EventEmitter(); const change = new EventEmitter(); const select = new EventEmitter(); const active = new EventEmitter();
    const pick = {
      items: [], selectedItems: [], activeItems: [], value: '', placeholder: '', title: '', busy: false, enabled: true, canSelectMany: false,
      matchOnDescription: false, matchOnDetail: false, ignoreFocusOut: false, buttons: [], step: undefined, totalSteps: undefined,
      onDidAccept: accept.event, onDidHide: hide.event, onDidChangeValue: change.event, onDidChangeSelection: select.event,
      onDidChangeActive: active.event, onDidTriggerButton: noopEvent, onDidTriggerItemButton: noopEvent,
      show() {
        showQuickPick(pick.items, { placeHolder: pick.placeholder || pick.title }).then((chosen) => {
          if (chosen) { pick.selectedItems = [chosen]; pick.activeItems = [chosen]; select.fire([chosen]); accept.fire(); } else hide.fire();
        });
      },
      hide() { hide.fire(); }, dispose() {},
    };
    return pick;
  }

  function createInputBox() {
    const accept = new EventEmitter(); const hide = new EventEmitter(); const change = new EventEmitter();
    const box = {
      value: '', placeholder: '', prompt: '', title: '', password: false, busy: false, enabled: true, validationMessage: undefined, buttons: [],
      onDidAccept: accept.event, onDidHide: hide.event, onDidChangeValue: change.event, onDidTriggerButton: noopEvent,
      show() {
        request('window.inputBox', { prompt: box.prompt || box.title, value: box.value, placeholder: box.placeholder }).then((text) => {
          if (typeof text === 'string') { box.value = text; change.fire(text); accept.fire(); } else hide.fire();
        });
      },
      hide() { hide.fire(); }, dispose() {},
    };
    return box;
  }

  // ---- status bar
  let nextStatus = 1;
  function createStatusBarItem(a, b, c) {
    const id = `status-${nextStatus++}`;
    const item = {
      id: typeof a === 'string' ? a : id, alignment: typeof a === 'number' ? a : (typeof b === 'number' ? b : 1), priority: typeof a === 'number' ? b : c,
      name: undefined, color: undefined, backgroundColor: undefined, accessibilityInformation: undefined, _visible: false,
      show() { item._visible = true; push(); }, hide() { item._visible = false; push(); },
      dispose() { item._visible = false; notify('statusBar.update', { id, visible: false }); },
    };
    let text = ''; let tooltip; let command;
    const push = () => notify('statusBar.update', {
      id, visible: item._visible, text, tooltip: lsp.markup(tooltip), alignment: item.alignment, priority: item.priority || 0,
      command: typeof command === 'string' ? { command } : commandToWire(command),
    });
    Object.defineProperties(item, {
      text: { get: () => text, set: (v) => { text = String(v); if (item._visible) push(); }, enumerable: true },
      tooltip: { get: () => tooltip, set: (v) => { tooltip = v; if (item._visible) push(); }, enumerable: true },
      command: { get: () => command, set: (v) => { command = v; if (item._visible) push(); }, enumerable: true },
    });
    return item;
  }

  // ---- terminals
  let nextTerminal = 1;
  function createTerminal(a, b, c) {
    const options = a && typeof a === 'object' ? a : { name: a, shellPath: b, shellArgs: c };
    const id = nextTerminal++;
    const terminal = {
      name: options.name || 'Terminal', creationOptions: options, exitStatus: undefined, state: { isInteractedWith: false }, processId: Promise.resolve(undefined),
      sendText: (text, addNewLine = true) => notify('terminal.sendText', { id, text: String(text), newline: addNewLine !== false }),
      show: () => notify('terminal.show', { id }), hide() {},
      dispose: () => { notify('terminal.dispose', { id }); state.terminals.delete(id); emitters.didCloseTerminal.fire(terminal); },
    };
    state.terminals.set(id, terminal);
    notify('terminal.create', {
      id, name: terminal.name, cwd: options.cwd ? (Uri.isUri(options.cwd) ? options.cwd.fsPath : String(options.cwd)) : undefined,
      shellPath: options.shellPath, shellArgs: Array.isArray(options.shellArgs) ? options.shellArgs : (options.shellArgs ? [options.shellArgs] : undefined),
      env: options.env || undefined, hidden: !!options.hideFromUser,
    });
    emitters.didOpenTerminal.fire(terminal);
    return terminal;
  }

  // ---- window
  const window = namespace('window', {
    get activeTextEditor() { return state.activeEditor; },
    get visibleTextEditors() { return state.activeEditor ? [state.activeEditor] : []; },
    get terminals() { return [...state.terminals.values()]; },
    get activeTerminal() { return undefined; },
    activeNotebookEditor: undefined, visibleNotebookEditors: [],
    state: { focused: true, active: true },
    get activeColorTheme() { return { kind: state.themeKind }; },
    tabGroups: views.tabGroups,
    createWebviewPanel: (viewType, title, show, options) => views.createWebviewPanel(undefined, viewType, title, show, options),
    registerWebviewViewProvider: (id, provider) => views.registerWebviewViewProvider(undefined, id, provider),
    registerWebviewPanelSerializer: views.registerWebviewPanelSerializer,
    onDidChangeActiveTextEditor: emitters.didChangeActiveTextEditor.event,
    onDidChangeVisibleTextEditors: emitters.didChangeVisibleTextEditors.event,
    onDidChangeTextEditorSelection: emitters.didChangeTextEditorSelection.event,
    onDidChangeTextEditorVisibleRanges: emitters.didChangeTextEditorVisibleRanges.event,
    onDidChangeTextEditorOptions: noopEvent, onDidChangeTextEditorViewColumn: noopEvent,
    onDidChangeWindowState: emitters.didChangeWindowState.event, onDidChangeActiveColorTheme: emitters.didChangeActiveColorTheme.event,
    onDidOpenTerminal: emitters.didOpenTerminal.event, onDidCloseTerminal: emitters.didCloseTerminal.event,
    onDidChangeActiveTerminal: noopEvent, onDidChangeTerminalState: noopEvent, onDidChangeTerminalShellIntegration: noopEvent,
    onDidStartTerminalShellExecution: noopEvent, onDidEndTerminalShellExecution: noopEvent,
    onDidChangeActiveNotebookEditor: noopEvent, onDidChangeVisibleNotebookEditors: noopEvent,
    onDidChangeNotebookEditorSelection: noopEvent, onDidChangeNotebookEditorVisibleRanges: noopEvent,
    showInformationMessage: (text, ...rest) => message('info', text, rest),
    showWarningMessage: (text, ...rest) => message('warning', text, rest),
    showErrorMessage: (text, ...rest) => message('error', text, rest),
    showQuickPick, createQuickPick, createInputBox,
    showInputBox: (options = {}) => request('window.inputBox', { prompt: options.prompt || options.title || '', value: options.value || '', placeholder: options.placeHolder || '' })
      .then((text) => (typeof text === 'string' ? text : undefined)),
    showOpenDialog: (options = {}) => request('window.openDialog', {
      folders: !!options.canSelectFolders, files: options.canSelectFiles !== false, many: !!options.canSelectMany, title: options.title || options.openLabel || '',
      start: options.defaultUri ? options.defaultUri.fsPath : undefined,
    }).then((paths) => (paths && paths.length ? paths.map(Uri.file) : undefined)),
    showSaveDialog: (options = {}) => request('window.saveDialog', { title: options.title || options.saveLabel || '', start: options.defaultUri ? options.defaultUri.fsPath : undefined })
      .then((p) => (p ? Uri.file(p) : undefined)),
    showWorkspaceFolderPick: async () => state.folders[0],
    async showTextDocument(target, columnOrOptions) {
      const uri = Uri.isUri(target) ? target : target.uri;
      const options = columnOrOptions && typeof columnOrOptions === 'object' ? columnOrOptions : {};
      await request('window.showDocument', { uri: uri.toString(), selection: options.selection ? lsp.range(options.selection) : undefined, preserveFocus: !!options.preserveFocus });
      const document = await workspace.openTextDocument(uri);
      return editorFor(document);
    },
    createOutputChannel: outputChannel,
    createStatusBarItem,
    setStatusBarMessage(text, hideAfter) {
      notify('window.note', { severity: 'status', message: String(text) });
      if (hideAfter && typeof hideAfter.then === 'function') hideAfter.then(() => {}, () => {});
      return new Disposable(() => {});
    },
    async withProgress(options, task) {
      const id = `progress-${nextHandle++}`;
      const title = (options && options.title) || '';
      notify('progress', { id, title });
      const source = new CancellationTokenSource();
      try {
        return await task({ report: (value) => { if (value && value.message) notify('progress', { id, title, message: String(value.message) }); } }, source.token);
      } finally {
        notify('progress', { id, done: true });
      }
    },
    createTextEditorDecorationType: () => ({ key: `decoration-${nextHandle++}`, dispose() {} }),
    createTerminal,
  });

  // ---- workspace
  let fileListCache = null;
  async function workspaceFiles() {
    if (fileListCache && Date.now() - fileListCache.at < 3000) return fileListCache.files;
    const files = (await request('workspace.files', {})) || [];
    fileListCache = { at: Date.now(), files };
    return files;
  }

  /// The file system an extension registered for a document's scheme, if any.
  const virtual = (uri) => (uri.scheme === 'file' ? undefined : state.fileSystems.get(uri.scheme));

  /// The text of a document that an extension supplies. Undefined when none does.
  async function suppliedText(uri) {
    const system = virtual(uri);
    if (system) return Buffer.from(await system.readFile(uri)).toString('utf8');
    const provider = state.contentProviders.get(uri.scheme);
    if (!provider) return undefined;
    const text = await provider.provideTextDocumentContent(uri, new CancellationTokenSource().token);
    return text === null || text === undefined ? undefined : String(text);
  }

  async function reloadSupplied(uri) {
    const document = state.documents.get(key(uri));
    if (!document) return;
    const text = await attempt('document', () => suppliedText(uri));
    if (text !== undefined && text !== document.getText()) changeDocument(document, text, document.version + 1, false);
  }

  currentText = async (uri) => {
    if (uri.scheme === 'file') {
      // An editor's text if it is open in one, else the disk's.
      const opened = await request('workspace.openDocument', { uri: uri.toString() });
      if (opened) return opened.text;
    } else {
      await reloadSupplied(uri);
    }
    return (await api.workspace.openTextDocument(uri)).getText();
  };

  function supplier(map, scheme, provider, changes) {
    map.set(scheme, provider);
    const subscription = typeof changes === 'function' ? changes() : undefined;
    return new Disposable(() => {
      if (map.get(scheme) === provider) map.delete(scheme);
      if (subscription && typeof subscription.dispose === 'function') subscription.dispose();
    });
  }

  const stat = async (uri) => {
    if (virtual(uri)) return virtual(uri).stat(uri);
    try {
      const s = await fs.promises.stat(uri.fsPath);
      return { type: s.isDirectory() ? 2 : (s.isFile() ? 1 : 0), ctime: s.ctimeMs, mtime: s.mtimeMs, size: s.size };
    } catch (e) {
      throw e.code === 'ENOENT' ? FileSystemError.FileNotFound(uri) : new FileSystemError(e.message, e.code || 'Unknown');
    }
  };

  const workspace = namespace('workspace', {
    get workspaceFolders() { return state.folders.length ? state.folders : undefined; },
    get rootPath() { return state.folders[0] ? state.folders[0].uri.fsPath : undefined; },
    get name() { return state.folders[0] ? state.folders[0].name : undefined; },
    workspaceFile: undefined, isTrusted: true, notebookDocuments: [],
    get textDocuments() { return [...state.documents.values()]; },
    getWorkspaceFolder(uri) {
      const p = uri.fsPath;
      return state.folders.filter((f) => p === f.uri.fsPath || p.startsWith(f.uri.fsPath + path.sep)).sort((a, b) => b.uri.fsPath.length - a.uri.fsPath.length)[0];
    },
    asRelativePath(pathOrUri, includeFolder) {
      const p = typeof pathOrUri === 'string' ? pathOrUri : pathOrUri.fsPath;
      for (const folder of state.folders) {
        if (p.startsWith(folder.uri.fsPath + path.sep)) {
          const rel = slashed(p.slice(folder.uri.fsPath.length + 1));
          return includeFolder ? `${folder.name}/${rel}` : rel;
        }
      }
      return p;
    },
    updateWorkspaceFolders: () => false,
    onDidChangeWorkspaceFolders: emitters.didChangeWorkspaceFolders.event,
    onDidOpenTextDocument: emitters.didOpenTextDocument.event, onDidCloseTextDocument: emitters.didCloseTextDocument.event,
    onDidChangeTextDocument: emitters.didChangeTextDocument.event, onDidSaveTextDocument: emitters.didSaveTextDocument.event,
    onWillSaveTextDocument: emitters.willSaveTextDocument.event,
    onDidChangeConfiguration: emitters.didChangeConfiguration.event,
    onDidCreateFiles: emitters.didCreateFiles.event, onDidDeleteFiles: emitters.didDeleteFiles.event, onDidRenameFiles: emitters.didRenameFiles.event,
    onWillCreateFiles: noopEvent, onWillDeleteFiles: noopEvent, onWillRenameFiles: noopEvent, onDidGrantWorkspaceTrust: noopEvent,
    onDidOpenNotebookDocument: noopEvent, onDidCloseNotebookDocument: noopEvent, onDidChangeNotebookDocument: noopEvent,
    onDidSaveNotebookDocument: noopEvent, onWillSaveNotebookDocument: noopEvent,
    getConfiguration,
    async openTextDocument(target) {
      let uri;
      if (Uri.isUri(target)) uri = target;
      else if (typeof target === 'string') uri = Uri.file(target);
      else {
        // { language, content }: a document that is not on disk.
        const untitled = new TextDocument(Uri.parse(`untitled:Untitled-${nextHandle++}`), (target && target.language) || 'plaintext', 1, (target && target.content) || '');
        state.documents.set(key(untitled.uri), untitled);
        return untitled;
      }
      const existing = state.documents.get(key(uri));
      if (existing) return existing;
      if (uri.scheme !== 'file') {
        const text = await suppliedText(uri);
        if (text === undefined) throw FileSystemError.FileNotFound(uri);
        const raced = state.documents.get(key(uri));
        if (raced) return raced;
        const supplied = new TextDocument(uri, 'plaintext', 1, text);
        state.documents.set(key(uri), supplied);
        emitters.didOpenTextDocument.fire(supplied);
        return supplied;
      }
      const opened = await request('workspace.openDocument', { uri: uri.toString() });
      if (!opened) throw FileSystemError.FileNotFound(uri);
      const again = state.documents.get(key(uri));
      if (again) return again;
      const document = new TextDocument(uri, opened.languageId, opened.version || 1, opened.text);
      state.documents.set(key(uri), document);
      emitters.didOpenTextDocument.fire(document);
      return document;
    },
    async findFiles(include, exclude, maxResults) {
      const files = await workspaceFiles();
      const root = state.folders[0] ? state.folders[0].uri.fsPath : '';
      const out = [];
      for (const relative of files) {
        const full = path.join(root, relative);
        if (!matchesPattern(include, full)) continue;
        if (exclude && matchesPattern(exclude, full)) continue;
        out.push(Uri.file(full));
        if (maxResults && out.length >= maxResults) break;
      }
      return out;
    },
    createFileSystemWatcher(pattern, ignoreCreate, ignoreChange, ignoreDelete) {
      const created = new EventEmitter(); const changed = new EventEmitter(); const deleted = new EventEmitter();
      const watcher = {
        pattern, created, changed, deleted, ignoreCreateEvents: !!ignoreCreate, ignoreChangeEvents: !!ignoreChange, ignoreDeleteEvents: !!ignoreDelete,
        onDidCreate: created.event, onDidChange: changed.event, onDidDelete: deleted.event,
        dispose() { state.watchers.delete(watcher); },
      };
      state.watchers.add(watcher);
      return watcher;
    },
    registerFileSystemProvider: (scheme, provider) => supplier(state.fileSystems, scheme, provider,
      () => provider.onDidChangeFile && provider.onDidChangeFile((events) => { for (const e of events || []) reloadSupplied(e.uri); })),
    registerTextDocumentContentProvider: (scheme, provider) => supplier(state.contentProviders, scheme, provider,
      () => provider.onDidChange && provider.onDidChange((uri) => { reloadSupplied(uri); })),
    applyEdit: (edit) => request('workspace.applyEdit', { edit: lsp.workspaceEdit(edit) }).then(Boolean),
    saveAll: () => request('workspace.saveAll', {}).then(Boolean),
    save: (uri) => request('workspace.save', { uri: uri.toString() }).then((ok) => (ok ? uri : undefined)),
    fs: {
      stat,
      readFile: async (uri) => {
        if (virtual(uri)) return virtual(uri).readFile(uri);
        try { return new Uint8Array(await fs.promises.readFile(uri.fsPath)); } catch (e) { throw e.code === 'ENOENT' ? FileSystemError.FileNotFound(uri) : e; }
      },
      writeFile: async (uri, content) => {
        if (virtual(uri)) return virtual(uri).writeFile(uri, content, { create: true, overwrite: true });
        await fs.promises.mkdir(path.dirname(uri.fsPath), { recursive: true });
        return fs.promises.writeFile(uri.fsPath, content);
      },
      readDirectory: async (uri) => (virtual(uri) ? virtual(uri).readDirectory(uri)
        : (await fs.promises.readdir(uri.fsPath, { withFileTypes: true })).map((d) => [d.name, d.isDirectory() ? 2 : (d.isSymbolicLink() ? 64 : 1)])),
      createDirectory: async (uri) => { await (virtual(uri) ? virtual(uri).createDirectory(uri) : fs.promises.mkdir(uri.fsPath, { recursive: true })); },
      delete: async (uri, options = {}) => (virtual(uri) ? virtual(uri).delete(uri, { recursive: !!options.recursive }) : fs.promises.rm(uri.fsPath, { recursive: !!options.recursive, force: true })),
      rename: async (from, to, options = {}) => {
        if (!virtual(from) && !virtual(to)) return fs.promises.rename(from.fsPath, to.fsPath);
        if (from.scheme === to.scheme) return virtual(from).rename(from, to, { overwrite: !!options.overwrite });
        await api.workspace.fs.copy(from, to, options);
        return api.workspace.fs.delete(from);
      },
      copy: async (from, to, options = {}) => {
        if (!virtual(from) && !virtual(to)) return fs.promises.cp(from.fsPath, to.fsPath, { recursive: true });
        if (from.scheme === to.scheme && typeof virtual(from).copy === 'function') return virtual(from).copy(from, to, { overwrite: !!options.overwrite });
        return api.workspace.fs.writeFile(to, await api.workspace.fs.readFile(from));
      },
      isWritableFileSystem: (scheme) => (scheme === 'file' || state.fileSystems.has(scheme) ? true : undefined),
    },
  });

  // ---- languages
  function diagnosticCollection(name) {
    const owner = name || `collection-${nextHandle++}`;
    const map = new Map();
    const push = (uri) => {
      notify('diagnostics.set', { owner, uri: uri.toString(), diagnostics: (map.get(key(uri)) || { list: [] }).list.map(lsp.diagnostic) });
      emitters.didChangeDiagnostics.fire({ uris: [uri] });
    };
    const collection = {
      name: owner,
      set(target, list) {
        if (Array.isArray(target)) {
          const touched = new Map();
          for (const [uri, diagnostics] of target) {
            const k = key(uri);
            if (!touched.has(k)) { touched.set(k, uri); map.set(k, { uri, list: [] }); }
            if (diagnostics) map.get(k).list.push(...diagnostics);
          }
          for (const uri of touched.values()) push(uri);
          return;
        }
        if (!list || !list.length) map.delete(key(target)); else map.set(key(target), { uri: target, list: [...list] });
        push(target);
      },
      delete(uri) { map.delete(key(uri)); push(uri); },
      clear() { const uris = [...map.values()].map((e) => e.uri); map.clear(); uris.forEach(push); },
      forEach(callback, thisArg) { for (const entry of map.values()) callback.call(thisArg, entry.uri, entry.list, collection); },
      get(uri) { const entry = map.get(key(uri)); return entry ? entry.list : undefined; },
      has(uri) { return map.has(key(uri)); },
      dispose() { collection.clear(); state.collections.delete(collection); },
      [Symbol.iterator]() { return [...map.values()].map((e) => [e.uri, e.list])[Symbol.iterator](); },
    };
    state.collections.add(collection);
    return collection;
  }

  const languages = namespace('languages', {
    createDiagnosticCollection: diagnosticCollection,
    getDiagnostics(uri) {
      if (uri) { const out = []; for (const c of state.collections) out.push(...(c.get(uri) || [])); return out; }
      const all = new Map();
      for (const c of state.collections) c.forEach((u, list) => { const k = key(u); if (!all.has(k)) all.set(k, [u, []]); all.get(k)[1].push(...list); });
      return [...all.values()];
    },
    onDidChangeDiagnostics: emitters.didChangeDiagnostics.event,
    match: (selector, document) => score(selector, document),
    getLanguages: async () => [...new Set([...state.documents.values()].map((d) => d.languageId).concat(state.env.languages || []))],
    setTextDocumentLanguage: async (document) => document,
    setLanguageConfiguration: () => new Disposable(() => {}),
    createLanguageStatusItem: (id) => ({ id, name: undefined, selector: undefined, severity: 0, text: '', detail: undefined, busy: false, command: undefined, accessibilityInformation: undefined, dispose() {} }),
    registerCompletionItemProvider: (selector, provider, ...triggers) => registerProvider('completion', selector, provider, triggers.flat()),
    registerHoverProvider: (selector, provider) => registerProvider('hover', selector, provider),
    registerDefinitionProvider: (selector, provider) => registerProvider('definition', selector, provider),
    registerTypeDefinitionProvider: (selector, provider) => registerProvider('typeDefinition', selector, provider),
    registerImplementationProvider: (selector, provider) => registerProvider('implementation', selector, provider),
    registerReferenceProvider: (selector, provider) => registerProvider('references', selector, provider),
    registerDocumentSymbolProvider: (selector, provider) => registerProvider('documentSymbol', selector, provider),
    registerWorkspaceSymbolProvider: (provider) => registerProvider('workspaceSymbol', '*', provider),
    registerCodeActionsProvider: (selector, provider) => registerProvider('codeAction', selector, provider),
    registerDocumentFormattingEditProvider: (selector, provider) => registerProvider('formatting', selector, provider),
    registerRenameProvider: (selector, provider) => registerProvider('rename', selector, provider),
    registerSignatureHelpProvider(selector, provider, ...rest) {
      const triggers = rest.length && rest[0] && typeof rest[0] === 'object' && !Array.isArray(rest[0]) ? (rest[0].triggerCharacters || []) : rest.flat();
      return registerProvider('signatureHelp', selector, provider, triggers);
    },
    // Registered and kept, though Utopia does not ask for these yet.
    registerDocumentRangeFormattingEditProvider: (selector, provider) => registerProvider('rangeFormatting', selector, provider),
    registerOnTypeFormattingEditProvider: (selector, provider) => registerProvider('onTypeFormatting', selector, provider),
    registerDocumentHighlightProvider: (selector, provider) => registerProvider('documentHighlight', selector, provider),
    registerCodeLensProvider: (selector, provider) => registerProvider('codeLens', selector, provider),
    registerDocumentLinkProvider: (selector, provider) => registerProvider('documentLink', selector, provider),
    registerColorProvider: (selector, provider) => registerProvider('color', selector, provider),
    registerFoldingRangeProvider: (selector, provider) => registerProvider('foldingRange', selector, provider),
    registerSelectionRangeProvider: (selector, provider) => registerProvider('selectionRange', selector, provider),
    registerDeclarationProvider: (selector, provider) => registerProvider('declaration', selector, provider),
    registerCallHierarchyProvider: (selector, provider) => registerProvider('callHierarchy', selector, provider),
    registerTypeHierarchyProvider: (selector, provider) => registerProvider('typeHierarchy', selector, provider),
    registerLinkedEditingRangeProvider: (selector, provider) => registerProvider('linkedEditing', selector, provider),
    registerInlayHintsProvider: (selector, provider) => registerProvider('inlayHints', selector, provider),
    registerInlineValuesProvider: (selector, provider) => registerProvider('inlineValues', selector, provider),
    registerEvaluatableExpressionProvider: (selector, provider) => registerProvider('evaluatable', selector, provider),
    registerInlineCompletionItemProvider: (selector, provider) => registerProvider('inlineCompletion', selector, provider),
    registerDocumentSemanticTokensProvider: (selector, provider) => registerProvider('semanticTokens', selector, provider),
    registerDocumentRangeSemanticTokensProvider: (selector, provider) => registerProvider('rangeSemanticTokens', selector, provider),
    registerDocumentDropEditProvider: (selector, provider) => registerProvider('drop', selector, provider),
    registerDocumentPasteEditProvider: (selector, provider) => registerProvider('paste', selector, provider),
  });

  // ---- env
  const env = namespace('env', {
    appName: 'Utopia', appRoot: state.env.appRoot || '', appHost: 'desktop', language: 'en', uriScheme: 'utopia',
    machineId: state.env.machineId, sessionId: crypto.randomUUID(), remoteName: undefined, uiKind: 1,
    shell: process.env.SHELL || (process.platform === 'win32' ? process.env.ComSpec || 'cmd.exe' : '/bin/zsh'), isNewAppInstall: false, isTelemetryEnabled: false, logLevel: 3,
    onDidChangeTelemetryEnabled: noopEvent, onDidChangeLogLevel: noopEvent, onDidChangeShell: noopEvent,
    clipboard: { readText: () => request('clipboard.read', {}).then((t) => t || ''), writeText: (text) => request('clipboard.write', { text: String(text) }).then(() => {}) },
    openExternal: (uri) => request('env.openExternal', { uri: uri.toString() }).then(Boolean),
    asExternalUri: async (uri) => uri,
    createTelemetryLogger: () => ({ logUsage() {}, logError() {}, dispose() {}, onDidChangeEnableStates: noopEvent, isUsageEnabled: false, isErrorsEnabled: false }),
  });

  // ---- extensions
  const extensions = namespace('extensions', {
    getExtension: (id) => { const ext = [...state.extensions.values()].find((e) => e.id.toLowerCase() === String(id).toLowerCase()); return ext ? ext.api : undefined; },
    get all() { return [...state.extensions.values()].map((e) => e.api); },
    get allAcrossExtensionHosts() { return [...state.extensions.values()].map((e) => e.api); },
    onDidChange: emitters.didChangeExtensions.event,
  });

  // ---- debug
  const debug = namespace('debug', {
    get activeDebugSession() { return [...state.debugSessions.values()].pop(); },
    activeDebugConsole: { append: (text) => notify('output.append', { channel: 'Debug Console', text: String(text) }), appendLine: (text) => notify('output.append', { channel: 'Debug Console', text: String(text) + '\n' }) },
    breakpoints: [], activeStackItem: undefined,
    onDidStartDebugSession: emitters.didStartDebugSession.event, onDidTerminateDebugSession: emitters.didTerminateDebugSession.event,
    onDidChangeActiveDebugSession: emitters.didChangeActiveDebugSession.event,
    onDidReceiveDebugSessionCustomEvent: emitters.didReceiveDebugSessionCustomEvent.event,
    onDidChangeBreakpoints: noopEvent, onDidChangeActiveStackItem: noopEvent,
    registerDebugConfigurationProvider(type, provider) {
      const entry = { type, provider };
      state.debugProviders.push(entry);
      return new Disposable(() => { state.debugProviders = state.debugProviders.filter((e) => e !== entry); });
    },
    registerDebugAdapterDescriptorFactory(type, factory) {
      const entry = { type, factory };
      state.debugFactories.push(entry);
      notify('debug.types', { types: [...new Set(state.debugFactories.map((e) => e.type))] });
      return new Disposable(() => { state.debugFactories = state.debugFactories.filter((e) => e !== entry); });
    },
    registerDebugAdapterTrackerFactory: () => new Disposable(() => {}),
    startDebugging: (folder, nameOrConfiguration) => request('debug.start', typeof nameOrConfiguration === 'string' ? { name: nameOrConfiguration } : { configuration: nameOrConfiguration }).then(Boolean),
    stopDebugging: () => request('debug.stop', {}).then(() => {}),
    addBreakpoints() {}, removeBreakpoints() {},
    asDebugSourceUri: (source) => Uri.file((source && source.path) || ''),
  });

  // ---- tasks: a shell or process task is run in a terminal pane.
  const tasks = namespace('tasks', {
    registerTaskProvider: () => new Disposable(() => {}),
    fetchTasks: async () => [],
    taskExecutions: [],
    onDidStartTask: noopEvent, onDidEndTask: noopEvent, onDidStartTaskProcess: noopEvent, onDidEndTaskProcess: noopEvent,
    async executeTask(task) {
      const execution = task && task.execution;
      let line = '';
      if (execution && execution.commandLine) line = execution.commandLine;
      else if (execution && (execution.command || execution.process)) {
        const quote = (a) => (/[^\w@%+=:,./-]/.test(String(a)) ? `'${String(a).replace(/'/g, "'\\''")}'` : String(a));
        line = [execution.command || execution.process, ...(execution.args || [])].map((a) => quote(typeof a === 'object' ? a.value : a)).join(' ');
      }
      if (line) createTerminal({ name: task.name || 'Task', cwd: execution.options && execution.options.cwd }).sendText(line);
      return { task, terminate() {} };
    },
  });

  const l10n = {
    t(messageOrOptions, ...args) {
      const text = typeof messageOrOptions === 'string' ? messageOrOptions : messageOrOptions.message;
      const values = typeof messageOrOptions === 'string' ? (args.length === 1 && args[0] && typeof args[0] === 'object' ? args[0] : args) : (messageOrOptions.args || []);
      return String(text).replace(/\{(\w+)\}/g, (whole, name) => (values[name] !== undefined ? String(values[name]) : whole));
    },
    bundle: undefined, uri: undefined,
  };

  const top = {
    version: '1.99.0',
    ...classes, ...enums,
    commands, window, workspace, languages, env, extensions, debug, tasks, l10n,
    scm: namespace('scm', { createSourceControl: () => stub('scm.sourceControl'), inputBox: stub('scm.inputBox') }),
    authentication: namespace('authentication', { getSession: async () => undefined, getAccounts: async () => [], onDidChangeSessions: noopEvent, registerAuthenticationProvider: () => new Disposable(() => {}) }),
    comments: namespace('comments', {}), notebooks: namespace('notebooks', {}), tests: namespace('tests', {}),
    chat: namespace('chat', {}), lm: namespace('lm', { selectChatModels: async () => [], onDidChangeChatModels: noopEvent, tools: [] }),
  };
  // A class the extension expects that is not here: give it something to extend or construct.
  return new Proxy(top, {
    get(target, prop) {
      if (prop in target) return target[prop];
      if (typeof prop !== 'string' || prop === 'then' || prop === 'default' || prop === '__esModule') return undefined;
      if (!missingNoted.has(prop)) { missingNoted.add(prop); log(`[api] vscode.${prop} is not provided by Utopia; a stand-in was used`); }
      if (/^[A-Z]/.test(prop)) {
        // Usable as a class (new, extends) and as an enum or a holder of constants.
        const unknown = class {};
        Object.defineProperty(unknown, 'name', { value: prop });
        const forgiving = new Proxy(unknown, {
          get(cls, member, receiver) {
            if (member in cls || typeof member !== 'string') return Reflect.get(cls, member, receiver);
            return stub(`${prop}.${member}`);
          },
        });
        target[prop] = forgiving;
        return forgiving;
      }
      return namespace(prop, {});
    },
  });
}

// ------------------------------------------------------- from the editor

handlers.initialize = async (params) => {
  state.folders = (params.folders || []).map((f, index) => ({ uri: Uri.file(f.path), name: f.name, index }));
  state.config = params.configuration || {};
  state.env = params.env || {};
  state.themeKind = params.themeKind || 2;
  views.restoreKept(params.webviews);
  for (const info of params.extensions || []) {
    try {
      const ext = loadManifest(info);
      state.extensions.set(ext.id, ext);
    } catch (e) { log(`Could not read ${info.path}: ${e.message}`); }
  }
  views.nameWaiting(params.webviews);
  if (params.tabs) handlers['tabs.update']({ groups: params.tabs });
  api = buildApi();
  // Extensions that start with the editor, then those waiting for a file in the workspace.
  for (const ext of state.extensions.values()) if (ext.events.has('*') || ext.events.has('onStartupFinished')) activate(ext, 'startup');
  views.menuChanged();
  const contains = [...state.extensions.values()].filter((ext) => !ext.activating && [...ext.events].some((e) => e.startsWith('workspaceContains:')));
  if (contains.length) {
    request('workspace.files', {}).then((files) => {
      const root = state.folders[0] ? state.folders[0].uri.fsPath : '';
      for (const ext of contains) {
        const patterns = [...ext.events].filter((e) => e.startsWith('workspaceContains:')).map((e) => e.slice('workspaceContains:'.length));
        const hit = patterns.some((pattern) => (/[*?{[]/.test(pattern)
          ? (files || []).some((f) => compiled(pattern).test(f))
          : fs.existsSync(path.join(root, pattern))));
        if (hit) activate(ext, 'workspace contents');
      }
    }).catch(() => {});
  }
  return { extensions: [...state.extensions.values()].map((e) => ({ id: e.id, name: localize(e, e.packageJSON.displayName) || e.packageJSON.name })) };
};

handlers['document.open'] = async ({ uri, languageId, version, text }) => {
  const k = key(uri);
  let document = state.documents.get(k);
  if (document) {
    document._update(text, version);
  } else {
    document = new TextDocument(Uri.parse(uri), languageId, version, text);
    state.documents.set(k, document);
  }
  await activateByEvent(`onLanguage:${languageId}`);
  emitters.didOpenTextDocument.fire(document);
};

function changeDocument(document, text, version, dirty) {
  const whole = new Range(0, 0, document.lineCount - 1, document._lineText(document.lineCount - 1).length);
  const before = document._text.length;
  document._update(text, version);
  document.isDirty = dirty;
  emitters.didChangeTextDocument.fire({ document, reason: undefined, contentChanges: [{ range: whole, rangeOffset: 0, rangeLength: before, text }] });
}

handlers['document.change'] = ({ uri, version, text }) => {
  const document = state.documents.get(key(uri));
  if (document) changeDocument(document, text, version, true);
};

handlers['document.save'] = ({ uri }) => {
  const document = state.documents.get(key(uri));
  if (!document) return;
  document.isDirty = false;
  emitters.didSaveTextDocument.fire(document);
};

handlers['document.close'] = ({ uri }) => {
  const k = key(uri);
  const document = state.documents.get(k);
  if (!document) return;
  document.isClosed = true;
  state.documents.delete(k);
  state.editors.delete(k);
  if (state.activeEditor && state.activeEditor.document === document) { state.activeEditor = undefined; emitters.didChangeActiveTextEditor.fire(undefined); }
  emitters.didCloseTextDocument.fire(document);
};

handlers['editor.active'] = ({ uri, selections, options }) => {
  const document = uri ? state.documents.get(key(uri)) : undefined;
  const editor = document ? editorFor(document) : undefined;
  if (editor) {
    if (options) editor.options = { ...editor.options, ...options };
    if (selections && selections.length) editor.selections = selections.map((s) => new Selection(s.anchor.line, s.anchor.character, s.active.line, s.active.character));
  }
  if (editor !== state.activeEditor) {
    state.activeEditor = editor;
    emitters.didChangeActiveTextEditor.fire(editor);
    emitters.didChangeVisibleTextEditors.fire(editor ? [editor] : []);
    views.menuChanged();
  } else if (editor) {
    emitters.didChangeTextEditorSelection.fire({ textEditor: editor, selections: editor.selections, kind: undefined });
  }
};

handlers['configuration.change'] = ({ configuration }) => {
  state.config = configuration || {};
  emitters.didChangeConfiguration.fire({ affectsConfiguration: () => true });
  views.menuChanged();
};

handlers['theme.changed'] = ({ kind }) => {
  if (kind === state.themeKind) return;
  state.themeKind = kind;
  emitters.didChangeActiveColorTheme.fire({ kind });
};

handlers['fs.change'] = ({ paths }) => {
  for (const p of paths || []) {
    const exists = fs.existsSync(p);
    for (const watcher of state.watchers) {
      if (!matchesPattern(watcher.pattern, p)) continue;
      // The editor reports only that a path changed; a path that is gone was deleted.
      if (!exists) { if (!watcher.ignoreDeleteEvents) watcher.deleted.fire(Uri.file(p)); } else if (!watcher.ignoreChangeEvents) watcher.changed.fire(Uri.file(p));
    }
  }
};

handlers['terminal.closed'] = ({ id }) => {
  const terminal = state.terminals.get(id);
  if (!terminal) return;
  state.terminals.delete(id);
  emitters.didCloseTerminal.fire(terminal);
};

// ----------------------------------------------------------------- debug

function debugSession(info) {
  if (state.debugSessions.has(info.id)) return state.debugSessions.get(info.id);
  const session = {
    id: info.id, type: info.type, name: info.name, workspaceFolder: state.folders[0], configuration: info.configuration || {}, parentSession: undefined,
    customRequest: (command, args) => request('debug.customRequest', { session: info.id, command, arguments: args }),
    getDebugProtocolBreakpoint: async () => undefined,
  };
  state.debugSessions.set(info.id, session);
  return session;
}

/// Lets the extensions for a debug type fill in or veto a launch configuration.
handlers['debug.resolve'] = async ({ type, configuration }) => {
  await activateByEvent(`onDebugResolve:${type}`);
  await activateByEvent('onDebug');
  let config = configuration;
  const token = new CancellationTokenSource().token;
  for (const hook of ['resolveDebugConfiguration', 'resolveDebugConfigurationWithSubstitutedVariables']) {
    for (const entry of state.debugProviders) {
      if (entry.type !== type && entry.type !== '*') continue;
      if (typeof entry.provider[hook] !== 'function') continue;
      const result = await entry.provider[hook](state.folders[0], config, token);
      if (result === null || result === undefined) return null;
      config = result;
    }
  }
  return config;
};

/// The launch configurations extensions offer for a workspace with none of its own.
handlers['debug.configurations'] = async () => {
  await activateByEvent('onDebugInitialConfigurations');
  const out = [];
  const token = new CancellationTokenSource().token;
  for (const entry of state.debugProviders) {
    if (typeof entry.provider.provideDebugConfigurations !== 'function') continue;
    const found = await attempt('debug.configurations', () => entry.provider.provideDebugConfigurations(state.folders[0], token));
    for (const c of found || []) out.push(c);
  }
  return out;
};

/// How to start the debug adapter for a session: a program to run, or a socket.
handlers['debug.adapter'] = async ({ session, executable }) => {
  await activateByEvent(`onDebugResolve:${session.type}`);
  const s = debugSession(session);
  for (const entry of state.debugFactories) {
    if (entry.type !== session.type && entry.type !== '*') continue;
    const given = executable ? new classes.DebugAdapterExecutable(executable.command, executable.args, executable.options) : undefined;
    const descriptor = await entry.factory.createDebugAdapterDescriptor(s, given);
    if (!descriptor) continue;
    if (descriptor.port !== undefined) return { kind: 'server', port: descriptor.port, host: descriptor.host || '127.0.0.1' };
    if (descriptor.command) return { kind: 'executable', command: descriptor.command, args: descriptor.args || [], options: descriptor.options || {} };
    if (descriptor.implementation) throw new Error('This debugger runs inside the extension, which Utopia does not support.');
  }
  return null;
};

handlers['debug.event'] = ({ event, session, body }) => {
  const s = debugSession(session);
  if (event === 'started') { emitters.didStartDebugSession.fire(s); emitters.didChangeActiveDebugSession.fire(s); }
  else if (event === 'terminated') { state.debugSessions.delete(session.id); emitters.didTerminateDebugSession.fire(s); emitters.didChangeActiveDebugSession.fire(undefined); }
  else if (event === 'custom') emitters.didReceiveDebugSessionCustomEvent.fire({ session: s, event: body && body.event, body: body && body.body });
  views.menuChanged();
};

let ending;
/// How long an extension may take to finish before its things are cleared away regardless.
const PATIENCE = 2000;
/// Lets every extension finish what it has to, once, and then ends this process.
handlers.shutdown = () => {
  ending = ending || (async () => {
    views.freeze();
    await Promise.all([...state.extensions.values()].filter((ext) => ext.active).map(async (ext) => {
      const finished = attempt(`deactivate ${ext.id}`, () => ext.module && typeof ext.module.deactivate === 'function' && ext.module.deactivate());
      await Promise.race([finished, new Promise((resolve) => { setTimeout(resolve, PATIENCE); })]);
      for (const d of (ext.context && ext.context.subscriptions) || []) {
        await attempt(`dispose ${ext.id}`, () => { if (d && typeof d.dispose === 'function') d.dispose(); });
      }
    }));
    setTimeout(() => process.exit(0), 50);
    return true;
  })();
  return ending;
};

notify('ready', { node: process.version });
