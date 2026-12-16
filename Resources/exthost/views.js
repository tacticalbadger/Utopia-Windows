// What extensions show for themselves: web pages in tabs (webview panels), web
// pages in side bars (webview views), diffs of their own documents, and the
// menu Utopia offers them in. host.js hands over its state and its wire.
//
// Utopia draws each of these in a pane. A pane outlives this process: when the
// extensions restart, or Utopia does, the pane asks for its page again with
// `webview.attach`, under the id it was given the first time.
'use strict';

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const { classes } = require('./types');
const when = require('./when');

const { Disposable, EventEmitter, Uri, CancellationTokenSource, TabInputText, TabInputTextDiff, TabInputWebview, TabInputTerminal } = classes;

/// The scheme web pages and their files are served under, by WebviewPane.swift.
const SCHEME = 'utopia-webview';

// ------------------------------------------------------------- messages

// Messages are JSON; buffers inside them travel as base64 under this key. The
// page's half of this is in WebviewPane.swift.
const BYTES = '$utopia.bytes';

function encode(value) {
  const text = JSON.stringify(value, function replace(name, converted) {
    const raw = this[name];
    if (raw instanceof ArrayBuffer) return { [BYTES]: Buffer.from(raw).toString('base64'), type: 'ArrayBuffer' };
    if (ArrayBuffer.isView(raw)) {
      const type = Buffer.isBuffer(raw) ? 'Uint8Array' : raw.constructor.name;
      return { [BYTES]: Buffer.from(raw.buffer, raw.byteOffset, raw.byteLength).toString('base64'), type };
    }
    return converted;
  });
  return text === undefined ? 'null' : text;
}

const VIEWS = { Uint8Array, Int8Array, Uint8ClampedArray, Uint16Array, Int16Array, Uint32Array, Int32Array, Float32Array, Float64Array, BigInt64Array, BigUint64Array, DataView };

function decode(text) {
  return JSON.parse(text, (name, value) => {
    if (!value || typeof value !== 'object' || typeof value[BYTES] !== 'string') return value;
    const bytes = Buffer.from(value[BYTES], 'base64');
    const buffer = bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength);
    return VIEWS[value.type] ? new VIEWS[value.type](buffer) : buffer;
  });
}

module.exports = function createViews(host) {
  const { state, handlers, emitters, notify, request, log, localize, activateByEvent, setting } = host;

  const surfaces = new Map();        // id → { webview, object, changed, disposed, … }
  const viewProviders = new Map();   // view id → { provider, ext }
  const viewWaiters = new Map();     // view id → [resolve]
  const serializers = new Map();     // view type → serializer
  const diffs = new Map();           // id → { left, right, title }
  const token = () => new CancellationTokenSource().token;

  // ------------------------------------------------------------- what is kept

  // The panels on screen and what their pages saved, so they can be shown
  // again after a restart. One file per workspace.
  let kept = {};
  let keptTimer = null;
  // Set once the extensions are told to finish. Pages they close from then on were not closed by the user.
  let frozen = false;
  const keptFile = () => path.join(state.env.workspaceStorage, 'webviews.json');
  function saveKept() {
    clearTimeout(keptTimer);
    keptTimer = null;
    try {
      fs.mkdirSync(path.dirname(keptFile()), { recursive: true });
      fs.writeFileSync(keptFile(), JSON.stringify(kept));
    } catch (e) { log(`[webviews] ${e.message}`); }
  }
  function keep(id, change) {
    if (frozen) return;
    kept[id] = { ...kept[id], ...change };
    if (!keptTimer) keptTimer = setTimeout(saveKept, 300);
  }
  function forget(id) {
    if (frozen || !(id in kept)) return;
    delete kept[id];
    if (!keptTimer) keptTimer = setTimeout(saveKept, 300);
  }

  /// `open` names the panes Utopia still has; whatever else was kept is dropped.
  function restoreKept(open) {
    try { kept = JSON.parse(fs.readFileSync(keptFile(), 'utf8')) || {}; } catch (e) { kept = {}; }
    const wanted = new Set(open || []);
    for (const id of Object.keys(kept)) if (!wanted.has(id)) forget(id);
  }

  /// Names the panes that have no page yet, so that their tabs read as they did
  /// before. Extensions know their own tabs by these names too.
  function nameWaiting(open) {
    const declared = [...state.extensions.values()].flatMap(contributedViews);
    for (const id of open || []) {
      const view = declared.find((v) => v.id === id);
      const title = (kept[id] && kept[id].title) || (view && view.name);
      if (title) notify('webview.title', { id, title });
      if (kept[id] && kept[id].icon) notify('webview.icon', { id, path: kept[id].icon });
    }
  }

  // ------------------------------------------------------------- web pages

  /// Pages of one extension share an origin, and no two extensions do.
  const originOf = (ext) => (ext ? ext.id : 'extension').toLowerCase().replace(/[^a-z0-9.-]/g, '-');

  function optionsToWire(options, ext) {
    const roots = options.localResourceRoots
      ? options.localResourceRoots.map((uri) => uri.fsPath)
      : [...state.folders.map((f) => f.uri.fsPath), ...(ext ? [ext.path] : [])];
    return { scripts: !!options.enableScripts, roots };
  }

  function createSurface(id, ext, options) {
    const received = new EventEmitter();
    const surface = { id, ext, received, changed: new EventEmitter(), disposed: new EventEmitter(), visible: false, active: false, column: 1, gone: false };
    let html = '';
    let current = options || {};
    surface.webview = {
      get options() { return current; },
      set options(value) { current = value || {}; if (!surface.gone) notify('webview.options', { id, ...optionsToWire(current, ext) }); },
      get html() { return html; },
      set html(value) {
        html = String(value);
        if (!surface.gone) notify('webview.html', { id, html, origin: originOf(ext), state: kept[id] && kept[id].state });
      },
      onDidReceiveMessage: received.event,
      postMessage: (message) => (surface.gone ? Promise.resolve(false) : request('webview.post', { id, message: encode(message) }).then(Boolean, () => false)),
      // A file on another computer (Windows) keeps that computer's name, after two slashes.
      asWebviewUri: (uri) => (uri.scheme === 'file' ? new Uri(SCHEME, originOf(ext), `/file${uri.authority ? `//${uri.authority}` : ''}${uri.path}`, uri.query, uri.fragment) : uri),
      get cspSource() { return `${SCHEME}:`; },
    };
    surfaces.set(id, surface);
    return surface;
  }

  /// Ends a surface once, whoever ended it: the user, the extension or a restart.
  function endSurface(surface) {
    if (!surface || surface.gone) return;
    surface.gone = true;
    surface.visible = false;
    surface.active = false;
    surfaces.delete(surface.id);
    surface.disposed.fire();
  }

  /// The picture for the theme in use: an extension may give one for dark and one for light.
  const iconPath = (icon) => {
    const light = state.themeKind === 1 || state.themeKind === 4;
    const one = icon && ((light ? icon.light || icon.dark : icon.dark || icon.light) || icon);
    return Uri.isUri(one) && one.scheme === 'file' ? one.fsPath : undefined;
  };

  function createPanelObject(surface, viewType, title, options) {
    const { id } = surface;
    let label = title; let icon;
    const showIcon = () => { keep(id, { icon: iconPath(icon) }); notify('webview.icon', { id, path: iconPath(icon) }); };
    surface.themeChanged = () => { if (icon && !surface.gone) showIcon(); };
    const alive = () => { if (surface.gone) throw new Error('Webview is disposed'); };
    const panel = {
      viewType, webview: surface.webview, options: options || {},
      get title() { return label; },
      set title(value) { alive(); label = String(value); keep(id, { title: label }); notify('webview.title', { id, title: label }); },
      get iconPath() { return icon; },
      set iconPath(value) { alive(); icon = value; showIcon(); },
      get visible() { return surface.visible; },
      get active() { return surface.active; },
      get viewColumn() { return surface.gone ? undefined : surface.column; },
      onDidChangeViewState: surface.changed.event,
      onDidDispose: surface.disposed.event,
      reveal(column, preserveFocus) { alive(); notify('webview.reveal', { id, column, preserveFocus: !!preserveFocus }); },
      dispose() { if (surface.gone) return; forget(id); endSurface(surface); notify('webview.dispose', { id }); },
    };
    surface.viewType = viewType;
    surface.object = panel;
    return panel;
  }

  function createWebviewPanel(ext, viewType, title, show, options) {
    const id = crypto.randomUUID();
    const column = show && typeof show === 'object' ? show.viewColumn : show;
    const preserveFocus = !!(show && typeof show === 'object' && show.preserveFocus);
    const surface = createSurface(id, ext, options);
    surface.visible = true;
    surface.active = !preserveFocus;
    if (column > 0) surface.column = column;
    keep(id, { viewType, title: String(title), extension: ext && ext.id });
    notify('webview.create', { id, title: String(title), column, preserveFocus, ...optionsToWire(options || {}, ext) });
    return createPanelObject(surface, viewType, String(title), options);
  }

  function registerWebviewViewProvider(ext, viewId, provider) {
    const entry = { provider, ext };
    viewProviders.set(viewId, entry);
    for (const resolve of viewWaiters.get(viewId) || []) resolve(entry);
    viewWaiters.delete(viewId);
    return new Disposable(() => { if (viewProviders.get(viewId) === entry) viewProviders.delete(viewId); });
  }

  /// The provider for a view. An extension may register it a moment after it starts.
  async function providerFor(viewId) {
    await activateByEvent(`onView:${viewId}`);
    if (viewProviders.has(viewId)) return viewProviders.get(viewId);
    return new Promise((resolve) => {
      viewWaiters.set(viewId, [...(viewWaiters.get(viewId) || []), resolve]);
      setTimeout(resolve, 3000);
    });
  }

  async function attachView(id, viewId, wanted) {
    const entry = await providerFor(viewId);
    if (!wanted()) return {};
    if (!entry) return { gone: true };
    const surface = createSurface(id, entry.ext, {});
    const declared = contributedViews(entry.ext).find((v) => v.id === viewId);
    let title = declared ? declared.name : undefined; let description; let badge;
    const push = () => notify('webview.title', { id, title: title || viewId });
    const view = {
      viewType: viewId, webview: surface.webview,
      get title() { return title; }, set title(value) { title = value; push(); },
      get description() { return description; }, set description(value) { description = value; },
      get badge() { return badge; }, set badge(value) { badge = value; },
      get visible() { return surface.visible; },
      onDidChangeVisibility: surface.changed.event,
      onDidDispose: surface.disposed.event,
      show(preserveFocus) { if (!surface.gone) notify('webview.reveal', { id, preserveFocus: !!preserveFocus }); },
    };
    surface.viewType = viewId;
    surface.object = view;
    surface.visible = true;
    push();
    const saved = kept[id] && kept[id].state;
    await entry.provider.resolveWebviewView(view, { state: saved === undefined ? undefined : JSON.parse(saved) }, token());
    return {};
  }

  async function attachPanel(id, wanted) {
    const saved = kept[id];
    if (!saved) return { gone: true };
    await activateByEvent(`onWebviewPanel:${saved.viewType}`);
    await host.started(saved.extension);
    if (!wanted()) return {};
    const serializer = serializers.get(saved.viewType);
    if (!serializer) { forget(id); return { gone: true }; }
    const ext = state.extensions.get(saved.extension);
    const surface = createSurface(id, ext, {});
    surface.visible = true;
    const panel = createPanelObject(surface, saved.viewType, saved.title, {});
    notify('webview.title', { id, title: saved.title });
    await serializer.deserializeWebviewPanel(panel, saved.state === undefined ? undefined : JSON.parse(saved.state));
    return {};
  }

  // The latest asking for each pane. One whose pane was closed while the
  // extension was starting comes to nothing, so that the next is answered.
  const asking = new Map();

  /// A pane is on screen and has no page: show it what it showed before.
  handlers['webview.attach'] = async ({ id, view }) => {
    if (surfaces.has(id)) return {};
    const mine = {};
    asking.set(id, mine);
    const wanted = () => asking.get(id) === mine;
    try {
      return await (view ? attachView(id, view, wanted) : attachPanel(id, wanted));
    } catch (e) {
      if (wanted()) endSurface(surfaces.get(id));
      throw e;
    } finally {
      if (wanted()) asking.delete(id);
    }
  };

  handlers['webview.message'] = ({ id, message }) => {
    const surface = surfaces.get(id);
    if (surface) surface.received.fire(decode(message));
  };

  handlers['webview.state'] = ({ id, visible, active, column }) => {
    const surface = surfaces.get(id);
    if (!surface) return;
    const before = `${surface.visible} ${surface.active} ${surface.column}`;
    Object.assign(surface, { visible, active, column: column || surface.column });
    if (active) state.context.set('activeWebviewPanelId', surface.viewType);
    else if (state.context.get('activeWebviewPanelId') === surface.viewType) state.context.delete('activeWebviewPanelId');
    if (before !== `${surface.visible} ${surface.active} ${surface.column}`) surface.changed.fire({ webviewPanel: surface.object });
  };

  handlers['webview.saveState'] = ({ id, state: saved }) => { if (surfaces.has(id)) keep(id, { state: saved }); };

  handlers['webview.disposed'] = ({ id }) => { asking.delete(id); forget(id); endSurface(surfaces.get(id)); };

  // ------------------------------------------------------------ open tabs

  // Utopia says which tabs are open where, and extensions read it as tabGroups.
  // Tab objects are kept from one report to the next, because extensions compare them.
  const tabs = new Map();
  const tabsChanged = new EventEmitter();
  const groupsChanged = new EventEmitter();
  const emptyGroup = { viewColumn: 1, isActive: true, activeTab: undefined, tabs: [] };
  let groups = [emptyGroup];

  function tabInput(kind, id) {
    if (kind === 'editor') return new TabInputText(Uri.file(id));
    if (kind === 'terminal') return new TabInputTerminal();
    if (kind === 'webview') { const known = surfaces.get(id) || kept[id]; return new TabInputWebview(`mainThreadWebview-${known ? known.viewType : ''}`); }
    if (kind === 'extensionDiff' && diffs.has(id)) { const d = diffs.get(id); return new TabInputTextDiff(d.left, d.right); }
    return undefined;
  }

  handlers['tabs.update'] = ({ groups: wire }) => {
    const opened = []; const changed = []; const present = new Set();
    groups = (wire || []).map((g, index) => {
      const group = { viewColumn: index + 1, isActive: !!g.active, activeTab: undefined, tabs: [] };
      for (const t of g.tabs) {
        const k = `${t.kind} ${t.id}`;
        present.add(k);
        let tab = tabs.get(k);
        const named = t.kind === 'webview' && !surfaces.has(t.id) && kept[t.id];
        const fields = { label: named ? named.title : t.label, isActive: !!t.active, isDirty: !!t.dirty };
        if (!tab) {
          tab = { ...fields, input: tabInput(t.kind, t.id), isPinned: false, isPreview: false, group };
          Object.defineProperty(tab, '_ref', { value: { kind: t.kind, id: t.id } });
          tabs.set(k, tab);
          opened.push(tab);
        } else {
          if (Object.keys(fields).some((name) => tab[name] !== fields[name]) || tab.group.viewColumn !== group.viewColumn) changed.push(tab);
          Object.assign(tab, fields, { group });
        }
        group.tabs.push(tab);
        if (t.active) group.activeTab = tab;
      }
      return group;
    });
    if (!groups.length) groups = [emptyGroup];
    const closed = [];
    for (const [k, tab] of tabs) if (!present.has(k)) { tabs.delete(k); closed.push(tab); if (tab._ref.kind === 'extensionDiff') diffs.delete(tab._ref.id); }
    if (opened.length || closed.length || changed.length) tabsChanged.fire({ opened, closed, changed });
    groupsChanged.fire({ opened: [], closed: [], changed: groups });
    menuChanged();
  };

  const activeGroup = () => groups.find((g) => g.isActive) || groups[0];
  const tabGroups = {
    get all() { return groups; },
    get activeTabGroup() { return activeGroup(); },
    onDidChangeTabs: tabsChanged.event,
    onDidChangeTabGroups: groupsChanged.event,
    close(target) {
      const list = (Array.isArray(target) ? target : [target]).flatMap((t) => (t && t.tabs ? t.tabs : [t])).filter((t) => t && t._ref);
      if (!list.length) return Promise.resolve(true);
      return request('tabs.close', { tabs: list.map((t) => t._ref) }).then(Boolean, () => false);
    },
  };

  // ---------------------------------------------------------------- diffs

  const textOf = async (uri) => (await host.openTextDocument(uri)).getText();

  async function pushDiff(id, show, read = textOf) {
    const { left, right, title } = diffs.get(id);
    const [before, after] = await Promise.all([read(left), read(right)]);
    if (diffs.has(id)) await request('diff.show', { id, title, name: path.basename(right.path), before, after, ...show });
  }

  async function showDiff(left, right, title, options) {
    const same = [...diffs].find(([, d]) => d.left.toString() === left.toString() && d.right.toString() === right.toString());
    const id = same ? same[0] : crypto.randomUUID();
    diffs.set(id, { left, right, title: title || `${path.basename(left.path)} ↔ ${path.basename(right.path)}` });
    const show = options && typeof options === 'object' ? options : { viewColumn: options };
    try {
      await pushDiff(id, { open: true, column: show.viewColumn, preserveFocus: !!show.preserveFocus, background: !!show.background }, host.currentText);
    } catch (e) {
      if (!same) diffs.delete(id);
      throw e;
    }
  }

  emitters.didChangeActiveColorTheme.event(() => { for (const surface of surfaces.values()) if (surface.themeChanged) surface.themeChanged(); });

  emitters.didChangeTextDocument.event(({ document }) => {
    const uri = document.uri.toString();
    for (const [id, d] of diffs) {
      if (d.left.toString() === uri || d.right.toString() === uri) pushDiff(id, {}).catch((e) => log(`[diff] ${e.message}`));
    }
  });

  // ----------------------------------------------------------------- menu

  /// The document or diff the user is looking at, for a menu item's condition.
  function activeResource() {
    const tab = activeGroup().activeTab;
    if (tab && tab.input instanceof TabInputTextDiff) return tab.input.modified;
    if (tab && tab.input instanceof TabInputText) return tab.input.uri;
    return state.activeEditor ? state.activeEditor.document.uri : undefined;
  }

  function contextValue(name) {
    if (state.context.has(name)) return state.context.get(name);
    if (name.startsWith('config.')) return setting(name.slice('config.'.length));
    const uri = activeResource();
    switch (name) {
      case 'isMac': return process.platform === 'darwin';
      case 'isLinux': return process.platform === 'linux';
      case 'isWindows': return process.platform === 'win32';
      case 'isWorkspaceTrusted': return true;
      case 'workspaceFolderCount': return state.folders.length;
      case 'resource': return uri && uri.toString();
      case 'resourceScheme': return uri && uri.scheme;
      case 'resourcePath': return uri && uri.fsPath;
      case 'resourceFilename': return uri && path.basename(uri.path);
      case 'resourceExtname': return uri && path.extname(uri.path);
      case 'resourceLangId': case 'editorLangId': return state.activeEditor && state.activeEditor.document.languageId;
      // A command may ask for the editor to have the keyboard or a selection. From a
      // menu or the palette it does not, so a file being open is enough.
      case 'editorIsOpen': case 'editorFocus': case 'editorTextFocus': case 'textInputFocus': case 'editorHasSelection': return !!state.activeEditor;
      case 'shellExecutionSupported': case 'processExecutionSupported': case 'customExecutionSupported': return true;
      case 'workbenchState': return 'folder';
      case 'inDebugMode': return state.debugSessions.size > 0;
      case 'debugType': return [...state.debugSessions.values()].map((s) => s.type).pop();
      case 'isInDiffEditor': return !!activeGroup().activeTab && activeGroup().activeTab.input instanceof TabInputTextDiff;
      default: return /^editorHas\w+Provider$/.test(name) ? !!state.activeEditor : undefined;
    }
  }
  const holds = (clause) => when(clause, contextValue, (e) => log(`[when] ${clause}: ${e.message}`));

  /// The web pages an extension declares for its side bars.
  function contributedViews(ext) {
    const contributes = (ext && ext.packageJSON.contributes) || {};
    const containers = Object.values(contributes.viewsContainers || {}).flat();
    const out = [];
    for (const [containerId, views] of Object.entries(contributes.views || {})) {
      const container = containers.find((c) => c && c.id === containerId);
      for (const view of Array.isArray(views) ? views : []) {
        if (!view || view.type !== 'webview') continue;
        const name = localize(ext, view.name) || view.id;
        const holder = container ? localize(ext, container.title) : '';
        out.push({ id: view.id, name, title: holder && holder !== name ? `${holder}: ${name}` : name, container: containerId, when: view.when });
      }
    }
    return out;
  }

  function menuFor(ext) {
    const contributes = ext.packageJSON.contributes || {};
    const text = (value) => localize(ext, value && typeof value === 'object' ? value.value : value);
    const hidden = new Set(((contributes.menus || {}).commandPalette || []).filter((m) => m && !holds(m.when)).map((m) => m.command));
    const commands = new Map();
    for (const c of contributes.commands || []) {
      if (!c || !c.command || !holds(c.enablement)) continue;
      const category = text(c.category);
      commands.set(c.command, { id: c.command, title: category ? `${category}: ${text(c.title)}` : text(c.title) });
    }
    // What VS Code puts at the top right of an editor is how an extension
    // with a page of its own is opened there, so the same is offered here.
    const openers = []; const seen = new Set();
    for (const m of (contributes.menus || {})['editor/title'] || []) {
      if (!m || seen.has(m.command) || !commands.has(m.command) || !holds(m.when)) continue;
      seen.add(m.command);
      openers.push(commands.get(m.command));
    }
    return {
      id: ext.id, name: localize(ext, ext.packageJSON.displayName) || ext.packageJSON.name, openers,
      views: contributedViews(ext).filter((v) => holds(v.when)).map(({ id, title }) => ({ id, title })),
      commands: [...commands.values()].filter((c) => !hidden.has(c.id)),
    };
  }

  let menuTimer = null;
  let lastMenu = '';
  function menuChanged() {
    if (menuTimer) return;
    menuTimer = setTimeout(() => {
      menuTimer = null;
      const extensions = [...state.extensions.values()].map(menuFor);
      const text = JSON.stringify(extensions);
      if (text === lastMenu) return;
      lastMenu = text;
      notify('extensions.menu', { extensions });
    }, 60);
  }

  // ------------------------------------------------------------- commands

  /// The editor's own commands that are about views and tabs. Undefined means it is not one.
  function builtin(id, args) {
    if (id === 'vscode.diff') return () => showDiff(args[0], args[1], args[2], args[3]);
    const views = [...state.extensions.values()].flatMap(contributedViews);
    const view = views.find((v) => id === `${v.id}.focus` || id === `${v.id}.open`)
      || views.find((v) => id === `workbench.view.extension.${v.container}` && holds(v.when));
    if (view) return () => request('view.show', { id: view.id, preserveFocus: !!(args[0] && args[0].preserveFocus) });
    return undefined;
  }

  return {
    restoreKept, nameWaiting, menuChanged, builtin, tabGroups, activeResource,
    registerWebviewViewProvider, createWebviewPanel,
    registerWebviewPanelSerializer(viewType, serializer) {
      serializers.set(viewType, serializer);
      return new Disposable(() => { if (serializers.get(viewType) === serializer) serializers.delete(viewType); });
    },
    /// Saves what is kept, and keeps it as it is from here on.
    freeze() { if (keptTimer) saveKept(); frozen = true; },
  };
};

module.exports.encode = encode;
module.exports.decode = decode;
