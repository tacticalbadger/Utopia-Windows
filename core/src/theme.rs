//! Themes. Utopia uses VS Code's theme format as its own: a built-in theme
//! and a theme read from a VS Code extension end up as the same `ThemeDef`,
//! which gives both the colours of the app's chrome and the syntax colours.

use crate::ffi::{arg_str, CallResult};
use crate::jsonc;
use serde_json::{json, Map, Value};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::str::FromStr;
use std::sync::{Arc, Mutex, OnceLock};
use syntect::highlighting::{
    Color, FontStyle, ScopeSelectors, StyleModifier, Theme, ThemeItem, ThemeSet,
};

// ---------------------------------------------------------------- colours

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Rgba {
    pub r: u8,
    pub g: u8,
    pub b: u8,
    pub a: u8,
}

const BLACK: Rgba = Rgba { r: 0, g: 0, b: 0, a: 255 };
const WHITE: Rgba = Rgba { r: 255, g: 255, b: 255, a: 255 };

pub fn parse_hex(s: &str) -> Option<Rgba> {
    let h = s.trim().strip_prefix('#')?;
    if !h.is_ascii() {
        return None;
    }
    let digit = |i: usize| u8::from_str_radix(&h[i..i + 1], 16).ok().map(|v| v * 17);
    let pair = |i: usize| u8::from_str_radix(&h[i..i + 2], 16).ok();
    match h.len() {
        3 => Some(Rgba { r: digit(0)?, g: digit(1)?, b: digit(2)?, a: 255 }),
        4 => Some(Rgba { r: digit(0)?, g: digit(1)?, b: digit(2)?, a: digit(3)? }),
        6 => Some(Rgba { r: pair(0)?, g: pair(2)?, b: pair(4)?, a: 255 }),
        8 => Some(Rgba { r: pair(0)?, g: pair(2)?, b: pair(4)?, a: pair(6)? }),
        _ => None,
    }
}

fn hex(c: Rgba) -> String {
    format!("#{:02x}{:02x}{:02x}", c.r, c.g, c.b)
}

/// `a` moved `t` of the way towards `b`.
fn mix(a: Rgba, b: Rgba, t: f32) -> Rgba {
    let ch = |x: u8, y: u8| (x as f32 + (y as f32 - x as f32) * t).round().clamp(0.0, 255.0) as u8;
    Rgba { r: ch(a.r, b.r), g: ch(a.g, b.g), b: ch(a.b, b.b), a: 255 }
}

/// A see-through colour flattened onto a background.
fn over(top: Rgba, under: Rgba) -> Rgba {
    mix(under, Rgba { a: 255, ..top }, top.a as f32 / 255.0)
}

fn luminance(c: Rgba) -> f32 {
    (0.2126 * c.r as f32 + 0.7152 * c.g as f32 + 0.0722 * c.b as f32) / 255.0
}

// ------------------------------------------------------------- definition

#[derive(Clone, Default)]
pub struct Rule {
    pub scopes: Vec<String>,
    pub fg: Option<String>,
    /// `None` leaves the style alone; `Some` replaces it (bold, italic, underline).
    pub style: Option<(bool, bool, bool)>,
}

#[derive(Clone, Default)]
pub struct ThemeDef {
    pub name: String,
    pub dark: Option<bool>,
    pub ui: HashMap<String, String>,
    pub rules: Vec<Rule>,
    pub global_fg: Option<String>,
    pub global_bg: Option<String>,
}

// ---------------------------------------------------------------- builtin

struct Palette {
    slug: &'static str,
    name: &'static str,
    dark: bool,
    bg: &'static str,
    fg: &'static str,
    comment: &'static str,
    keyword: &'static str,
    string: &'static str,
    number: &'static str,
    func: &'static str,
    typ: &'static str,
    variable: &'static str,
    operator: &'static str,
    tag: &'static str,
    attr: &'static str,
    accent: &'static str,
    selection: &'static str,
}

const PALETTES: &[Palette] = &[
    Palette {
        slug: "utopia-dark", name: "Utopia Dark", dark: true,
        bg: "#16181d", fg: "#d7dae0", comment: "#6b7385", keyword: "#c792ea", string: "#9ece6a",
        number: "#f78c6c", func: "#82aaff", typ: "#ffcb6b", variable: "#d7dae0", operator: "#89ddff",
        tag: "#f07178", attr: "#ffcb6b", accent: "#5b9dff", selection: "#2b3a55",
    },
    Palette {
        slug: "midnight", name: "Midnight", dark: true,
        bg: "#0b1020", fg: "#cdd6f4", comment: "#5c6a8f", keyword: "#7aa2f7", string: "#9ece6a",
        number: "#ff9e64", func: "#7dcfff", typ: "#bb9af7", variable: "#cdd6f4", operator: "#89ddff",
        tag: "#f7768e", attr: "#e0af68", accent: "#7aa2f7", selection: "#1f2a4d",
    },
    Palette {
        slug: "obsidian", name: "Obsidian", dark: true,
        bg: "#000000", fg: "#e6e6e6", comment: "#7a7a7a", keyword: "#ff6ac1", string: "#5af78e",
        number: "#f3f99d", func: "#57c7ff", typ: "#9aedfe", variable: "#e6e6e6", operator: "#e6e6e6",
        tag: "#ff5c57", attr: "#f3f99d", accent: "#57c7ff", selection: "#2a2a3a",
    },
    Palette {
        slug: "slate", name: "Slate", dark: true,
        bg: "#1e1e1e", fg: "#d4d4d4", comment: "#6a9955", keyword: "#569cd6", string: "#ce9178",
        number: "#b5cea8", func: "#dcdcaa", typ: "#4ec9b0", variable: "#9cdcfe", operator: "#d4d4d4",
        tag: "#569cd6", attr: "#9cdcfe", accent: "#2f8fdd", selection: "#264f78",
    },
    Palette {
        slug: "ember", name: "Ember", dark: true,
        bg: "#1c1714", fg: "#e8dcc8", comment: "#8a7968", keyword: "#e8875a", string: "#b8c268",
        number: "#d9a55b", func: "#f2c572", typ: "#86b3a0", variable: "#e8dcc8", operator: "#c9b8a0",
        tag: "#e07a5f", attr: "#d9a55b", accent: "#e8875a", selection: "#3d2f26",
    },
    Palette {
        slug: "forest", name: "Forest", dark: true,
        bg: "#111a16", fg: "#d3e0d6", comment: "#5f7a68", keyword: "#7fd1a0", string: "#d9c97c",
        number: "#e8a87c", func: "#8fc7e8", typ: "#b5e48c", variable: "#d3e0d6", operator: "#a8c5b3",
        tag: "#f08a8a", attr: "#d9c97c", accent: "#52b788", selection: "#1f3a2d",
    },
    Palette {
        slug: "phosphor", name: "Phosphor (green terminal)", dark: true,
        bg: "#050a05", fg: "#33ff66", comment: "#1f9940", keyword: "#8dffb0", string: "#c2ffd4",
        number: "#66ffaa", func: "#5cff85", typ: "#a8ffbf", variable: "#33ff66", operator: "#2bd957",
        tag: "#8dffb0", attr: "#66ffaa", accent: "#33ff66", selection: "#0f4020",
    },
    Palette {
        slug: "amber", name: "Amber (amber terminal)", dark: true,
        bg: "#120c00", fg: "#ffb000", comment: "#996a00", keyword: "#ffd27a", string: "#ffe0a3",
        number: "#ffc44d", func: "#ffbf33", typ: "#ffd999", variable: "#ffb000", operator: "#d99600",
        tag: "#ffd27a", attr: "#ffc44d", accent: "#ffb000", selection: "#4d3500",
    },
    Palette {
        slug: "utopia-light", name: "Utopia Light", dark: false,
        bg: "#fafafa", fg: "#2a2c33", comment: "#8a93a2", keyword: "#8250df", string: "#1a7f37",
        number: "#b35900", func: "#0550ae", typ: "#953800", variable: "#2a2c33", operator: "#2a2c33",
        tag: "#cf222e", attr: "#953800", accent: "#0969da", selection: "#cfe3ff",
    },
];

fn builtin(slug: &str) -> Option<ThemeDef> {
    let p = PALETTES.iter().find(|p| p.slug == slug)?;
    let bg = parse_hex(p.bg)?;
    let fg = parse_hex(p.fg)?;
    let c = |s: &str| parse_hex(s).unwrap_or(fg);
    let lift = |s: &str| hex(mix(c(s), if p.dark { WHITE } else { BLACK }, 0.25));

    let mut ui: HashMap<String, String> = HashMap::new();
    let mut set = |k: &str, v: String| {
        ui.insert(k.to_string(), v);
    };
    set("editor.background", p.bg.into());
    set("editor.foreground", p.fg.into());
    set("editor.selectionBackground", p.selection.into());
    set("focusBorder", p.accent.into());
    set("editorCursor.foreground", p.accent.into());
    let names = ["Black", "Red", "Green", "Yellow", "Blue", "Magenta", "Cyan", "White"];
    let base = [
        hex(mix(bg, fg, if p.dark { 0.18 } else { 0.85 })),
        p.tag.to_string(),
        p.string.to_string(),
        p.typ.to_string(),
        p.func.to_string(),
        p.keyword.to_string(),
        p.operator.to_string(),
        hex(mix(fg, bg, if p.dark { 0.12 } else { 0.75 })),
    ];
    for (i, n) in names.iter().enumerate() {
        set(&format!("terminal.ansi{n}"), base[i].clone());
        let bright = match i {
            0 => hex(mix(bg, fg, if p.dark { 0.42 } else { 0.6 })),
            7 => hex(if p.dark { mix(fg, WHITE, 0.6) } else { mix(fg, bg, 0.9) }),
            _ => lift(&base[i]),
        };
        set(&format!("terminal.ansiBright{n}"), bright);
    }

    let rule = |scopes: &str, colour: &str, style: Option<(bool, bool, bool)>| Rule {
        scopes: vec![scopes.to_string()],
        fg: Some(colour.to_string()),
        style,
    };
    let italic = Some((false, true, false));
    let bold = Some((true, false, false));
    let rules = vec![
        rule("variable, variable.other", p.variable, None),
        rule("comment, punctuation.definition.comment", p.comment, italic),
        rule("string, punctuation.definition.string", p.string, None),
        rule("constant.numeric, constant.language, constant.character, constant.other, support.constant, variable.other.constant", p.number, None),
        rule("keyword, storage, storage.type, storage.modifier, variable.language", p.keyword, None),
        rule("keyword.operator, punctuation.accessor, punctuation.separator.key-value", p.operator, None),
        rule("entity.name.function, support.function, variable.function, meta.function-call entity.name, entity.name.section", p.func, None),
        rule("entity.name.type, entity.name.class, entity.name.struct, entity.name.enum, entity.name.trait, entity.name.namespace, entity.other.inherited-class, support.type, support.class, storage.type.primitive", p.typ, None),
        rule("variable.parameter", p.variable, italic),
        rule("entity.name.tag, meta.tag.sgml", p.tag, None),
        rule("entity.other.attribute-name", p.attr, None),
        rule("meta.mapping.key string, meta.structure.dictionary.key string, support.type.property-name, meta.object-literal.key", p.attr, None),
        rule("string.regexp, constant.character.escape", p.operator, None),
        rule("markup.heading, markup.heading entity.name", p.func, bold),
        rule("markup.bold", p.typ, bold),
        rule("markup.italic", p.keyword, italic),
        rule("markup.raw, markup.inline.raw", p.string, None),
        rule("markup.underline.link, string.other.link", p.accent, None),
        rule("markup.inserted", p.string, None),
        rule("markup.deleted", p.tag, None),
        rule("markup.changed", p.typ, None),
        rule("invalid, invalid.illegal", p.tag, None),
    ];
    Some(ThemeDef { name: p.name.to_string(), dark: Some(p.dark), ui, rules, global_fg: None, global_bg: None })
}

// ------------------------------------------------------------ vscode json

fn str_list(v: &Value) -> Vec<String> {
    match v {
        Value::String(s) => vec![s.clone()],
        Value::Array(items) => items.iter().filter_map(|x| x.as_str().map(String::from)).collect(),
        _ => vec![],
    }
}

fn load_vscode(path: &Path, depth: u8) -> Result<ThemeDef, String> {
    if depth > 6 {
        return Err("the theme includes itself".into());
    }
    let text = std::fs::read_to_string(path).map_err(|e| format!("{}: {e}", path.display()))?;
    let v = jsonc::parse(&text).map_err(|e| format!("{}: {e}", path.display()))?;
    let dir = path.parent().unwrap_or(Path::new("/"));
    let mut def = match v.get("include").and_then(Value::as_str) {
        Some(inc) => load_vscode(&dir.join(inc), depth + 1).unwrap_or_default(),
        None => ThemeDef::default(),
    };
    if let Some(name) = v.get("name").and_then(Value::as_str) {
        def.name = name.to_string();
    }
    match v.get("type").and_then(Value::as_str) {
        Some("light") | Some("hcLight") => def.dark = Some(false),
        Some(_) => def.dark = Some(true),
        None => {}
    }
    if let Some(colors) = v.get("colors").and_then(Value::as_object) {
        for (k, c) in colors {
            if let Some(c) = c.as_str() {
                def.ui.insert(k.clone(), c.to_string());
            }
        }
    }
    match v.get("tokenColors") {
        Some(Value::Array(items)) => {
            for item in items {
                let settings = item.get("settings").cloned().unwrap_or(Value::Null);
                let fg = settings.get("foreground").and_then(Value::as_str).map(String::from);
                let style = settings.get("fontStyle").and_then(Value::as_str).map(|s| {
                    (s.contains("bold"), s.contains("italic"), s.contains("underline"))
                });
                let scopes = item.get("scope").map(str_list).unwrap_or_default();
                if scopes.is_empty() {
                    if let Some(fg) = fg {
                        def.global_fg = Some(fg);
                    }
                    if let Some(bg) = settings.get("background").and_then(Value::as_str) {
                        def.global_bg = Some(bg.to_string());
                    }
                    continue;
                }
                if fg.is_some() || style.is_some() {
                    def.rules.push(Rule { scopes, fg, style });
                }
            }
        }
        Some(Value::String(tm)) => {
            if let Ok(t) = load_tmtheme(&dir.join(tm)) {
                def.rules.extend(t.rules);
                def.global_fg = def.global_fg.or(t.global_fg);
                def.global_bg = def.global_bg.or(t.global_bg);
            }
        }
        _ => {}
    }
    Ok(def)
}

fn syntect_hex(c: Color) -> String {
    format!("#{:02x}{:02x}{:02x}{:02x}", c.r, c.g, c.b, c.a)
}

/// Old-style `.tmTheme` files, which some VS Code themes still ship.
fn load_tmtheme(path: &Path) -> Result<ThemeDef, String> {
    let t = ThemeSet::get_theme(path).map_err(|e| format!("{}: {e}", path.display()))?;
    let mut def = ThemeDef { name: t.name.clone().unwrap_or_default(), ..Default::default() };
    def.global_fg = t.settings.foreground.map(syntect_hex);
    def.global_bg = t.settings.background.map(syntect_hex);
    if let Some(c) = t.settings.selection {
        def.ui.insert("editor.selectionBackground".into(), syntect_hex(c));
    }
    if let Some(c) = t.settings.caret {
        def.ui.insert("editorCursor.foreground".into(), syntect_hex(c));
    }
    if let Some(c) = t.settings.line_highlight {
        def.ui.insert("editor.lineHighlightBackground".into(), syntect_hex(c));
    }
    // The parsed rules are kept as they are, under a marker the converter knows.
    tm_rules().lock().unwrap().insert(path.to_string_lossy().into_owned(), t.scopes.clone());
    def.rules.push(Rule { scopes: vec![format!("\u{1}{}", path.to_string_lossy())], fg: None, style: None });
    Ok(def)
}

fn tm_rules() -> &'static Mutex<HashMap<String, Vec<ThemeItem>>> {
    static STORE: OnceLock<Mutex<HashMap<String, Vec<ThemeItem>>>> = OnceLock::new();
    STORE.get_or_init(|| Mutex::new(HashMap::new()))
}

// ------------------------------------------------------------- resolution

fn resolve(id: &str) -> Result<ThemeDef, String> {
    if let Some(slug) = id.strip_prefix("builtin:") {
        return builtin(slug).ok_or_else(|| format!("there is no built-in theme '{slug}'"));
    }
    let path = Path::new(id);
    let mut def = if id.ends_with(".tmTheme") { load_tmtheme(path)? } else { load_vscode(path, 0)? };
    if def.name.is_empty() {
        def.name = path.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
    }
    Ok(def)
}

struct Resolved {
    bg: Rgba,
    fg: Rgba,
    dark: bool,
}

fn base_colours(def: &ThemeDef, dark_hint: Option<bool>) -> Resolved {
    let raw_bg = def
        .ui
        .get("editor.background")
        .or(def.global_bg.as_ref())
        .and_then(|s| parse_hex(s));
    let dark = def
        .dark
        .or(dark_hint)
        .unwrap_or_else(|| raw_bg.map_or(true, |c| luminance(c) < 0.5));
    let bg = raw_bg.unwrap_or(if dark { Rgba { r: 30, g: 30, b: 30, a: 255 } } else { WHITE });
    let bg = over(bg, if dark { BLACK } else { WHITE });
    let fg = def
        .ui
        .get("editor.foreground")
        .or(def.global_fg.as_ref())
        .or(def.ui.get("foreground"))
        .and_then(|s| parse_hex(s))
        .unwrap_or(if dark { Rgba { r: 212, g: 212, b: 212, a: 255 } } else { Rgba { r: 51, g: 51, b: 51, a: 255 } });
    Resolved { bg, fg: over(fg, bg), dark }
}

const ANSI_NAMES: [&str; 16] = [
    "terminal.ansiBlack", "terminal.ansiRed", "terminal.ansiGreen", "terminal.ansiYellow",
    "terminal.ansiBlue", "terminal.ansiMagenta", "terminal.ansiCyan", "terminal.ansiWhite",
    "terminal.ansiBrightBlack", "terminal.ansiBrightRed", "terminal.ansiBrightGreen",
    "terminal.ansiBrightYellow", "terminal.ansiBrightBlue", "terminal.ansiBrightMagenta",
    "terminal.ansiBrightCyan", "terminal.ansiBrightWhite",
];
const ANSI_DARK: [&str; 16] = [
    "#000000", "#cd3131", "#0dbc79", "#e5e510", "#2472c8", "#bc3fbc", "#11a8cd", "#e5e5e5",
    "#666666", "#f14c4c", "#23d18b", "#f5f543", "#3b8eea", "#d670d6", "#29b8db", "#ffffff",
];
const ANSI_LIGHT: [&str; 16] = [
    "#000000", "#cd3131", "#107c41", "#949800", "#0451a5", "#bc05bc", "#0598bc", "#555555",
    "#666666", "#cd3131", "#14ce14", "#b5ba00", "#0451a5", "#bc05bc", "#0598bc", "#a5a5a5",
];

/// The colours the app's chrome needs, each with a fallback worked out from
/// the editor's background and foreground when the theme does not give one.
fn normalize(def: &ThemeDef, dark_hint: Option<bool>) -> Map<String, Value> {
    let Resolved { bg, fg, dark } = base_colours(def, dark_hint);
    let shade = if dark { BLACK } else { Rgba { r: 0, g: 0, b: 0, a: 255 } };

    // Any of the keys, flattened onto `under`; fully clear colours are skipped.
    let pick = |keys: &[&str], under: Rgba| -> Option<Rgba> {
        keys.iter()
            .filter_map(|k| def.ui.get(*k).and_then(|s| parse_hex(s)))
            .find(|c| c.a > 0)
            .map(|c| over(c, under))
    };
    // As `pick`, but colours that are mostly see-through are skipped too.
    let solid = |keys: &[&str]| -> Option<Rgba> {
        keys.iter()
            .filter_map(|k| def.ui.get(*k).and_then(|s| parse_hex(s)))
            .find(|c| c.a >= 128)
            .map(|c| over(c, bg))
    };

    let accent = solid(&["focusBorder", "button.background", "activityBarBadge.background", "textLink.foreground"])
        .filter(|c| (luminance(*c) - luminance(bg)).abs() > 0.12)
        .unwrap_or(Rgba { r: 0x37, g: 0x94, b: 0xff, a: 255 });
    let sidebar_bg = pick(&["sideBar.background"], bg).unwrap_or(mix(bg, shade, if dark { 0.14 } else { 0.035 }));
    let sidebar_fg = pick(&["sideBar.foreground", "foreground"], sidebar_bg).unwrap_or(mix(fg, bg, 0.12));
    let tab_bar_bg = pick(&["editorGroupHeader.tabsBackground"], bg).unwrap_or(sidebar_bg);
    let border = pick(&["panel.border", "editorGroup.border", "sideBar.border", "contrastBorder"], bg)
        .filter(|c| *c != bg)
        .unwrap_or(mix(bg, fg, 0.13));
    let muted = pick(&["descriptionForeground"], bg).unwrap_or(mix(fg, bg, 0.45));

    let mut m = Map::new();
    let mut put = |k: &str, c: Rgba| {
        m.insert(k.to_string(), json!(hex(c)));
    };
    put("bg", bg);
    put("fg", fg);
    put("sidebarBg", sidebar_bg);
    put("sidebarFg", sidebar_fg);
    put("tabBarBg", tab_bar_bg);
    put("tabActiveBg", pick(&["tab.activeBackground"], bg).unwrap_or(bg));
    put("tabInactiveBg", pick(&["tab.inactiveBackground"], tab_bar_bg).unwrap_or(tab_bar_bg));
    put("tabActiveFg", pick(&["tab.activeForeground"], bg).unwrap_or(fg));
    put("tabInactiveFg", pick(&["tab.inactiveForeground"], tab_bar_bg).unwrap_or(mix(fg, bg, 0.45)));
    put("tabAccent", solid(&["tab.activeBorderTop", "tab.activeBorder"]).unwrap_or(accent));
    put("border", border);
    put("statusBg", pick(&["statusBar.background"], bg).unwrap_or(sidebar_bg));
    put("statusFg", pick(&["statusBar.foreground"], bg).unwrap_or(sidebar_fg));
    put("titleBg", pick(&["titleBar.activeBackground"], bg).unwrap_or(sidebar_bg));
    put("titleFg", pick(&["titleBar.activeForeground"], bg).unwrap_or(sidebar_fg));
    put("panelBg", pick(&["panel.background"], bg).unwrap_or(bg));
    put("selection", pick(&["editor.selectionBackground"], bg).unwrap_or(mix(bg, accent, 0.35)));
    put("lineHighlight", pick(&["editor.lineHighlightBackground"], bg).unwrap_or(mix(bg, fg, 0.05)));
    put("cursor", pick(&["editorCursor.foreground"], bg).unwrap_or(fg));
    put("lineNumber", pick(&["editorLineNumber.foreground"], bg).unwrap_or(mix(fg, bg, 0.62)));
    put("lineNumberActive", pick(&["editorLineNumber.activeForeground"], bg).unwrap_or(fg));
    put("accent", accent);
    put("listActiveBg", pick(&["list.activeSelectionBackground", "list.inactiveSelectionBackground"], sidebar_bg)
        .unwrap_or(mix(sidebar_bg, accent, 0.3)));
    put("listActiveFg", pick(&["list.activeSelectionForeground"], sidebar_bg).unwrap_or(fg));
    put("listHoverBg", pick(&["list.hoverBackground"], sidebar_bg).unwrap_or(mix(sidebar_bg, fg, 0.06)));
    put("inputBg", pick(&["input.background"], bg).unwrap_or(mix(bg, fg, 0.07)));
    put("inputFg", pick(&["input.foreground"], bg).unwrap_or(fg));
    put("inputBorder", pick(&["input.border"], bg).unwrap_or(border));
    put("buttonBg", solid(&["button.background"]).unwrap_or(accent));
    put("buttonFg", pick(&["button.foreground"], bg).unwrap_or(WHITE));
    put("muted", muted);
    let git = |key: &str, fallback: &str| pick(&[key], bg).unwrap_or(parse_hex(fallback).unwrap());
    put("added", git("gitDecoration.addedResourceForeground", if dark { "#81b88b" } else { "#587c0c" }));
    put("modified", git("gitDecoration.modifiedResourceForeground", if dark { "#e2c08d" } else { "#895503" }));
    put("deleted", git("gitDecoration.deletedResourceForeground", if dark { "#e0705c" } else { "#ad0707" }));
    put("untracked", git("gitDecoration.untrackedResourceForeground", if dark { "#73c991" } else { "#007100" }));
    put("conflict", git("gitDecoration.conflictingResourceForeground", if dark { "#e4676b" } else { "#ad0707" }));
    put("error", pick(&["editorError.foreground"], bg).unwrap_or(Rgba { r: 0xf1, g: 0x4c, b: 0x4c, a: 255 }));
    put("warning", pick(&["editorWarning.foreground"], bg).unwrap_or(Rgba { r: 0xcc, g: 0xa7, b: 0x00, a: 255 }));
    put("diffAddBg", mix(bg, Rgba { r: 0x2e, g: 0xa0, b: 0x43, a: 255 }, 0.24));
    put("diffDelBg", mix(bg, Rgba { r: 0xf8, g: 0x51, b: 0x49, a: 255 }, 0.24));
    let term_bg = pick(&["terminal.background"], bg).unwrap_or(bg);
    put("termBg", term_bg);
    put("termFg", pick(&["terminal.foreground"], term_bg).unwrap_or(fg));
    let defaults = if dark { ANSI_DARK } else { ANSI_LIGHT };
    for (i, key) in ANSI_NAMES.iter().enumerate() {
        let c = pick(&[key], term_bg).unwrap_or(parse_hex(defaults[i]).unwrap());
        put(&format!("ansi{i}"), c);
    }
    m.insert("dark".into(), json!(dark));
    m
}

fn to_syntect(def: &ThemeDef, dark_hint: Option<bool>) -> Theme {
    let Resolved { bg, fg, .. } = base_colours(def, dark_hint);
    let colour = |c: Rgba| Color { r: c.r, g: c.g, b: c.b, a: 255 };
    let mut theme = Theme::default();
    theme.name = Some(def.name.clone());
    theme.settings.foreground = Some(colour(fg));
    theme.settings.background = Some(colour(bg));
    for rule in &def.rules {
        if let Some(marker) = rule.scopes.first().and_then(|s| s.strip_prefix('\u{1}')) {
            if let Some(items) = tm_rules().lock().unwrap().get(marker) {
                theme.scopes.extend(items.iter().cloned());
            }
            continue;
        }
        let mut selectors = Vec::new();
        for scope in &rule.scopes {
            if let Ok(parsed) = ScopeSelectors::from_str(scope) {
                selectors.extend(parsed.selectors);
            }
        }
        if selectors.is_empty() {
            continue;
        }
        let font_style = rule.style.map(|(b, i, u)| {
            let mut s = FontStyle::empty();
            if b {
                s |= FontStyle::BOLD;
            }
            if i {
                s |= FontStyle::ITALIC;
            }
            if u {
                s |= FontStyle::UNDERLINE;
            }
            s
        });
        theme.scopes.push(ThemeItem {
            scope: ScopeSelectors { selectors },
            style: StyleModifier {
                foreground: rule.fg.as_deref().and_then(parse_hex).map(|c| colour(over(c, bg))),
                background: None,
                font_style,
            },
        });
    }
    theme
}

// --------------------------------------------------------------- registry

fn registry() -> &'static Mutex<HashMap<String, Arc<Theme>>> {
    static STORE: OnceLock<Mutex<HashMap<String, Arc<Theme>>>> = OnceLock::new();
    STORE.get_or_init(|| Mutex::new(HashMap::new()))
}

/// The syntax theme for `id`, loading it if this is the first use.
pub fn syntect_theme(id: &str) -> Option<Arc<Theme>> {
    if let Some(t) = registry().lock().unwrap().get(id) {
        return Some(t.clone());
    }
    let def = resolve(id).ok()?;
    let theme = Arc::new(to_syntect(&def, None));
    registry().lock().unwrap().insert(id.to_string(), theme.clone());
    Some(theme)
}

/// `{id, kind}` → `{id, name, colors}`; also readies the theme for highlighting.
/// `id` is `builtin:<slug>` or the path of a VS Code theme file.
pub fn load(a: &Value) -> CallResult {
    let id = arg_str(a, "id")?;
    let dark_hint = match a.get("kind").and_then(Value::as_str) {
        Some("light") => Some(false),
        Some("dark") => Some(true),
        _ => None,
    };
    let def = resolve(id)?;
    let colors = normalize(&def, dark_hint);
    registry().lock().unwrap().insert(id.to_string(), Arc::new(to_syntect(&def, dark_hint)));
    Ok(json!({"id": id, "name": def.name, "colors": colors}))
}

// ---------------------------------------------------------------- catalog

fn nls(dir: &Path, label: &str) -> String {
    let Some(key) = label.strip_prefix('%').and_then(|s| s.strip_suffix('%')) else {
        return label.to_string();
    };
    std::fs::read_to_string(dir.join("package.nls.json"))
        .ok()
        .and_then(|t| jsonc::parse(&t).ok())
        .and_then(|v| match v.get(key) {
            Some(Value::String(s)) => Some(s.clone()),
            Some(Value::Object(o)) => o.get("message").and_then(Value::as_str).map(String::from),
            _ => None,
        })
        .unwrap_or_else(|| key.to_string())
}

/// The themes one extension folder contributes.
pub fn themes_in_extension(dir: &Path, source: &str) -> Vec<Value> {
    let Ok(text) = std::fs::read_to_string(dir.join("package.json")) else { return vec![] };
    let Ok(manifest) = jsonc::parse(&text) else { return vec![] };
    let Some(themes) = manifest.pointer("/contributes/themes").and_then(Value::as_array) else {
        return vec![];
    };
    let extension = format!(
        "{}.{}",
        manifest.get("publisher").and_then(Value::as_str).unwrap_or("local"),
        manifest.get("name").and_then(Value::as_str).unwrap_or("extension")
    );
    let mut out = Vec::new();
    for t in themes {
        let Some(rel) = t.get("path").and_then(Value::as_str) else { continue };
        let path: PathBuf = dir.join(rel.trim_start_matches("./"));
        if !path.is_file() {
            continue;
        }
        let label = t
            .get("label")
            .or(t.get("id"))
            .and_then(Value::as_str)
            .map(|l| nls(dir, l))
            .unwrap_or_else(|| rel.to_string());
        let kind = match t.get("uiTheme").and_then(Value::as_str) {
            Some("vs") | Some("hc-light") => "light",
            _ => "dark",
        };
        out.push(json!({
            "id": path.to_string_lossy(),
            "name": label,
            "kind": kind,
            "source": source,
            "extension": extension,
        }));
    }
    out
}

/// `{dirs: [{path, source}]}` → every theme on offer: the built-in ones, then
/// those of each extension found directly inside the given folders.
pub fn catalog(a: &Value) -> CallResult {
    let mut out: Vec<Value> = PALETTES
        .iter()
        .map(|p| {
            json!({
                "id": format!("builtin:{}", p.slug),
                "name": p.name,
                "kind": if p.dark { "dark" } else { "light" },
                "source": "Built in",
                "extension": "utopia",
            })
        })
        .collect();
    let dirs = a.get("dirs").and_then(Value::as_array).cloned().unwrap_or_default();
    for d in dirs {
        let (Some(path), Some(source)) = (
            d.get("path").and_then(Value::as_str),
            d.get("source").and_then(Value::as_str),
        ) else {
            continue;
        };
        let Ok(entries) = std::fs::read_dir(path) else { continue };
        let mut children: Vec<PathBuf> = entries.flatten().map(|e| e.path()).filter(|p| p.is_dir()).collect();
        children.sort();
        // Several versions of one extension may sit side by side; the last wins.
        let mut latest: HashMap<(String, String), Value> = HashMap::new();
        let mut order: Vec<(String, String)> = Vec::new();
        for child in children {
            for theme in themes_in_extension(&child, source) {
                let key = (
                    theme["extension"].as_str().unwrap_or("").to_string(),
                    theme["name"].as_str().unwrap_or("").to_string(),
                );
                if !latest.contains_key(&key) {
                    order.push(key.clone());
                }
                latest.insert(key, theme);
            }
        }
        for key in order {
            if let Some(t) = latest.remove(&key) {
                out.push(t);
            }
        }
    }
    Ok(json!(out))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_every_hex_form() {
        assert_eq!(parse_hex("#fff"), Some(WHITE));
        assert_eq!(parse_hex("#0008").unwrap().a, 136);
        assert_eq!(parse_hex("#102030"), Some(Rgba { r: 16, g: 32, b: 48, a: 255 }));
        assert_eq!(parse_hex("#10203040").unwrap().a, 64);
        assert_eq!(parse_hex("red"), None);
        assert_eq!(parse_hex("#12"), None);
    }

    #[test]
    fn every_builtin_theme_loads_with_all_its_colours() {
        for p in PALETTES {
            let id = format!("builtin:{}", p.slug);
            let v = load(&json!({ "id": id })).unwrap();
            let colors = v["colors"].as_object().unwrap();
            for key in ["bg", "fg", "sidebarBg", "tabActiveBg", "accent", "selection", "termBg", "ansi0", "ansi15", "diffAddBg"] {
                assert!(colors.contains_key(key), "{id} lacks {key}");
            }
            assert_eq!(colors["bg"], p.bg);
            assert_eq!(colors["dark"], p.dark);
            assert!(syntect_theme(&id).unwrap().scopes.len() > 10);
        }
    }

    #[test]
    fn reads_a_vscode_theme_with_an_include_and_comments() {
        // The extension sits in a folder of its own, so that scanning its
        // parent finds nothing left behind by other runs.
        let home = std::env::temp_dir().join(format!("utopia-theme-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&home);
        let dir = home.join("me.kid-1.0.0");
        std::fs::create_dir_all(dir.join("themes")).unwrap();
        std::fs::write(
            dir.join("themes/base.json"),
            r##"{ "colors": { "editor.background": "#101010", "sideBar.background": "#202020" },
                 "tokenColors": [ { "scope": "comment", "settings": { "foreground": "#008000" } } ] }"##,
        )
        .unwrap();
        std::fs::write(
            dir.join("themes/child.json"),
            r##"{
                // the child theme
                "name": "Child", "type": "dark", "include": "./base.json",
                "colors": { "editor.foreground": "#eeeeee", "editor.selectionBackground": "#ffffff80", },
                "tokenColors": [
                    { "scope": ["string", "constant.numeric"], "settings": { "foreground": "#ff0000", "fontStyle": "italic" } },
                ],
            }"##,
        )
        .unwrap();
        std::fs::write(
            dir.join("package.json"),
            r##"{ "name": "kid", "publisher": "me",
                 "contributes": { "themes": [ { "label": "Child", "uiTheme": "vs-dark", "path": "./themes/child.json" } ] } }"##,
        )
        .unwrap();

        let id = dir.join("themes/child.json").to_string_lossy().into_owned();
        let v = load(&json!({ "id": id })).unwrap();
        assert_eq!(v["name"], "Child");
        assert_eq!(v["colors"]["bg"], "#101010");
        assert_eq!(v["colors"]["fg"], "#eeeeee");
        assert_eq!(v["colors"]["sidebarBg"], "#202020");
        // Half-clear white over #101010.
        assert_eq!(v["colors"]["selection"], "#888888");
        assert_eq!(syntect_theme(&id).unwrap().scopes.len(), 2);

        let parent = home.to_string_lossy().into_owned();
        let cat = catalog(&json!({"dirs": [{"path": parent, "source": "Test"}]})).unwrap();
        let found = cat
            .as_array()
            .unwrap()
            .iter()
            .any(|t| t["id"] == id.as_str() && t["extension"] == "me.kid" && t["kind"] == "dark");
        assert!(found);
        let _ = std::fs::remove_dir_all(&home);
    }
}
