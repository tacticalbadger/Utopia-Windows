// Works out the conditions ("when" clauses) that extensions put on their menu
// items and views, such as `!config.x.useTerminal && resourceScheme == file`.
'use strict';

const TOKEN = /\s*(?:(\|\||&&|===|!==|==|!=|=~|<=|>=|[<>!()])|'((?:[^'\\]|\\.)*)'|"((?:[^"\\]|\\.)*)"|([^\s!=<>()&|'"]+))/y;

function parse(clause) {
  let at = 0;
  let current;

  function advance() {
    TOKEN.lastIndex = at;
    const m = TOKEN.exec(clause);
    if (!m) {
      if (clause.slice(at).trim()) throw new Error(`cannot read it from character ${at + 1}`);
      current = { end: true };
      return;
    }
    at = TOKEN.lastIndex;
    if (m[1]) current = { symbol: m[1] };
    else if (m[4] !== undefined) current = { word: m[4] };
    else current = { text: (m[2] !== undefined ? m[2] : m[3]).replace(/\\(.)/g, '$1') };
  }

  /// A pattern such as /^a\/b/i, read where `=~` left off.
  function pattern() {
    const m = /\s*\/((?:[^/\\[]|\\.|\[(?:[^\]\\]|\\.)*\])+)\/([a-z]*)/y;
    m.lastIndex = at;
    const found = m.exec(clause);
    if (!found) throw new Error('a pattern is missing after =~');
    at = m.lastIndex;
    advance();
    return new RegExp(found[1], found[2].replace(/[gy]/g, ''));
  }

  function literal() {
    if (current.word === undefined && current.text === undefined) throw new Error('a value is missing');
    const value = current.text !== undefined ? current.text : current.word;
    advance();
    return value;
  }

  const numeric = (compare) => (value, wanted) => value !== undefined && compare(Number(value), Number(wanted));
  const equal = (value, wanted) => (typeof value === 'boolean' || wanted === 'true' || wanted === 'false' ? String(!!value) === wanted : String(value) === wanted);
  const COMPARE = {
    '==': equal, '===': equal, '!=': (a, b) => !equal(a, b), '!==': (a, b) => !equal(a, b),
    '<': numeric((a, b) => a < b), '>': numeric((a, b) => a > b), '<=': numeric((a, b) => a <= b), '>=': numeric((a, b) => a >= b),
  };
  function contains(holder, value) {
    if (Array.isArray(holder)) return holder.includes(value);
    if (holder instanceof Set || holder instanceof Map) return holder.has(value);
    return !!holder && typeof holder === 'object' && Object.prototype.hasOwnProperty.call(holder, value);
  }

  function term() {
    if (current.symbol === '!') { advance(); const inner = term(); return (get) => !inner(get); }
    if (current.symbol === '(') {
      advance();
      const inner = either();
      if (current.symbol !== ')') throw new Error('a ) is missing');
      advance();
      return inner;
    }
    const quoted = current.text !== undefined;
    const name = literal();
    const left = (get) => (quoted ? name : get(name));
    if (current.symbol === '=~') {
      const re = pattern();
      return (get) => { const value = left(get); return value !== undefined && value !== null && re.test(String(value)); };
    }
    if (COMPARE[current.symbol]) {
      const compare = COMPARE[current.symbol];
      advance();
      const wanted = literal();
      return (get) => compare(left(get), wanted);
    }
    if (current.word === 'in') { advance(); const holder = literal(); return (get) => contains(get(holder), left(get)); }
    if (current.word === 'not') {
      advance();
      if (current.word !== 'in') throw new Error('“not” is not followed by “in”');
      advance();
      const holder = literal();
      return (get) => !contains(get(holder), left(get));
    }
    if (name === 'true' || name === 'false') return () => name === 'true';
    return (get) => !!left(get);
  }
  function both() {
    const all = [term()];
    while (current.symbol === '&&') { advance(); all.push(term()); }
    return (get) => all.every((t) => t(get));
  }
  function either() {
    const any = [both()];
    while (current.symbol === '||') { advance(); any.push(both()); }
    return (get) => any.some((t) => t(get));
  }

  advance();
  const result = either();
  if (!current.end) throw new Error(`there is more than was expected before character ${at + 1}`);
  return result;
}

const parsed = new Map();

/// Whether a clause holds. `get` gives the value of a context key. A missing
/// clause always holds; one that cannot be read never does, and is reported once.
module.exports = function when(clause, get, report) {
  if (clause === undefined || clause === null || clause === '') return true;
  if (!parsed.has(clause)) {
    let test;
    try { test = parse(String(clause)); } catch (e) { if (report) report(e); test = () => false; }
    parsed.set(clause, test);
  }
  return parsed.get(clause)(get);
};
