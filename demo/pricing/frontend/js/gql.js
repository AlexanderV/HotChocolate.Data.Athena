// GraphQL text utilities: tokenizer, highlighter, formatter, directive editing, operation discovery.
// Pure (no DOM) so they can be unit-checked with plain node.

import { escapeHtml } from './format.js';

const PUNCT = '{}()[]:=!|&$@,';

/**
 * Tokenize GraphQL text. The tokens always cover the whole input without gaps
 * (whitespace is a token), so the highlighter can reproduce the text exactly.
 * Token: { type, text, start, end }
 * types: ws, comment, string, number, name, variable, directive, spread, punct
 */
export function tokenize(src) {
  const tokens = [];
  const n = src.length;
  let i = 0;
  const push = (type, start, end) => tokens.push({ type, text: src.slice(start, end), start, end });
  while (i < n) {
    const c = src[i];
    if (c === ' ' || c === '\t' || c === '\n' || c === '\r' || c === '\uFEFF' || c === ',') {
      // Commas are whitespace in GraphQL, but we keep them as punct so the formatter can preserve them.
      if (c === ',') { push('punct', i, i + 1); i++; continue; }
      let j = i + 1;
      while (j < n && (src[j] === ' ' || src[j] === '\t' || src[j] === '\n' || src[j] === '\r' || src[j] === '\uFEFF')) j++;
      push('ws', i, j);
      i = j;
    } else if (c === '#') {
      let j = i + 1;
      while (j < n && src[j] !== '\n' && src[j] !== '\r') j++;
      push('comment', i, j);
      i = j;
    } else if (c === '"') {
      if (src.startsWith('"""', i)) {
        let j = i + 3;
        while (j < n && !(src.startsWith('"""', j) && src[j - 1] !== '\\')) j++;
        j = Math.min(n, j + 3);
        push('string', i, j);
        i = j;
      } else {
        let j = i + 1;
        while (j < n && src[j] !== '"' && src[j] !== '\n' && src[j] !== '\r') {
          if (src[j] === '\\' && j + 1 < n) j++;
          j++;
        }
        if (j < n && src[j] === '"') j++;
        push('string', i, j);
        i = j;
      }
    } else if (c === '.' && src.startsWith('...', i)) {
      push('spread', i, i + 3);
      i += 3;
    } else if (c === '-' || (c >= '0' && c <= '9')) {
      let j = i + 1;
      while (j < n && /[0-9.eE+\-]/.test(src[j])) {
        // stop at a sign that does not follow an exponent marker
        if ((src[j] === '+' || src[j] === '-') && !/[eE]/.test(src[j - 1])) break;
        j++;
      }
      if (c === '-' && j === i + 1) push('punct', i, j);
      else push('number', i, j);
      i = j;
    } else if (c === '$') {
      let j = i + 1;
      while (j < n && /[A-Za-z0-9_]/.test(src[j])) j++;
      push(j === i + 1 ? 'punct' : 'variable', i, j);
      i = j;
    } else if (c === '@') {
      let j = i + 1;
      while (j < n && /[A-Za-z0-9_]/.test(src[j])) j++;
      push(j === i + 1 ? 'punct' : 'directive', i, j);
      i = j;
    } else if (/[A-Za-z_]/.test(c)) {
      let j = i + 1;
      while (j < n && /[A-Za-z0-9_]/.test(src[j])) j++;
      push('name', i, j);
      i = j;
    } else {
      push('punct', i, i + 1);
      i++;
    }
  }
  return tokens;
}

const OP_KEYWORDS = new Set(['query', 'mutation', 'subscription']);
const SDL_KEYWORDS = new Set(['type', 'input', 'enum', 'interface', 'union', 'scalar', 'schema', 'extend', 'directive', 'implements', 'repeatable']);

/**
 * Classify each token for highlighting. Adds `cls` to tokens (mutates and returns them).
 * cls: kw, field, alias, arg, type, enum, const, var, dir, str, num, cmt, punct, opname, fragname, ws
 */
export function classify(tokens) {
  const stack = []; // '(' '{' '['
  let typeCtx = false; // inside a type reference of a variable definition
  let prevSig = null; // previous significant token
  let prevPrevSig = null;
  let atTop = true;
  let expectOpName = false;
  let expectFragName = false;
  let expectOnType = false;
  const nextSig = (idx) => {
    for (let k = idx + 1; k < tokens.length; k++) if (tokens[k].type !== 'ws' && tokens[k].type !== 'comment') return tokens[k];
    return null;
  };
  for (let idx = 0; idx < tokens.length; idx++) {
    const t = tokens[idx];
    if (t.type === 'ws') { t.cls = 'ws'; continue; }
    if (t.type === 'comment') { t.cls = 'cmt'; continue; }
    const top = stack[stack.length - 1];
    const inParens = stack.includes('(');
    switch (t.type) {
      case 'string': t.cls = t.text.startsWith('"""') ? 'cmt' : 'str'; break;
      case 'number': t.cls = 'num'; break;
      case 'variable': t.cls = 'var'; typeCtx = false; break;
      case 'directive': t.cls = 'dir'; break;
      case 'spread': t.cls = 'punct'; expectOnType = true; break;
      case 'punct': {
        t.cls = 'punct';
        const ch = t.text;
        if (ch === '{' || ch === '(' || ch === '[') stack.push(ch);
        else if (ch === '}' || ch === ')' || ch === ']') {
          const want = ch === '}' ? '{' : ch === ')' ? '(' : '[';
          const at = stack.lastIndexOf(want);
          if (at >= 0) stack.length = at;
          if (ch === ')') typeCtx = false;
        }
        if (ch === '=' || ch === ',') typeCtx = false;
        if (ch === ':' && prevSig && prevSig.type === 'variable' && stack.includes('(')) typeCtx = true;
        if (stack.length === 0) atTop = true;
        break;
      }
      case 'name': {
        const nx = nextSig(idx);
        const nextIsColon = nx && nx.type === 'punct' && nx.text === ':';
        if (atTop && stack.length === 0 && OP_KEYWORDS.has(t.text)) { t.cls = 'kw'; expectOpName = true; atTop = false; }
        else if (atTop && stack.length === 0 && t.text === 'fragment') { t.cls = 'kw'; expectFragName = true; atTop = false; }
        else if (expectFragName) { t.cls = 'fragname'; expectFragName = false; }
        else if (expectOpName && stack.length === 0) { t.cls = 'opname'; expectOpName = false; }
        else if (t.text === 'on' && ((prevSig && prevSig.type === 'spread') || (prevPrevSig && prevPrevSig.cls === 'fragname'))) { t.cls = 'kw'; }
        else if (expectOnType && prevSig && prevSig.text === 'on') { t.cls = 'type'; expectOnType = false; }
        else if (prevSig && prevSig.cls === 'kw' && prevSig.text === 'on') { t.cls = 'type'; }
        else if (typeCtx) t.cls = 'type';
        else if (inParens) {
          if (nextIsColon) t.cls = 'arg';
          else if (t.text === 'true' || t.text === 'false' || t.text === 'null') t.cls = 'const';
          else t.cls = 'enum';
        } else if (stack.length && top === '{') {
          if (prevSig && prevSig.type === 'spread') t.cls = 'field'; // fragment spread name
          else t.cls = nextIsColon ? 'alias' : 'field';
        } else if (SDL_KEYWORDS.has(t.text)) t.cls = 'kw';
        else t.cls = 'field';
        if (prevSig && prevSig.type === 'spread') expectOnType = t.text === 'on';
        break;
      }
      default: t.cls = 'punct';
    }
    prevPrevSig = prevSig;
    prevSig = t;
  }
  return tokens;
}

/** Highlight to an HTML string (the text is reproduced character for character). marks: Set of offsets to mark as bracket matches. */
export function highlight(src, marks) {
  const tokens = classify(tokenize(src));
  let html = '';
  for (const t of tokens) {
    const text = escapeHtml(t.text);
    if (t.cls === 'ws') { html += text; continue; }
    const mark = marks && marks.has(t.start) ? ' tk-match' : '';
    html += `<span class="tk-${t.cls}${mark}">${text}</span>`;
  }
  return html;
}

/** Find the bracket matching the one at `pos` (or null). Skips strings and comments via the tokenizer. */
export function matchBracket(src, pos) {
  const tokens = tokenize(src);
  const open = { '{': '}', '(': ')', '[': ']' };
  const close = { '}': '{', ')': '(', ']': '[' };
  const idx = tokens.findIndex((t) => t.type === 'punct' && t.start === pos && (open[t.text] || close[t.text]));
  if (idx < 0) return null;
  const t = tokens[idx];
  if (open[t.text]) {
    let depth = 0;
    for (let k = idx; k < tokens.length; k++) {
      const x = tokens[k];
      if (x.type !== 'punct') continue;
      if (x.text === t.text) depth++;
      else if (x.text === open[t.text]) { depth--; if (depth === 0) return x.start; }
    }
  } else {
    let depth = 0;
    for (let k = idx; k >= 0; k--) {
      const x = tokens[k];
      if (x.type !== 'punct') continue;
      if (x.text === t.text) depth++;
      else if (x.text === close[t.text]) { depth--; if (depth === 0) return x.start; }
    }
  }
  return null;
}

// ---------------------------------------------------------------------------------------------
// Operation discovery

/**
 * Find top-level definitions. Returns [{ kind: 'operation'|'fragment', opType, name, start, end, headerStart,
 * braceStart, varsRange, directives: [{name,start,end,argsStart,argsEnd}] }]
 */
export function parseDefinitions(src) {
  const tokens = tokenize(src).filter((t) => t.type !== 'ws' && t.type !== 'comment');
  const defs = [];
  let i = 0;
  const n = tokens.length;
  const isP = (t, ch) => t && t.type === 'punct' && t.text === ch;
  const skipBalanced = (k) => {
    // tokens[k] is an opening bracket; returns index of the matching closer or n-1
    const open = tokens[k].text;
    const closeCh = open === '(' ? ')' : open === '{' ? '}' : ']';
    let depth = 0;
    for (; k < n; k++) {
      if (tokens[k].type !== 'punct') continue;
      if (tokens[k].text === open) depth++;
      else if (tokens[k].text === closeCh) { depth--; if (depth === 0) return k; }
    }
    return n - 1;
  };
  while (i < n) {
    const t = tokens[i];
    if (isP(t, '{')) {
      const close = skipBalanced(i);
      defs.push({ kind: 'operation', opType: 'query', name: null, start: t.start, end: tokens[close].end, headerStart: t.start, braceStart: t.start, varsRange: null, directives: [], anonymousShorthand: true });
      i = close + 1;
    } else if (t.type === 'name' && OP_KEYWORDS.has(t.text)) {
      const def = { kind: 'operation', opType: t.text, name: null, start: t.start, end: t.end, headerStart: t.start, braceStart: -1, varsRange: null, directives: [] };
      let k = i + 1;
      if (tokens[k] && tokens[k].type === 'name') { def.name = tokens[k].text; k++; }
      if (isP(tokens[k], '(')) { const c = skipBalanced(k); def.varsRange = [tokens[k].start, tokens[c].end]; k = c + 1; }
      while (tokens[k] && tokens[k].type === 'directive') {
        const d = { name: tokens[k].text.slice(1), start: tokens[k].start, end: tokens[k].end, argsStart: -1, argsEnd: -1 };
        k++;
        if (isP(tokens[k], '(')) { const c = skipBalanced(k); d.argsStart = tokens[k].start; d.argsEnd = tokens[c].end; d.end = tokens[c].end; k = c + 1; }
        def.directives.push(d);
      }
      if (isP(tokens[k], '{')) {
        const c = skipBalanced(k);
        def.braceStart = tokens[k].start;
        def.end = tokens[c].end;
        i = c + 1;
      } else {
        def.braceStart = -1;
        def.end = tokens[Math.min(k, n) - 1] ? tokens[Math.min(k, n) - 1].end : def.end;
        i = Math.max(k, i + 1);
      }
      defs.push(def);
    } else if (t.type === 'name' && t.text === 'fragment') {
      const def = { kind: 'fragment', name: tokens[i + 1] ? tokens[i + 1].text : null, start: t.start };
      let k = i + 1;
      while (k < n && !isP(tokens[k], '{')) k++;
      const c = k < n ? skipBalanced(k) : n - 1;
      def.end = tokens[c] ? tokens[c].end : t.end;
      defs.push(def);
      i = c + 1;
    } else {
      i++;
    }
  }
  return defs;
}

export function getOperations(src) {
  return parseDefinitions(src).filter((d) => d.kind === 'operation');
}

/** Pick the operation to execute: the one containing the cursor, else the first. */
export function pickOperation(src, cursor) {
  const ops = getOperations(src);
  if (!ops.length) return null;
  if (typeof cursor === 'number') {
    const hit = ops.find((o) => cursor >= o.start && cursor <= o.end);
    if (hit) return hit;
  }
  return ops[0];
}

/** Variable definitions of an operation: [{ name, type, required, defaultValue }] */
export function parseVariableDefs(src, op) {
  if (!op || !op.varsRange) return [];
  const inner = src.slice(op.varsRange[0] + 1, op.varsRange[1] - 1);
  const toks = tokenize(inner).filter((t) => t.type !== 'ws' && t.type !== 'comment' && t.text !== ',');
  const out = [];
  let i = 0;
  while (i < toks.length) {
    if (toks[i].type === 'variable') {
      const name = toks[i].text.slice(1);
      i++;
      if (toks[i] && toks[i].text === ':') i++;
      let type = '';
      while (i < toks.length && toks[i].text !== '=' && toks[i].type !== 'variable' && toks[i].type !== 'directive') { type += toks[i].text; i++; }
      let defaultValue = null;
      if (toks[i] && toks[i].text === '=') {
        i++;
        let depth = 0;
        const start = i;
        while (i < toks.length && !(depth === 0 && toks[i].type === 'variable')) {
          if (['{', '[', '('].includes(toks[i].text)) depth++;
          if (['}', ']', ')'].includes(toks[i].text)) depth--;
          i++;
        }
        defaultValue = toks.slice(start, i).map((t) => t.text).join(' ');
      }
      out.push({ name, type, required: type.endsWith('!') && defaultValue === null, defaultValue });
    } else i++;
  }
  return out;
}

// ---------------------------------------------------------------------------------------------
// @athena directive editing

function parseDirectiveArgs(text) {
  // text: contents between the parentheses. Returns [{ key, value }] (value kept as raw text).
  const toks = tokenize(text).filter((t) => t.type !== 'ws' && t.type !== 'comment');
  const out = [];
  let i = 0;
  while (i < toks.length) {
    if (toks[i].type === 'name' && toks[i + 1] && toks[i + 1].text === ':') {
      const key = toks[i].text;
      i += 2;
      const start = i;
      let depth = 0;
      while (i < toks.length) {
        const t = toks[i];
        if (['{', '[', '('].includes(t.text) && t.type === 'punct') depth++;
        else if (['}', ']', ')'].includes(t.text) && t.type === 'punct') depth--;
        else if (depth === 0 && toks[i + 1] && toks[i + 1].text === ':' && toks[i].type === 'name' && i > start) break;
        i++;
      }
      let end = i;
      // a trailing comma belongs to the separator
      const slice = toks.slice(start, end).filter((t) => !(t.type === 'punct' && t.text === ',' ));
      out.push({ key, value: slice.length ? text.slice(slice[0].start, slice[slice.length - 1].end) : '' });
    } else i++;
  }
  return out;
}

function firstOperationWithBrace(src) {
  const ops = getOperations(src);
  return ops.find((o) => o.braceStart >= 0) || null;
}

/** Return the @athena directive of the first operation as an object { statistics: 'true', ... } or null. */
export function getAthenaDirective(src) {
  const op = firstOperationWithBrace(src);
  if (!op) return null;
  const d = op.directives.find((x) => x.name === 'athena');
  if (!d) return null;
  const args = d.argsStart >= 0 ? parseDirectiveArgs(src.slice(d.argsStart + 1, d.argsEnd - 1)) : [];
  const obj = {};
  for (const a of args) obj[a.key] = a.value;
  return obj;
}

/**
 * Set (value !== undefined / null) or remove (value === null) arguments of @athena of the first operation.
 * props: { key: true|false|number|string|null }, null removes the key. If no keys remain the directive disappears.
 */
export function setAthenaArgs(src, props) {
  const op = firstOperationWithBrace(src);
  if (!op) return src;
  const existing = op.directives.find((x) => x.name === 'athena');
  let args = [];
  if (existing && existing.argsStart >= 0) args = parseDirectiveArgs(src.slice(existing.argsStart + 1, existing.argsEnd - 1));
  for (const [key, val] of Object.entries(props)) {
    const idx = args.findIndex((a) => a.key === key);
    if (val === null) { if (idx >= 0) args.splice(idx, 1); continue; }
    const raw = typeof val === 'string' ? JSON.stringify(val) : String(val);
    if (idx >= 0) args[idx].value = raw; else args.push({ key, value: raw });
  }
  const rendered = args.length ? `@athena(${args.map((a) => `${a.key}: ${a.value}`).join(', ')})` : '';
  if (existing) {
    if (!rendered) {
      // remove the directive together with one adjacent space
      let s = existing.start;
      let e = existing.end;
      if (s > 0 && src[s - 1] === ' ') s--;
      else if (src[e] === ' ') e++;
      return src.slice(0, s) + src.slice(e);
    }
    return src.slice(0, existing.start) + rendered + src.slice(existing.end);
  }
  if (!rendered) return src;
  if (op.anonymousShorthand) {
    return src.slice(0, op.braceStart) + `query ${rendered} ` + src.slice(op.braceStart);
  }
  // Insert right before the first top-level `{`, after variables / other directives.
  const before = src.slice(0, op.braceStart);
  const trimmed = before.replace(/[ \t]+$/, '');
  const lastDir = op.directives.length ? op.directives[op.directives.length - 1] : null;
  const insertAt = lastDir ? lastDir.end : trimmed.length;
  const sep = ' ';
  const rest = src.slice(insertAt);
  return src.slice(0, insertAt) + sep + rendered + (rest.startsWith(' ') || rest.startsWith('\n') ? '' : ' ') + rest;
}

export function hasStatsDirective(src) {
  const d = getAthenaDirective(src);
  return !!d && d.statistics === 'true';
}

export function hasDryRunDirective(src) {
  const d = getAthenaDirective(src);
  return !!d && d.dryRun === 'true';
}

export function setStatsDirective(src, on) {
  return setAthenaArgs(src, on ? { statistics: true, explain: true } : { statistics: null, explain: null });
}

export function setDryRunDirective(src, on) {
  return setAthenaArgs(src, { dryRun: on ? true : null });
}

// ---------------------------------------------------------------------------------------------
// Formatter

const OPENERS = '([{';
const CLOSERS = ')]}';

function spaceBefore(prev, t) {
  if (!prev) return '';
  const p = prev.text;
  const x = t.text;
  if (t.type === 'punct') {
    if (x === ',' || x === ':' || x === '!' || x === ')' || x === ']') return '';
    if (x === '(' || x === '[') return p === ':' || p === '=' || p === ',' ? ' ' : '';
    if (x === '}') return ' ';
    if (x === '{') return p === '[' || p === '(' ? '' : ' ';
  }
  if (prev.type === 'punct' && (p === '(' || p === '[' || p === '$')) return '';
  if (prev.type === 'spread' && x !== 'on') return '';
  return ' ';
}

function joinTokens(parts) {
  let s = '';
  let prev = null;
  for (const t of parts) {
    s += spaceBefore(prev, t) + t.text;
    prev = t;
  }
  return s;
}

/** Split the inside of a parenthesised group into one chunk per argument / variable definition. */
function splitGroupItems(inner) {
  const items = [];
  let cur = [];
  let depth = 0;
  for (let k = 0; k < inner.length; k++) {
    const x = inner[k];
    const open = x.type === 'punct' && OPENERS.includes(x.text);
    const close = x.type === 'punct' && CLOSERS.includes(x.text);
    // a variable starts a new item only as a definition (`$a: Int`), not as the value of an argument (`after: $after`)
    const afterColon = cur.length > 0 && cur[cur.length - 1].text === ':';
    const startsItem = depth === 0 && ((x.type === 'name' && inner[k + 1] && inner[k + 1].text === ':') || (x.type === 'variable' && !afterColon));
    if (startsItem && cur.length) { items.push(cur); cur = []; }
    if (close) depth--;
    if (open) depth++;
    if (!(depth === 0 && x.type === 'punct' && x.text === ',' )) cur.push(x);
    else if (cur.length) { items.push(cur); cur = []; }
  }
  if (cur.length) items.push(cur);
  return items;
}

/**
 * Pretty-print a GraphQL executable document (operations, fragments). Comments are kept.
 * Returns the input unchanged if the brackets are unbalanced.
 */
export function prettify(src) {
  const raw = tokenize(src);
  const st = [];
  for (const t of raw) {
    if (t.type !== 'punct') continue;
    if (OPENERS.includes(t.text)) st.push(t.text);
    else if (CLOSERS.includes(t.text)) {
      const want = t.text === '}' ? '{' : t.text === ')' ? '(' : '[';
      if (st.pop() !== want) return src;
    }
  }
  if (st.length) return src;

  const toks = [];
  let nl = 0;
  for (const t of raw) {
    if (t.type === 'ws') { nl = (t.text.match(/\n/g) || []).length; continue; }
    toks.push({ ...t, nl });
    nl = 0;
  }

  const IND = '  ';
  const LIMIT = 100;
  const lines = [];
  let cur = '';
  let depth = 0;
  let prev = null;
  let prevPrev = null;
  let pendingBlank = false;
  const ind = () => IND.repeat(depth);
  const flush = () => { if (cur.trim() !== '') lines.push(cur.replace(/\s+$/, '')); cur = ''; };
  const newLine = (blank) => {
    flush();
    if ((blank || pendingBlank) && lines.length && lines[lines.length - 1] !== '') lines.push('');
    pendingBlank = false;
    cur = ind();
  };
  const setPrev = (t) => { prevPrev = prev; prev = t; };

  for (let i = 0; i < toks.length; i++) {
    const t = toks[i];

    if (t.type === 'comment') {
      const trailing = t.nl === 0 && prev && !(prev.type === 'comment');
      if (trailing && cur.trim() !== '') { cur += ' ' + t.text; flush(); cur = ind(); }
      else if (trailing && lines.length) { lines[lines.length - 1] += ' ' + t.text; }
      else { newLine(t.nl > 1); cur += t.text; flush(); cur = ind(); }
      setPrev(t);
      continue;
    }

    if (t.type === 'punct' && t.text === '(') {
      // gather the group
      let d = 0;
      let j = i;
      for (; j < toks.length; j++) {
        const x = toks[j];
        if (x.type === 'punct' && OPENERS.includes(x.text)) d++;
        if (x.type === 'punct' && CLOSERS.includes(x.text)) { d--; if (d === 0) break; }
      }
      const parts = toks.slice(i, j + 1);
      const inner = parts.slice(1, -1);
      const attach = prev && ((prev.type === 'name' && !['query', 'mutation', 'subscription'].includes(prev.text)) || prev.type === 'directive') ? '' : ' ';
      if (parts.some((x) => x.type === 'comment')) {
        cur += attach + src.slice(parts[0].start, parts[parts.length - 1].end);
      } else {
        const inline = '(' + joinTokens(inner).replace(/^\s+/, '') + ')';
        if ((cur + attach + inline).length <= LIMIT) cur += attach + inline;
        else {
          const items = splitGroupItems(inner);
          cur += attach + '(';
          flush();
          for (const it of items) lines.push(ind() + IND + joinTokens(it).replace(/^\s+/, ''));
          cur = ind() + ')';
        }
      }
      setPrev(parts[parts.length - 1]);
      i = j;
      continue;
    }

    if (t.type === 'punct' && t.text === '{') {
      cur += (cur.trim() === '' ? '' : ' ') + '{';
      flush();
      depth++;
      cur = ind();
      setPrev(t);
      continue;
    }

    if (t.type === 'punct' && t.text === '}') {
      flush();
      depth = Math.max(0, depth - 1);
      cur = ind() + '}';
      flush();
      cur = ind();
      if (depth === 0) pendingBlank = true;
      setPrev(t);
      continue;
    }

    if (t.type === 'punct' && t.text === ',') { setPrev(t); continue; }

    const startsSelection = depth > 0 && (t.type === 'name' || t.type === 'spread');
    if (startsSelection) {
      const continuing = prev && (
        (prev.type === 'punct' && prev.text === ':') ||
        prev.type === 'spread' ||
        (prev.type === 'name' && prev.text === 'on' && prevPrev && prevPrev.type === 'spread'));
      if (continuing) cur += (cur.endsWith(' ') || cur.trim() === '' || (prev.type === 'spread' && t.text !== 'on') ? '' : ' ') + t.text;
      else {
        const blank = t.nl > 1 && prev && !(prev.type === 'punct' && prev.text === '{');
        newLine(blank);
        cur += t.text;
      }
      setPrev(t);
      continue;
    }

    // top-level or inline token
    if (depth === 0 && cur.trim() === '') { newLine(false); }
    const sp = cur.trim() === '' ? '' : spaceBefore(prev, t);
    cur += sp + t.text;
    setPrev(t);
  }
  flush();
  while (lines.length && lines[lines.length - 1] === '') lines.pop();
  return lines.join('\n') + '\n';
}

// ---------------------------------------------------------------------------------------------
// Misc helpers

/** Position -> { line, col } (1-based). */
export function posToLineCol(src, pos) {
  let line = 1;
  let last = -1;
  for (let i = 0; i < pos && i < src.length; i++) if (src[i] === '\n') { line++; last = i; }
  return { line, col: pos - last };
}

/** Parse a block of "Name: value" lines into an object. Invalid lines are returned in `errors`. */
export function parseHeaderLines(text) {
  const headers = {};
  const errors = [];
  for (const [idx, rawLine] of String(text || '').split(/\r?\n/).entries()) {
    const line = rawLine.trim();
    if (!line || line.startsWith('#')) continue;
    const m = /^([A-Za-z0-9!#$%&'*+.^_`|~-]+)\s*:\s*(.*)$/.exec(line);
    if (!m) { errors.push(`рядок ${idx + 1}: очікується «Ім'я: значення»`); continue; }
    headers[m[1]] = m[2];
  }
  return { headers, errors };
}

export function headersToLines(obj) {
  return Object.entries(obj || {}).map(([k, v]) => `${k}: ${v}`).join('\n');
}

/** JSON highlighter for the variables editor (reproduces the text exactly). */
export function highlightJson(src) {
  const re = /("(?:\\.|[^"\\\n])*"?)(\s*:)?|(-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)|(\btrue\b|\bfalse\b|\bnull\b)|([\s\S])/g;
  let html = '';
  let m;
  while ((m = re.exec(src)) !== null) {
    if (m[1] !== undefined) {
      html += `<span class="tk-${m[2] ? 'arg' : 'str'}">${escapeHtml(m[1])}</span>${m[2] ? escapeHtml(m[2]) : ''}`;
    } else if (m[3] !== undefined) html += `<span class="tk-num">${m[3]}</span>`;
    else if (m[4] !== undefined) html += `<span class="tk-const">${m[4]}</span>`;
    else html += escapeHtml(m[5]);
  }
  return html;
}
