// The value types of the `vscode` API (positions, ranges, URIs, completion
// items and so on), and the conversions between them and the plain JSON
// shapes of the language-server protocol, which is what Utopia speaks.
'use strict';

const nodePath = require('path');

// ---------------------------------------------------------------- basics

class Disposable {
  constructor(fn) { this._fn = fn; }
  dispose() { const fn = this._fn; this._fn = undefined; if (typeof fn === 'function') { try { fn(); } catch (e) { /* ignore */ } } }
  static from(...items) { return new Disposable(() => { for (const d of items) { if (d && typeof d.dispose === 'function') d.dispose(); } }); }
}

class EventEmitter {
  constructor() {
    this._listeners = new Set();
    this.event = (listener, thisArg, disposables) => {
      const entry = { listener, thisArg };
      this._listeners.add(entry);
      const d = new Disposable(() => this._listeners.delete(entry));
      if (Array.isArray(disposables)) disposables.push(d);
      return d;
    };
  }
  fire(value) {
    for (const entry of [...this._listeners]) {
      try { entry.listener.call(entry.thisArg, value); } catch (e) { process.stderr.write(`[event listener] ${e && e.stack || e}\n`); }
    }
  }
  dispose() { this._listeners.clear(); }
}

class CancellationTokenSource {
  constructor() {
    this._emitter = new EventEmitter();
    this.token = { isCancellationRequested: false, onCancellationRequested: this._emitter.event };
  }
  cancel() { if (!this.token.isCancellationRequested) { this.token.isCancellationRequested = true; this._emitter.fire(undefined); } }
  dispose() { this._emitter.dispose(); }
}

class CancellationError extends Error { constructor() { super('Canceled'); this.name = 'Canceled'; } }

class FileSystemError extends Error {
  constructor(messageOrUri, code = 'Unknown') {
    super(typeof messageOrUri === 'string' ? messageOrUri : (messageOrUri ? String(messageOrUri) : code));
    this.code = code; this.name = `${code} (FileSystemError)`;
  }
  static FileNotFound(m) { return new FileSystemError(m, 'FileNotFound'); }
  static FileExists(m) { return new FileSystemError(m, 'FileExists'); }
  static FileNotADirectory(m) { return new FileSystemError(m, 'FileNotADirectory'); }
  static FileIsADirectory(m) { return new FileSystemError(m, 'FileIsADirectory'); }
  static NoPermissions(m) { return new FileSystemError(m, 'NoPermissions'); }
  static Unavailable(m) { return new FileSystemError(m, 'Unavailable'); }
}

// ------------------------------------------------------------------- Uri

function encodePath(p) { return p.split('/').map((s) => encodeURIComponent(s).replace(/%40/g, '@').replace(/%2B/g, '+').replace(/%2C/g, ',').replace(/%3D/g, '=').replace(/%24/g, '$')).join('/'); }

class Uri {
  constructor(scheme, authority, path, query, fragment) {
    this.scheme = scheme || 'file'; this.authority = authority || ''; this.path = path || '';
    this.query = query || ''; this.fragment = fragment || '';
  }
  static file(p) { return new Uri('file', '', p.startsWith('/') ? p : '/' + p.replace(/\\/g, '/')); }
  static parse(value) {
    const m = /^(([^:/?#]+?):)?(\/\/([^/?#]*))?([^?#]*)(\?([^#]*))?(#(.*))?/.exec(String(value));
    if (!m) return new Uri('file', '', String(value));
    const decode = (s) => { try { return decodeURIComponent(s || ''); } catch (e) { return s || ''; } };
    return new Uri(m[2] || 'file', decode(m[4]), decode(m[5]), decode(m[7]), decode(m[9]));
  }
  static from(c) { return new Uri(c.scheme, c.authority, c.path, c.query, c.fragment); }
  static joinPath(base, ...segments) { return base.with({ path: nodePath.posix.join(base.path || '/', ...segments) }); }
  static isUri(thing) { return thing instanceof Uri || (!!thing && typeof thing.scheme === 'string' && typeof thing.path === 'string' && typeof thing.with === 'function'); }
  static revive(data) { return data instanceof Uri ? data : (data ? Uri.from(data) : data); }
  // A file's path on Windows is "/c:/folder/file", and what programs there
  // take is "c:\folder\file", which is what VS Code gives. On every other
  // system the two are the same.
  get fsPath() {
    if (process.platform !== 'win32' || this.scheme !== 'file') return this.path;
    let p = this.path;
    if (this.authority && p.length > 1) p = `//${this.authority}${p}`;
    else if (/^\/[A-Za-z]:/.test(p)) p = p[1].toLowerCase() + p.slice(2);
    return p.replace(/\//g, '\\');
  }
  with(change) {
    return new Uri(change.scheme !== undefined ? change.scheme : this.scheme, change.authority !== undefined ? change.authority : this.authority,
      change.path !== undefined ? change.path : this.path, change.query !== undefined ? change.query : this.query,
      change.fragment !== undefined ? change.fragment : this.fragment);
  }
  toString() {
    let out = this.scheme + ':';
    if (this.authority || this.scheme === 'file') out += '//' + this.authority;
    out += encodePath(this.path);
    if (this.query) out += '?' + encodeURIComponent(this.query).replace(/%3D/g, '=').replace(/%26/g, '&');
    if (this.fragment) out += '#' + encodeURIComponent(this.fragment);
    return out;
  }
  toJSON() { return { $mid: 1, scheme: this.scheme, authority: this.authority, path: this.path, query: this.query, fragment: this.fragment, fsPath: this.fsPath, external: this.toString() }; }
}

// ----------------------------------------------------- positions, ranges

class Position {
  constructor(line, character) { this.line = Math.max(0, line | 0); this.character = Math.max(0, character | 0); }
  static isPosition(o) { return o instanceof Position || (!!o && typeof o.line === 'number' && typeof o.character === 'number'); }
  compareTo(o) { return this.line !== o.line ? (this.line < o.line ? -1 : 1) : (this.character === o.character ? 0 : (this.character < o.character ? -1 : 1)); }
  isBefore(o) { return this.compareTo(o) < 0; }
  isBeforeOrEqual(o) { return this.compareTo(o) <= 0; }
  isAfter(o) { return this.compareTo(o) > 0; }
  isAfterOrEqual(o) { return this.compareTo(o) >= 0; }
  isEqual(o) { return this.compareTo(o) === 0; }
  translate(lineDeltaOrChange = 0, characterDelta = 0) {
    if (lineDeltaOrChange !== null && typeof lineDeltaOrChange === 'object') {
      return new Position(this.line + (lineDeltaOrChange.lineDelta || 0), this.character + (lineDeltaOrChange.characterDelta || 0));
    }
    return new Position(this.line + lineDeltaOrChange, this.character + characterDelta);
  }
  with(lineOrChange, character) {
    if (lineOrChange !== null && typeof lineOrChange === 'object') {
      return new Position(lineOrChange.line !== undefined ? lineOrChange.line : this.line, lineOrChange.character !== undefined ? lineOrChange.character : this.character);
    }
    return new Position(lineOrChange !== undefined ? lineOrChange : this.line, character !== undefined ? character : this.character);
  }
}

class Range {
  constructor(a, b, c, d) {
    let start; let end;
    if (typeof a === 'number') { start = new Position(a, b); end = new Position(c, d); } else { start = new Position(a.line, a.character); end = new Position(b.line, b.character); }
    if (start.isAfter(end)) { this.start = end; this.end = start; } else { this.start = start; this.end = end; }
  }
  static isRange(o) { return o instanceof Range || (!!o && Position.isPosition(o.start) && Position.isPosition(o.end)); }
  get isEmpty() { return this.start.isEqual(this.end); }
  get isSingleLine() { return this.start.line === this.end.line; }
  contains(o) { return Range.isRange(o) ? this.contains(o.start) && this.contains(o.end) : (new Position(o.line, o.character).isAfterOrEqual(this.start) && new Position(o.line, o.character).isBeforeOrEqual(this.end)); }
  isEqual(o) { return this.start.isEqual(o.start) && this.end.isEqual(o.end); }
  intersection(o) {
    const start = this.start.isAfter(o.start) ? this.start : o.start; const end = this.end.isBefore(o.end) ? this.end : o.end;
    return start.isAfter(end) ? undefined : new Range(start, end);
  }
  union(o) { return new Range(this.start.isBefore(o.start) ? this.start : o.start, this.end.isAfter(o.end) ? this.end : o.end); }
  with(startOrChange, end) {
    if (startOrChange && !Position.isPosition(startOrChange)) return new Range(startOrChange.start || this.start, startOrChange.end || this.end);
    return new Range(startOrChange || this.start, end || this.end);
  }
}

class Selection extends Range {
  constructor(a, b, c, d) {
    super(a, b, c, d);
    if (typeof a === 'number') { this.anchor = new Position(a, b); this.active = new Position(c, d); } else { this.anchor = new Position(a.line, a.character); this.active = new Position(b.line, b.character); }
  }
  get isReversed() { return this.anchor.isAfter(this.active); }
}

class Location { constructor(uri, rangeOrPosition) { this.uri = uri; this.range = Position.isPosition(rangeOrPosition) && !Range.isRange(rangeOrPosition) ? new Range(rangeOrPosition, rangeOrPosition) : rangeOrPosition; } }

// ------------------------------------------------------- text and markup

class MarkdownString {
  constructor(value = '', supportThemeIcons = false) { this.value = value; this.supportThemeIcons = supportThemeIcons; this.isTrusted = false; this.supportHtml = false; }
  appendText(t) { this.value += String(t).replace(/[\\`*_{}[\]()#+\-!~]/g, '\\$&'); return this; }
  appendMarkdown(t) { this.value += t; return this; }
  appendCodeblock(code, language = '') { this.value += `\n\`\`\`${language}\n${code}\n\`\`\`\n`; return this; }
}

class SnippetString {
  constructor(value = '') { this.value = value; }
  appendText(t) { this.value += String(t).replace(/[$}\\]/g, '\\$&'); return this; }
  appendTabstop(n = 0) { this.value += '$' + n; return this; }
  appendPlaceholder(value, n = 1) { this.value += '${' + n + ':' + (typeof value === 'function' ? '' : value) + '}'; return this; }
  appendChoice(values, n = 1) { this.value += '${' + n + '|' + values.join(',') + '|}'; return this; }
  appendVariable(name, def) { this.value += '${' + name + (def ? ':' + def : '') + '}'; return this; }
}

class TextEdit {
  constructor(range, newText) { this.range = range; this.newText = newText; }
  static replace(range, newText) { return new TextEdit(range, newText); }
  static insert(position, newText) { return new TextEdit(new Range(position, position), newText); }
  static delete(range) { return new TextEdit(range, ''); }
  static setEndOfLine(eol) { const e = new TextEdit(new Range(0, 0, 0, 0), ''); e.newEol = eol; return e; }
}

class SnippetTextEdit {
  constructor(range, snippet) { this.range = range; this.snippet = snippet; }
  static replace(range, snippet) { return new SnippetTextEdit(range, snippet); }
  static insert(position, snippet) { return new SnippetTextEdit(new Range(position, position), snippet); }
}

class WorkspaceEdit {
  constructor() { this._ops = []; }
  replace(uri, range, newText) { this._ops.push({ kind: 'text', uri, edit: new TextEdit(range, newText) }); }
  insert(uri, position, newText) { this.replace(uri, new Range(position, position), newText); }
  delete(uri, range) { this.replace(uri, range, ''); }
  has(uri) { return this._ops.some((o) => o.kind === 'text' && String(o.uri) === String(uri)); }
  set(uri, edits) {
    this._ops = this._ops.filter((o) => !(o.kind === 'text' && String(o.uri) === String(uri)));
    for (const e of edits || []) {
      const edit = Array.isArray(e) ? e[0] : e;
      if (edit && edit.snippet) this._ops.push({ kind: 'text', uri, edit: new TextEdit(edit.range, edit.snippet.value) });
      else if (edit) this._ops.push({ kind: 'text', uri, edit });
    }
  }
  get(uri) { return this._ops.filter((o) => o.kind === 'text' && String(o.uri) === String(uri)).map((o) => o.edit); }
  createFile(uri, options) { this._ops.push({ kind: 'create', uri, options }); }
  deleteFile(uri, options) { this._ops.push({ kind: 'delete', uri, options }); }
  renameFile(oldUri, newUri, options) { this._ops.push({ kind: 'rename', oldUri, newUri, options }); }
  entries() {
    const map = new Map();
    for (const o of this._ops) { if (o.kind !== 'text') continue; const k = String(o.uri); if (!map.has(k)) map.set(k, [o.uri, []]); map.get(k)[1].push(o.edit); }
    return [...map.values()];
  }
  get size() { return this.entries().length + this._ops.filter((o) => o.kind !== 'text').length; }
}

// ------------------------------------------------------------ diagnostics

const DiagnosticSeverity = { Error: 0, Warning: 1, Information: 2, Hint: 3 };
const DiagnosticTag = { Unnecessary: 1, Deprecated: 2 };
class DiagnosticRelatedInformation { constructor(location, message) { this.location = location; this.message = message; } }
class Diagnostic {
  constructor(range, message, severity = DiagnosticSeverity.Error) { this.range = range; this.message = message; this.severity = severity; }
}

// ----------------------------------------------------- language features

const CompletionItemKind = { Text: 0, Method: 1, Function: 2, Constructor: 3, Field: 4, Variable: 5, Class: 6, Interface: 7, Module: 8, Property: 9, Unit: 10, Value: 11, Enum: 12, Keyword: 13, Snippet: 14, Color: 15, File: 16, Reference: 17, Folder: 18, EnumMember: 19, Constant: 20, Struct: 21, Event: 22, Operator: 23, TypeParameter: 24, User: 25, Issue: 26 };
const CompletionItemTag = { Deprecated: 1 };
const CompletionTriggerKind = { Invoke: 0, TriggerCharacter: 1, TriggerForIncompleteCompletions: 2 };
class CompletionItem { constructor(label, kind) { this.label = label; this.kind = kind; } }
class CompletionList { constructor(items = [], isIncomplete = false) { this.items = items; this.isIncomplete = isIncomplete; } }
class InlineCompletionItem { constructor(insertText, range, command) { this.insertText = insertText; this.range = range; this.command = command; } }
class InlineCompletionList { constructor(items) { this.items = items; } }
const InlineCompletionTriggerKind = { Invoke: 0, Automatic: 1 };

class Hover { constructor(contents, range) { this.contents = Array.isArray(contents) ? contents : [contents]; this.range = range; } }

class VerboseHover extends Hover { constructor(contents, range, canIncreaseVerbosity, canDecreaseVerbosity) { super(contents, range); this.canIncreaseVerbosity = canIncreaseVerbosity; this.canDecreaseVerbosity = canDecreaseVerbosity; } }
class MultiDocumentHighlight { constructor(uri, highlights) { this.uri = uri; this.highlights = highlights; } }
class NotebookEdit {
  constructor(range, newCells) { this.range = range; this.newCells = newCells; }
  static replaceCells(range, newCells) { return new NotebookEdit(range, newCells); }
  static insertCells(index, newCells) { return new NotebookEdit({ start: index, end: index }, newCells); }
  static deleteCells(range) { return new NotebookEdit(range, []); }
  static updateCellMetadata(index, metadata) { const e = new NotebookEdit({ start: index, end: index }, []); e.newCellMetadata = metadata; return e; }
  static updateNotebookMetadata(metadata) { const e = new NotebookEdit({ start: 0, end: 0 }, []); e.newNotebookMetadata = metadata; return e; }
}
class DebugThread { constructor(session, threadId) { this.session = session; this.threadId = threadId; } }
class DebugStackFrame { constructor(session, threadId, frameId) { this.session = session; this.threadId = threadId; this.frameId = frameId; } }
class DebugVisualization { constructor(name) { this.name = name; } }
class TerminalShellExecutionCommandLineConfidence {}
class LanguageModelTextPart { constructor(value) { this.value = value; } }
class LanguageModelToolResult { constructor(content) { this.content = content; } }
class LanguageModelChatMessage { constructor(role, content, name) { this.role = role; this.content = content; this.name = name; } static User(c, n) { return new LanguageModelChatMessage(1, c, n); } static Assistant(c, n) { return new LanguageModelChatMessage(2, c, n); } }
class ChatResponseMarkdownPart { constructor(value) { this.value = value; } }
class FileCoverage { constructor(uri, statementCoverage) { this.uri = uri; this.statementCoverage = statementCoverage; } }
class TestCoverageCount { constructor(covered, total) { this.covered = covered; this.total = total; } }
class InlineEdit { constructor(text, range) { this.text = text; this.range = range; } }

const SymbolKind = { File: 0, Module: 1, Namespace: 2, Package: 3, Class: 4, Method: 5, Property: 6, Field: 7, Constructor: 8, Enum: 9, Interface: 10, Function: 11, Variable: 12, Constant: 13, String: 14, Number: 15, Boolean: 16, Array: 17, Object: 18, Key: 19, Null: 20, EnumMember: 21, Struct: 22, Event: 23, Operator: 24, TypeParameter: 25 };
const SymbolTag = { Deprecated: 1 };
class SymbolInformation {
  constructor(name, kind, a, b, c) {
    this.name = name; this.kind = kind;
    if (typeof a === 'string' || a === undefined) { this.containerName = a; this.location = b instanceof Location ? b : new Location(c, b); } else if (a instanceof Location) { this.location = a; this.containerName = b; } else { this.location = new Location(b, a); this.containerName = c; }
  }
}
class DocumentSymbol {
  constructor(name, detail, kind, range, selectionRange) { this.name = name; this.detail = detail; this.kind = kind; this.range = range; this.selectionRange = selectionRange; this.children = []; }
}

class CodeActionKind {
  constructor(value) { this.value = value; }
  append(part) { return new CodeActionKind(this.value ? `${this.value}.${part}` : part); }
  contains(other) { return this.value === other.value || other.value.startsWith(this.value + '.') || this.value === ''; }
  intersects(other) { return this.contains(other) || other.contains(this); }
}
CodeActionKind.Empty = new CodeActionKind('');
CodeActionKind.QuickFix = new CodeActionKind('quickfix');
CodeActionKind.Refactor = new CodeActionKind('refactor');
CodeActionKind.RefactorExtract = new CodeActionKind('refactor.extract');
CodeActionKind.RefactorInline = new CodeActionKind('refactor.inline');
CodeActionKind.RefactorMove = new CodeActionKind('refactor.move');
CodeActionKind.RefactorRewrite = new CodeActionKind('refactor.rewrite');
CodeActionKind.Source = new CodeActionKind('source');
CodeActionKind.SourceOrganizeImports = new CodeActionKind('source.organizeImports');
CodeActionKind.SourceFixAll = new CodeActionKind('source.fixAll');
CodeActionKind.Notebook = new CodeActionKind('notebook');
const CodeActionTriggerKind = { Invoke: 1, Automatic: 2 };
class CodeAction { constructor(title, kind) { this.title = title; this.kind = kind; } }
class CodeLens { constructor(range, command) { this.range = range; this.command = command; } get isResolved() { return !!this.command; } }

class ParameterInformation { constructor(label, documentation) { this.label = label; this.documentation = documentation; } }
class SignatureInformation { constructor(label, documentation) { this.label = label; this.documentation = documentation; this.parameters = []; } }
class SignatureHelp { constructor() { this.signatures = []; this.activeSignature = 0; this.activeParameter = 0; } }
const SignatureHelpTriggerKind = { Invoke: 1, TriggerCharacter: 2, ContentChange: 3 };

const DocumentHighlightKind = { Text: 0, Read: 1, Write: 2 };
class DocumentHighlight { constructor(range, kind = DocumentHighlightKind.Text) { this.range = range; this.kind = kind; } }
class DocumentLink { constructor(range, target) { this.range = range; this.target = target; } }
class Color { constructor(red, green, blue, alpha) { this.red = red; this.green = green; this.blue = blue; this.alpha = alpha; } }
class ColorInformation { constructor(range, color) { this.range = range; this.color = color; } }
class ColorPresentation { constructor(label) { this.label = label; } }
class FoldingRangeKind { constructor(value) { this.value = value; } }
FoldingRangeKind.Comment = 1; FoldingRangeKind.Imports = 2; FoldingRangeKind.Region = 3;
class FoldingRange { constructor(start, end, kind) { this.start = start; this.end = end; this.kind = kind; } }
class SelectionRange { constructor(range, parent) { this.range = range; this.parent = parent; } }
class CallHierarchyItem { constructor(kind, name, detail, uri, range, selectionRange) { Object.assign(this, { kind, name, detail, uri, range, selectionRange }); } }
class CallHierarchyIncomingCall { constructor(from, fromRanges) { this.from = from; this.fromRanges = fromRanges; } }
class CallHierarchyOutgoingCall { constructor(to, fromRanges) { this.to = to; this.fromRanges = fromRanges; } }
class TypeHierarchyItem { constructor(kind, name, detail, uri, range, selectionRange) { Object.assign(this, { kind, name, detail, uri, range, selectionRange }); } }
class SemanticTokensLegend { constructor(tokenTypes, tokenModifiers = []) { this.tokenTypes = tokenTypes; this.tokenModifiers = tokenModifiers; } }
class SemanticTokens { constructor(data, resultId) { this.data = data; this.resultId = resultId; } }
class SemanticTokensEdit { constructor(start, deleteCount, data) { this.start = start; this.deleteCount = deleteCount; this.data = data; } }
class SemanticTokensEdits { constructor(edits, resultId) { this.edits = edits; this.resultId = resultId; } }
class SemanticTokensBuilder {
  constructor(legend) { this._legend = legend; this._data = []; this._prevLine = 0; this._prevChar = 0; }
  push(a, b, c, d, e) {
    let line; let char; let length; let type; let mods = 0;
    if (typeof a === 'number') { line = a; char = b; length = c; type = d; mods = e || 0; } else {
      line = a.start.line; char = a.start.character; length = a.end.character - a.start.character;
      type = this._legend ? this._legend.tokenTypes.indexOf(b) : 0;
      for (const m of c || []) { const i = this._legend ? this._legend.tokenModifiers.indexOf(m) : -1; if (i >= 0) mods |= (1 << i); }
    }
    const dl = line - this._prevLine; const dc = dl === 0 ? char - this._prevChar : char;
    this._data.push(dl, dc, length, type, mods); this._prevLine = line; this._prevChar = char;
  }
  build(resultId) { return new SemanticTokens(new Uint32Array(this._data), resultId); }
}
const InlayHintKind = { Type: 1, Parameter: 2 };
class InlayHintLabelPart { constructor(value) { this.value = value; } }
class InlayHint { constructor(position, label, kind) { this.position = position; this.label = label; this.kind = kind; } }
class InlineValueText { constructor(range, text) { this.range = range; this.text = text; } }
class InlineValueVariableLookup { constructor(range, variableName, caseSensitiveLookup = true) { Object.assign(this, { range, variableName, caseSensitiveLookup }); } }
class InlineValueEvaluatableExpression { constructor(range, expression) { this.range = range; this.expression = expression; } }
class EvaluatableExpression { constructor(range, expression) { this.range = range; this.expression = expression; } }
class LinkedEditingRanges { constructor(ranges, wordPattern) { this.ranges = ranges; this.wordPattern = wordPattern; } }
class DocumentDropOrPasteEditKind {
  constructor(value) { this.value = value; }
  append(...parts) { return new DocumentDropOrPasteEditKind([this.value, ...parts].filter(Boolean).join('.')); }
  contains(other) { return this.value === '' || this.value === other.value || other.value.startsWith(this.value + '.'); }
  intersects(other) { return this.contains(other) || other.contains(this); }
}
DocumentDropOrPasteEditKind.Empty = new DocumentDropOrPasteEditKind('');
DocumentDropOrPasteEditKind.Text = new DocumentDropOrPasteEditKind('text');
DocumentDropOrPasteEditKind.TextUpdateImports = new DocumentDropOrPasteEditKind('text.updateImports');
class DocumentDropEdit { constructor(insertText) { this.insertText = insertText; } }
class DocumentPasteEdit { constructor(insertText, title, kind) { this.insertText = insertText; this.title = title; this.kind = kind; } }
class LanguageStatusSeverity {}
LanguageStatusSeverity.Information = 0; LanguageStatusSeverity.Warning = 1; LanguageStatusSeverity.Error = 2;

// ------------------------------------------------------------ everything else

class RelativePattern {
  constructor(base, pattern) {
    this.pattern = pattern;
    if (typeof base === 'string') { this.baseUri = Uri.file(base); this.base = base; } else if (base && base.uri) { this.baseUri = base.uri; this.base = base.uri.fsPath; } else { this.baseUri = base; this.base = base ? base.fsPath : ''; }
  }
}
class ThemeColor { constructor(id) { this.id = id; } }
class ThemeIcon { constructor(id, color) { this.id = id; this.color = color; } }
ThemeIcon.File = new ThemeIcon('file'); ThemeIcon.Folder = new ThemeIcon('folder');
class TreeItem { constructor(labelOrUri, collapsibleState = 0) { if (Uri.isUri(labelOrUri)) this.resourceUri = labelOrUri; else this.label = labelOrUri; this.collapsibleState = collapsibleState; } }
class Breakpoint { constructor(enabled = true, condition, hitCondition, logMessage) { Object.assign(this, { enabled, condition, hitCondition, logMessage, id: Math.random().toString(36).slice(2) }); } }
class SourceBreakpoint extends Breakpoint { constructor(location, ...rest) { super(...rest); this.location = location; } }
class FunctionBreakpoint extends Breakpoint { constructor(functionName, ...rest) { super(...rest); this.functionName = functionName; } }
class DebugAdapterExecutable { constructor(command, args = [], options) { this.command = command; this.args = args; this.options = options; } }
class DebugAdapterServer { constructor(port, host) { this.port = port; this.host = host; } }
class DebugAdapterNamedPipeServer { constructor(path) { this.path = path; } }
class DebugAdapterInlineImplementation { constructor(implementation) { this.implementation = implementation; } }
class ShellExecution { constructor(a, b, c) { if (Array.isArray(b)) { this.command = a; this.args = b; this.options = c; } else { this.commandLine = a; this.options = b; } } }
class ProcessExecution { constructor(process, a, b) { this.process = process; if (Array.isArray(a)) { this.args = a; this.options = b; } else { this.args = []; this.options = a; } } }
class CustomExecution { constructor(callback) { this.callback = callback; } }
class TaskGroup { constructor(id, label) { this.id = id; this.label = label; } }
TaskGroup.Clean = new TaskGroup('clean', 'Clean'); TaskGroup.Build = new TaskGroup('build', 'Build'); TaskGroup.Rebuild = new TaskGroup('rebuild', 'Rebuild'); TaskGroup.Test = new TaskGroup('test', 'Test');
class Task {
  constructor(definition, scopeOrName, nameOrSource, sourceOrExecution, executionOrMatchers, matchers) {
    this.definition = definition;
    if (typeof scopeOrName === 'string') { this.name = scopeOrName; this.source = nameOrSource; this.execution = sourceOrExecution; this.problemMatchers = executionOrMatchers || []; } else { this.scope = scopeOrName; this.name = nameOrSource; this.source = sourceOrExecution; this.execution = executionOrMatchers; this.problemMatchers = matchers || []; }
    this.isBackground = false; this.presentationOptions = {}; this.runOptions = {};
  }
}
class TabInputText { constructor(uri) { this.uri = uri; } }
class TabInputTextDiff { constructor(original, modified) { this.original = original; this.modified = modified; } }
class TabInputCustom { constructor(uri, viewType) { this.uri = uri; this.viewType = viewType; } }
class TabInputWebview { constructor(viewType) { this.viewType = viewType; } }
class TabInputNotebook { constructor(uri, notebookType) { this.uri = uri; this.notebookType = notebookType; } }
class TabInputNotebookDiff { constructor(original, modified, notebookType) { Object.assign(this, { original, modified, notebookType }); } }
class TabInputTerminal {}
class NotebookRange { constructor(start, end) { this.start = start; this.end = end; } get isEmpty() { return this.start === this.end; } }
class NotebookCellData { constructor(kind, value, languageId) { this.kind = kind; this.value = value; this.languageId = languageId; } }
class NotebookData { constructor(cells) { this.cells = cells; } }
class NotebookCellOutputItem { constructor(data, mime) { this.data = data; this.mime = mime; } static text(v, mime = 'text/plain') { return new NotebookCellOutputItem(Buffer.from(String(v)), mime); } static json(v, mime = 'application/json') { return new NotebookCellOutputItem(Buffer.from(JSON.stringify(v)), mime); } static error(e) { return new NotebookCellOutputItem(Buffer.from(String(e)), 'application/vnd.code.notebook.error'); } }
class NotebookCellOutput { constructor(items, metadata) { this.items = items; this.metadata = metadata; } }
class QuickInputButtons {}
QuickInputButtons.Back = { iconPath: new ThemeIcon('arrow-left') };
class DataTransferItem { constructor(value) { this.value = value; } async asString() { return String(this.value); } asFile() { return undefined; } }
class DataTransfer { constructor() { this._m = new Map(); } get(mime) { return this._m.get(mime); } set(mime, value) { this._m.set(mime, value); } forEach(fn) { this._m.forEach((v, k) => fn(v, k, this)); } [Symbol.iterator]() { return this._m[Symbol.iterator](); } }
class TelemetryTrustedValue { constructor(value) { this.value = value; } }
class LanguageModelError extends Error {}
class TestRunRequest { constructor(include, exclude, profile) { Object.assign(this, { include, exclude, profile }); } }
class TestMessage { constructor(message) { this.message = message; } }
class TestTag { constructor(id) { this.id = id; } }
class FileDecoration { constructor(badge, tooltip, color) { Object.assign(this, { badge, tooltip, color }); } }
class TerminalLink { constructor(startIndex, length, tooltip) { Object.assign(this, { startIndex, length, tooltip }); } }
class TerminalProfile { constructor(options) { this.options = options; } }
class TextDocumentChangeReasonEnum {}

const enums = {
  StatusBarAlignment: { Left: 1, Right: 2 },
  ViewColumn: { Active: -1, Beside: -2, One: 1, Two: 2, Three: 3, Four: 4, Five: 5, Six: 6, Seven: 7, Eight: 8, Nine: 9 },
  TextEditorRevealType: { Default: 0, InCenter: 1, InCenterIfOutsideViewport: 2, AtTop: 3 },
  TextEditorCursorStyle: { Line: 1, Block: 2, Underline: 3, LineThin: 4, BlockOutline: 5, UnderlineThin: 6 },
  TextEditorLineNumbersStyle: { Off: 0, On: 1, Relative: 2, Interval: 3 },
  TextEditorSelectionChangeKind: { Keyboard: 1, Mouse: 2, Command: 3 },
  DecorationRangeBehavior: { OpenOpen: 0, ClosedClosed: 1, OpenClosed: 2, ClosedOpen: 3 },
  OverviewRulerLane: { Left: 1, Center: 2, Right: 4, Full: 7 },
  EndOfLine: { LF: 1, CRLF: 2 },
  TextDocumentSaveReason: { Manual: 1, AfterDelay: 2, FocusOut: 3 },
  TextDocumentChangeReason: { Undo: 1, Redo: 2 },
  ConfigurationTarget: { Global: 1, Workspace: 2, WorkspaceFolder: 3 },
  ProgressLocation: { SourceControl: 1, Window: 10, Notification: 15 },
  FileType: { Unknown: 0, File: 1, Directory: 2, SymbolicLink: 64 },
  FileChangeType: { Changed: 1, Created: 2, Deleted: 3 },
  FilePermission: { Readonly: 1 },
  ExtensionKind: { UI: 1, Workspace: 2 },
  ExtensionMode: { Production: 1, Development: 2, Test: 3 },
  UIKind: { Desktop: 1, Web: 2 },
  LogLevel: { Off: 0, Trace: 1, Debug: 2, Info: 3, Warning: 4, Error: 5 },
  ColorThemeKind: { Light: 1, Dark: 2, HighContrast: 3, HighContrastLight: 4 },
  TreeItemCollapsibleState: { None: 0, Collapsed: 1, Expanded: 2 },
  TreeItemCheckboxState: { Unchecked: 0, Checked: 1 },
  QuickPickItemKind: { Separator: -1, Default: 0 },
  InputBoxValidationSeverity: { Info: 1, Warning: 2, Error: 3 },
  IndentAction: { None: 0, Indent: 1, IndentOutdent: 2, Outdent: 3 },
  SyntaxTokenType: { Other: 0, Comment: 1, String: 2, RegEx: 3 },
  TaskScope: { Global: 1, Workspace: 2 },
  TaskRevealKind: { Always: 1, Silent: 2, Never: 3 },
  TaskPanelKind: { Shared: 1, Dedicated: 2, New: 3 },
  ShellQuoting: { Escape: 1, Strong: 2, Weak: 3 },
  DebugConfigurationProviderTriggerKind: { Initial: 1, Dynamic: 2 },
  DebugConsoleMode: { Separate: 0, MergeWithParent: 1 },
  NotebookCellKind: { Markup: 1, Code: 2 },
  NotebookEditorRevealType: { Default: 0, InCenter: 1, InCenterIfOutsideViewport: 2, AtTop: 3 },
  NotebookCellStatusBarAlignment: { Left: 1, Right: 2 },
  NotebookControllerAffinity: { Default: 1, Preferred: 2 },
  CommentMode: { Editing: 0, Preview: 1 },
  CommentThreadCollapsibleState: { Collapsed: 0, Expanded: 1 },
  CommentThreadState: { Unresolved: 0, Resolved: 1 },
  TestRunProfileKind: { Run: 1, Debug: 2, Coverage: 3 },
  TerminalLocation: { Panel: 1, Editor: 2 },
  TerminalExitReason: { Unknown: 0, Shutdown: 1, Process: 2, User: 3, Extension: 4 },
  EnvironmentVariableMutatorType: { Replace: 1, Append: 2, Prepend: 3 },
  ExtensionRuntime: { Node: 1, Webworker: 2 },
  LanguageModelChatMessageRole: { User: 1, Assistant: 2 },
  DocumentPasteTriggerKind: { Automatic: 0, PasteAs: 1 },
  PartialAcceptTriggerKind: { Unknown: 0, Word: 1, Line: 2, Suggest: 3 },
  InlineCompletionEndOfLifeReasonKind: { Accepted: 0, Rejected: 1, Ignored: 2 },
  TextEditorChangeKind: { Addition: 1, Deletion: 2, Modification: 3 },
  TestResultState: { Queued: 1, Running: 2, Passed: 3, Failed: 4, Skipped: 5, Errored: 6 },
  ChatResultFeedbackKind: { Unhelpful: 0, Helpful: 1 },
  LanguageModelChatToolMode: { Auto: 1, Required: 2 },
  SpeechToTextStatus: { Started: 1, Recognizing: 2, Recognized: 3, Stopped: 4, Error: 5 },
  TerminalOutputAnchor: { Top: 0, Bottom: 1 },
  ChatLocation: { Panel: 1, Terminal: 2, Notebook: 3, Editor: 4 },
  CodeActionTriggerKind, CompletionItemKind, CompletionItemTag, CompletionTriggerKind, DiagnosticSeverity, DiagnosticTag,
  DocumentHighlightKind, InlayHintKind, InlineCompletionTriggerKind, SignatureHelpTriggerKind, SymbolKind, SymbolTag,
};

// ------------------------------------------- to and from protocol shapes

const lsp = {
  position: (p) => ({ line: p.line, character: p.character }),
  range: (r) => (r ? { start: lsp.position(r.start), end: lsp.position(r.end) } : undefined),
  toPosition: (p) => new Position(p.line, p.character),
  toRange: (r) => new Range(r.start.line, r.start.character, r.end.line, r.end.character),
  uri: (u) => (typeof u === 'string' ? u : u.toString()),

  markup(value) {
    if (value === undefined || value === null) return undefined;
    if (typeof value === 'string') return value;
    if (Array.isArray(value)) return value.map(lsp.markup).filter(Boolean).join('\n\n');
    if (typeof value.language === 'string' && typeof value.value === 'string') return '```' + value.language + '\n' + value.value + '\n```';
    if (typeof value.value === 'string') return value.value;
    return String(value);
  },
  documentation(value) {
    const text = lsp.markup(value);
    if (text === undefined) return undefined;
    return typeof value === 'string' ? value : { kind: 'markdown', value: text };
  },

  location(l) {
    if (!l) return undefined;
    if (l.targetUri) {
      return { targetUri: lsp.uri(l.targetUri), targetRange: lsp.range(l.targetRange), targetSelectionRange: lsp.range(l.targetSelectionRange || l.targetRange), originSelectionRange: lsp.range(l.originSelectionRange) };
    }
    if (!l.uri || !l.range) return undefined;
    return { uri: lsp.uri(l.uri), range: lsp.range(l.range) };
  },
  locations(value) {
    if (!value) return [];
    return (Array.isArray(value) ? value : [value]).map(lsp.location).filter(Boolean);
  },

  diagnostic(d) {
    const out = { range: lsp.range(d.range), message: String(d.message), severity: (d.severity === undefined ? 0 : d.severity) + 1 };
    if (d.source) out.source = d.source;
    if (d.code !== undefined && d.code !== null) out.code = typeof d.code === 'object' ? d.code.value : d.code;
    if (d.tags) out.tags = d.tags;
    if (d.relatedInformation) out.relatedInformation = d.relatedInformation.map((r) => ({ location: lsp.location(r.location), message: r.message })).filter((r) => r.location);
    return out;
  },
  toDiagnostic(d) {
    const out = new Diagnostic(lsp.toRange(d.range), d.message, (d.severity || 1) - 1);
    out.source = d.source; out.code = d.code; out.tags = d.tags;
    return out;
  },

  textEdit: (e) => ({ range: lsp.range(e.range), newText: e.newText !== undefined ? e.newText : (e.snippet ? e.snippet.value : '') }),
  textEdits: (list) => (Array.isArray(list) ? list.filter((e) => e && e.range).map(lsp.textEdit) : undefined),

  workspaceEdit(edit) {
    if (!edit) return undefined;
    const changes = [];
    const byUri = new Map();
    for (const op of edit._ops || []) {
      if (op.kind === 'text') {
        const key = lsp.uri(op.uri);
        if (!byUri.has(key)) { const entry = { textDocument: { uri: key, version: null }, edits: [] }; byUri.set(key, entry); changes.push(entry); }
        byUri.get(key).edits.push(lsp.textEdit(op.edit));
      } else if (op.kind === 'create') {
        changes.push({ kind: 'create', uri: lsp.uri(op.uri), options: op.options });
      } else if (op.kind === 'delete') {
        changes.push({ kind: 'delete', uri: lsp.uri(op.uri), options: op.options });
      } else if (op.kind === 'rename') {
        changes.push({ kind: 'rename', oldUri: lsp.uri(op.oldUri), newUri: lsp.uri(op.newUri), options: op.options });
      }
    }
    return { documentChanges: changes };
  },

  symbol(s) {
    if (s.location) {
      return { name: s.name, kind: (s.kind || 0) + 1, containerName: s.containerName, location: lsp.location(s.location), tags: s.tags };
    }
    return { name: s.name || '', detail: s.detail || '', kind: (s.kind || 0) + 1, tags: s.tags, range: lsp.range(s.range), selectionRange: lsp.range(s.selectionRange || s.range), children: (s.children || []).map(lsp.symbol) };
  },

  signatureHelp(h) {
    if (!h) return undefined;
    return {
      activeSignature: h.activeSignature, activeParameter: h.activeParameter,
      signatures: (h.signatures || []).map((s) => ({
        label: s.label, documentation: lsp.documentation(s.documentation), activeParameter: s.activeParameter,
        parameters: (s.parameters || []).map((p) => ({ label: p.label, documentation: lsp.documentation(p.documentation) })),
      })),
    };
  },
};

module.exports = {
  lsp, enums,
  classes: {
    Disposable, EventEmitter, CancellationTokenSource, CancellationError, FileSystemError, Uri, Position, Range, Selection, Location,
    MarkdownString, SnippetString, TextEdit, SnippetTextEdit, WorkspaceEdit, Diagnostic, DiagnosticRelatedInformation,
    CompletionItem, CompletionList, InlineCompletionItem, InlineCompletionList, Hover, VerboseHover, MultiDocumentHighlight,
    NotebookEdit, DebugThread, DebugStackFrame, DebugVisualization, TerminalShellExecutionCommandLineConfidence,
    LanguageModelTextPart, LanguageModelToolResult, LanguageModelChatMessage, ChatResponseMarkdownPart, FileCoverage,
    TestCoverageCount, InlineEdit, SymbolInformation, DocumentSymbol,
    CodeActionKind, CodeAction, CodeLens, ParameterInformation, SignatureInformation, SignatureHelp, DocumentHighlight,
    DocumentLink, Color, ColorInformation, ColorPresentation, FoldingRangeKind, FoldingRange, SelectionRange,
    CallHierarchyItem, CallHierarchyIncomingCall, CallHierarchyOutgoingCall, TypeHierarchyItem, SemanticTokensLegend,
    SemanticTokens, SemanticTokensEdit, SemanticTokensEdits, SemanticTokensBuilder, InlayHintLabelPart, InlayHint,
    InlineValueText, InlineValueVariableLookup, InlineValueEvaluatableExpression, EvaluatableExpression, LinkedEditingRanges,
    DocumentDropEdit, DocumentPasteEdit, DocumentDropOrPasteEditKind, LanguageStatusSeverity, RelativePattern, ThemeColor, ThemeIcon, TreeItem, Breakpoint,
    SourceBreakpoint, FunctionBreakpoint, DebugAdapterExecutable, DebugAdapterServer, DebugAdapterNamedPipeServer,
    DebugAdapterInlineImplementation, ShellExecution, ProcessExecution, CustomExecution, TaskGroup, Task, TabInputText,
    TabInputTextDiff, TabInputCustom, TabInputWebview, TabInputNotebook, TabInputNotebookDiff, TabInputTerminal, NotebookRange,
    NotebookCellData, NotebookData, NotebookCellOutputItem, NotebookCellOutput, QuickInputButtons, DataTransferItem,
    DataTransfer, TelemetryTrustedValue, LanguageModelError, TestRunRequest, TestMessage, TestTag, FileDecoration,
    TerminalLink, TerminalProfile,
  },
};
