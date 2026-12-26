// Schema-aware autocomplete for GraphQL text. Pure: computeCompletions(text, cursor, schemaIndex).
// Context is found by walking the tokens before the word being typed and keeping a stack of
// selection sets / argument lists / input objects / lists with the schema type of each.

import { tokenize, pickOperation, parseVariableDefs } from './gql.js';
import { fieldOf, unwrapType, typeToString, isRequiredArg } from './schemamodel.js';

const OP_TYPES = ['query', 'mutation', 'subscription'];

/**
 * @returns {null | { from: number, to: number, context: string, items: Array<{label, insert, detail, doc, kind}> }}
 */
export function computeCompletions(text, cursor, index, { force = false } = {}) {
  if (!index) return null;
  const tokens = tokenize(text);
  // inside a string or comment: nothing
  for (const t of tokens) {
    if (cursor > t.start && cursor <= t.end && (t.type === 'comment' || (t.type === 'string' && (cursor < t.end || !/"$/.test(t.text) || t.text.length < 2)))) return null;
    if (t.start >= cursor) break;
  }

  // the word being typed (with an optional leading @ or $)
  let from = cursor;
  while (from > 0 && /[A-Za-z0-9_]/.test(text[from - 1])) from--;
  if (from > 0 && (text[from - 1] === '@' || text[from - 1] === '$')) from--;
  const prefix = text.slice(from, cursor);
  if (!force && prefix === '') return null;

  const sig = tokens.filter((t) => t.type !== 'ws' && t.type !== 'comment' && t.end <= from);
  const ctx = walk(sig, index, text);
  const top = ctx.stack[ctx.stack.length - 1];
  const prev = sig[sig.length - 1] || null;
  const word = prefix.replace(/^[@$]/, '');
  const items = [];
  let context = 'none';

  const add = (label, insert, detail, doc, kind, extra = {}) => items.push({ label, insert: insert ?? label, detail: detail || '', doc: doc || '', kind, ...extra });

  const typeNamesFor = (pred) => {
    for (const t of index.types.values()) if (!t.name.startsWith('__') && pred(t)) add(t.name, t.name, t.kind.toLowerCase().replace('_', ' '), t.description, 'type');
  };

  const valueItems = (typeRef) => {
    const u = typeRef ? unwrapType(typeRef) : null;
    if (u && u.kind === 'ENUM') {
      const t = index.types.get(u.name);
      for (const v of (t && t.enumValues) || []) add(v.name, v.name, u.name, v.description, 'enum');
    } else if (u && u.name === 'Boolean') {
      add('true', 'true', 'Boolean', '', 'value');
      add('false', 'false', 'Boolean', '', 'value');
    }
    add('null', 'null', '', '', 'value');
  };

  const isValuePosition = () => {
    if (!top) return false;
    if (top.kind === 'list') return true;
    return !!prev && prev.type === 'punct' && prev.text === ':';
  };

  if (prefix.startsWith('@')) {
    context = 'directive';
    for (const d of index.directives) add('@' + d.name, '@' + d.name, (d.args || []).length ? `(${d.args.map((a) => a.name).join(', ')})` : '', d.description, 'directive');
  } else if (prefix.startsWith('$')) {
    context = 'variable';
    const op = pickOperation(text, cursor);
    for (const v of parseVariableDefs(text, op)) add('$' + v.name, '$' + v.name, v.type, '', 'variable');
  } else if (!top) {
    // top level
    context = 'top';
    if (ctx.state === 'fragOnType') typeNamesFor((t) => ['OBJECT', 'INTERFACE', 'UNION'].includes(t.kind));
    else if (ctx.state === 'root') for (const k of [...OP_TYPES, 'fragment']) add(k, k, 'ключове слово', '', 'keyword');
  } else if (top.kind === 'sel') {
    if (top.expectOnType) {
      context = 'type-condition';
      typeNamesFor((t) => ['OBJECT', 'INTERFACE', 'UNION'].includes(t.kind));
    } else if (top.afterSpread && prev && prev.type === 'spread') {
      context = 'spread';
      add('on', 'on', 'inline fragment', '', 'keyword');
    } else {
      context = 'field';
      const type = top.type ? index.types.get(top.type) : null;
      if (type) {
        for (const f of type.fields || []) {
          const u = unwrapType(f.type);
          const req = (f.args || []).some(isRequiredArg);
          add(f.name, f.name, typeToString(f.type), f.description, 'field', { deprecated: !!f.isDeprecated, hasRequiredArgs: req, composite: ['OBJECT', 'INTERFACE', 'UNION'].includes(u.kind), argCount: (f.args || []).length });
        }
        add('__typename', '__typename', 'String!', 'Назва типу об\'єкта', 'field');
        if (type.kind === 'INTERFACE' || type.kind === 'UNION') add('...', '... on ', 'inline fragment', '', 'keyword');
      }
    }
  } else if (top.kind === 'args' || top.kind === 'obj' || top.kind === 'list') {
    if (top.kind === 'args' && top.owner === 'vars') {
      if (isValuePosition()) {
        context = 'variable-type';
        typeNamesFor((t) => ['SCALAR', 'ENUM', 'INPUT_OBJECT'].includes(t.kind));
      } else context = 'none';
    } else if (isValuePosition()) {
      context = 'value';
      valueItems(top.kind === 'list' ? top.valueType : top.curArg && top.curArg.type);
    } else if (top.kind === 'list') {
      context = 'value';
      valueItems(top.valueType);
    } else {
      context = 'argument';
      const defs = top.kind === 'args' ? top.args : top.fields;
      for (const a of defs || []) {
        if (top.used.has(a.name)) continue;
        const req = isRequiredArg(a);
        add(a.name, a.name + ': ', typeToString(a.type) + (a.defaultValue != null ? ` = ${a.defaultValue}` : ''), a.description, 'arg', { required: req });
      }
    }
  }

  if (!items.length) return null;
  const lower = word.toLowerCase();
  const startsWith = [];
  const contains = [];
  for (const it of items) {
    const name = it.label.replace(/^[@$]/, '').toLowerCase();
    if (!lower) startsWith.push(it);
    else if (name.startsWith(lower)) startsWith.push(it);
    else if (name.startsWith('__') && !lower.startsWith('_')) continue;
    else if (name.includes(lower) || (lower.length >= 3 && fuzzy(name, lower))) contains.push(it);
  }
  const rank = (a, b) => (b.required ? 1 : 0) - (a.required ? 1 : 0) || (a.deprecated ? 1 : 0) - (b.deprecated ? 1 : 0) || (a.label.startsWith('__') ? 1 : 0) - (b.label.startsWith('__') ? 1 : 0);
  startsWith.sort(rank);
  const result = startsWith.concat(contains).slice(0, 80);
  // do not offer a single exact match that is already fully typed
  if (!force && result.length === 1 && result[0].label.replace(/^[@$]/, '') === word && !result[0].insert.endsWith(': ')) return null;
  if (!result.length) return null;
  return { from, to: cursor, context, items: result };
}

function fuzzy(name, pat) {
  let i = 0;
  for (const ch of name) if (ch === pat[i]) { i++; if (i === pat.length) return true; }
  return false;
}

// ---------------------------------------------------------------------------------------------

function walk(tokens, index, text) {
  const stack = [];
  let opType = 'query';
  let state = 'root'; // root | opHeader | fragName | fragAfterName | fragOn | fragOnType
  let fragType = null;
  const rootTypeFor = (op) => {
    const t = op === 'mutation' ? index.mutationType : op === 'subscription' ? index.subscriptionType : index.queryType;
    return t ? t.name : null;
  };
  const nextSig = (i) => tokens[i + 1] || null;
  const top = () => stack[stack.length - 1];

  for (let i = 0; i < tokens.length; i++) {
    const t = tokens[i];
    const tp = top();
    if (t.type === 'name') {
      if (!tp) {
        if (OP_TYPES.includes(t.text) && (state === 'root')) { opType = t.text; state = 'opHeader'; }
        else if (t.text === 'fragment' && state === 'root') state = 'fragName';
        else if (state === 'fragName') state = 'fragAfterName';
        else if (state === 'fragAfterName' && t.text === 'on') state = 'fragOnType';
        else if (state === 'fragOnType') { fragType = t.text; state = 'fragTyped'; }
      } else if (tp.kind === 'sel') {
        if (tp.afterSpread && t.text === 'on') { tp.expectOnType = true; tp.afterSpread = false; }
        else if (tp.expectOnType) { tp.inlineType = t.text; tp.expectOnType = false; tp.afterSpread = false; tp.inlineSpread = true; }
        else if (tp.afterSpread) { tp.afterSpread = false; tp.pendingField = null; }
        else {
          const nx = nextSig(i);
          if (nx && nx.type === 'punct' && nx.text === ':') { /* alias */ }
          else { tp.pendingField = t.text; tp.pendingDef = fieldOf(index.types.get(tp.type), t.text); tp.inlineSpread = false; }
        }
      } else if (tp.kind === 'args' || tp.kind === 'obj') {
        const nx = nextSig(i);
        if (nx && nx.type === 'punct' && nx.text === ':') {
          tp.used.add(t.text);
          const defs = tp.kind === 'args' ? tp.args : tp.fields;
          tp.curArg = (defs || []).find((a) => a.name === t.text) || null;
        }
      }
    } else if (t.type === 'directive') {
      if (tp && tp.kind === 'sel') tp.pendingDirective = t.text.slice(1);
      else if (!tp) state = state === 'root' ? 'root' : state;
      if (!tp) stack.pendingRootDirective = t.text.slice(1);
    } else if (t.type === 'spread') {
      if (tp && tp.kind === 'sel') { tp.afterSpread = true; tp.pendingField = null; tp.inlineType = null; tp.inlineSpread = false; }
    } else if (t.type === 'punct') {
      const ch = t.text;
      if (ch === '{') {
        if (!tp) {
          const typeName = state === 'fragTyped' ? fragType : rootTypeFor(opType);
          stack.push({ kind: 'sel', type: typeName });
          state = 'root';
        } else if (tp.kind === 'sel') {
          let typeName = null;
          if (tp.inlineSpread || tp.afterSpread || tp.inlineType) typeName = tp.inlineType || tp.type;
          else if (tp.pendingDef) typeName = unwrapType(tp.pendingDef.type).name;
          tp.pendingField = null;
          tp.pendingDef = null;
          tp.afterSpread = false;
          tp.inlineSpread = false;
          tp.inlineType = null;
          stack.push({ kind: 'sel', type: typeName });
        } else {
          const tn = tp.kind === 'list' ? (tp.valueType ? unwrapType(tp.valueType).name : null) : (tp.curArg ? unwrapType(tp.curArg.type).name : null);
          const it = tn ? index.types.get(tn) : null;
          stack.push({ kind: 'obj', fields: it ? it.inputFields || [] : [], used: new Set(), curArg: null });
        }
      } else if (ch === '(') {
        if (!tp) {
          stack.push({ kind: 'args', owner: 'vars', args: [], used: new Set(), curArg: null });
        } else if (tp.kind === 'sel') {
          let args = [];
          let owner = 'field';
          if (tp.pendingDirective) {
            const d = index.directives.find((x) => x.name === tp.pendingDirective);
            args = d ? d.args || [] : [];
            owner = 'directive';
          } else if (tp.pendingDef) args = tp.pendingDef.args || [];
          stack.push({ kind: 'args', owner, args, used: new Set(), curArg: null });
        }
      } else if (ch === '[') {
        if (tp && (tp.kind === 'args' || tp.kind === 'obj' || tp.kind === 'list')) {
          const vt = tp.kind === 'list' ? tp.valueType : tp.curArg ? tp.curArg.type : null;
          stack.push({ kind: 'list', valueType: vt });
        } else if (tp && tp.kind === 'args' && tp.owner === 'vars') stack.push({ kind: 'list', valueType: null });
      } else if (ch === '}' || ch === ')' || ch === ']') {
        const want = ch === '}' ? ['sel', 'obj'] : ch === ')' ? ['args'] : ['list'];
        // pop up to and including the matching frame
        for (let k = stack.length - 1; k >= 0; k--) {
          if (want.includes(stack[k].kind)) {
            const popped = stack.splice(k);
            const parent = stack[stack.length - 1];
            if (parent && parent.kind === 'sel') {
              if (popped[0].kind === 'args' && popped[0].owner === 'directive') parent.pendingDirective = null;
              if (popped[0].kind === 'sel') { parent.pendingField = null; parent.pendingDef = null; }
            }
            break;
          }
        }
        if (!stack.length) state = 'root';
      }
    }
  }
  return { stack, state, opType };
}
