// Introspection helpers: query text, type-ref utilities, SDL printer, starter-query generator. Pure (no DOM).

export const BUILTIN_SCALARS = new Set(['String', 'Int', 'Float', 'Boolean', 'ID']);
export const BUILTIN_DIRECTIVES = new Set(['skip', 'include', 'deprecated', 'specifiedBy', 'oneOf']);

const TYPE_REF = `
fragment TypeRef on __Type {
  kind name
  ofType { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name } } } } } } }
}`;

/** Introspection queries from richest to the most conservative; the client falls back when the server rejects fields. */
export function introspectionQueries() {
  const make = ({ applied, spec, repeatable, deprecatedInputs }) => `query IntrospectionQuery {
  __schema {
    queryType { name } mutationType { name } subscriptionType { name }
    types { ...FullType }
    directives { name description locations${repeatable ? ' isRepeatable' : ''} args${deprecatedInputs ? '(includeDeprecated: true)' : ''} { ...InputValue } }
  }
}
fragment FullType on __Type {
  kind name description${spec ? ' specifiedByURL' : ''}${applied ? ' appliedDirectives { name args { name value } }' : ''}
  fields(includeDeprecated: true) { name description args${deprecatedInputs ? '(includeDeprecated: true)' : ''} { ...InputValue } type { ...TypeRef } isDeprecated deprecationReason${applied ? ' appliedDirectives { name args { name value } }' : ''} }
  inputFields${deprecatedInputs ? '(includeDeprecated: true)' : ''} { ...InputValue }
  interfaces { ...TypeRef }
  enumValues(includeDeprecated: true) { name description isDeprecated deprecationReason }
  possibleTypes { ...TypeRef }
}
fragment InputValue on __InputValue { name description type { ...TypeRef } defaultValue }
${TYPE_REF}`;
  return [
    make({ applied: true, spec: true, repeatable: true, deprecatedInputs: false }),
    make({ applied: false, spec: true, repeatable: true, deprecatedInputs: false }),
    make({ applied: false, spec: false, repeatable: false, deprecatedInputs: false }),
  ];
}

/** `[Int!]!` style string of a type ref. */
export function typeToString(t) {
  if (!t) return '?';
  if (t.kind === 'NON_NULL') return typeToString(t.ofType) + '!';
  if (t.kind === 'LIST') return '[' + typeToString(t.ofType) + ']';
  return t.name || '?';
}

/** Innermost named type of a ref: { name, kind, list, nonNull }. */
export function unwrapType(t) {
  let list = false;
  let nonNull = t && t.kind === 'NON_NULL';
  let cur = t;
  while (cur && (cur.kind === 'NON_NULL' || cur.kind === 'LIST')) {
    if (cur.kind === 'LIST') list = true;
    cur = cur.ofType;
  }
  return { name: cur ? cur.name : null, kind: cur ? cur.kind : null, list, nonNull };
}

export function isRequiredArg(arg) {
  return arg.type && arg.type.kind === 'NON_NULL' && (arg.defaultValue === null || arg.defaultValue === undefined);
}

/** Build lookup structures from the `__schema` object. */
export function buildSchemaIndex(schema) {
  const types = new Map();
  for (const t of schema.types || []) types.set(t.name, t);
  const root = (r) => (r && r.name ? types.get(r.name) || null : null);
  return {
    raw: schema,
    types,
    queryType: root(schema.queryType),
    mutationType: root(schema.mutationType),
    subscriptionType: root(schema.subscriptionType),
    directives: schema.directives || [],
    typeNames: [...types.keys()].filter((n) => !n.startsWith('__')).sort((a, b) => a.localeCompare(b)),
  };
}

export function fieldOf(type, name) {
  if (!type || !type.fields) return null;
  return type.fields.find((f) => f.name === name) || null;
}

// ---------------------------------------------------------------------------------------------
// SDL

function descriptionSdl(desc, indent) {
  if (!desc) return '';
  const pad = ' '.repeat(indent);
  if (!desc.includes('\n') && !desc.includes('"') && desc.length < 100) return `${pad}"${desc.replace(/\\/g, '\\\\')}"\n`;
  const body = desc.replace(/"""/g, '\\"""').split('\n').map((l) => (l ? pad + l : l)).join('\n');
  return `${pad}"""\n${body}\n${pad}"""\n`;
}

function argsSdl(args, indent) {
  if (!args || !args.length) return '';
  const hasDesc = args.some((a) => a.description);
  if (!hasDesc) return '(' + args.map(argSdl).join(', ') + ')';
  const pad = ' '.repeat(indent + 2);
  return '(\n' + args.map((a) => descriptionSdl(a.description, indent + 2) + pad + argSdl(a)).join('\n') + '\n' + ' '.repeat(indent) + ')';
}

function argSdl(a) {
  return `${a.name}: ${typeToString(a.type)}${a.defaultValue !== null && a.defaultValue !== undefined ? ' = ' + a.defaultValue : ''}`;
}

function deprecatedSdl(x) {
  if (!x.isDeprecated) return '';
  return x.deprecationReason ? ` @deprecated(reason: ${JSON.stringify(x.deprecationReason)})` : ' @deprecated';
}

function appliedSdl(x) {
  if (!x.appliedDirectives || !x.appliedDirectives.length) return '';
  return x.appliedDirectives.map((d) => ' @' + d.name + (d.args && d.args.length ? '(' + d.args.map((a) => `${a.name}: ${a.value}`).join(', ') + ')' : '')).join('');
}

/** SDL text of a single type. */
export function typeToSdl(t) {
  let out = descriptionSdl(t.description, 0);
  switch (t.kind) {
    case 'SCALAR':
      out += `scalar ${t.name}${t.specifiedByURL ? ` @specifiedBy(url: ${JSON.stringify(t.specifiedByURL)})` : ''}${appliedSdl(t)}\n`;
      break;
    case 'ENUM':
      out += `enum ${t.name}${appliedSdl(t)} {\n` + (t.enumValues || []).map((v) => descriptionSdl(v.description, 2) + `  ${v.name}${deprecatedSdl(v)}\n`).join('') + '}\n';
      break;
    case 'INPUT_OBJECT':
      out += `input ${t.name}${appliedSdl(t)} {\n` + (t.inputFields || []).map((f) => descriptionSdl(f.description, 2) + `  ${argSdl(f)}\n`).join('') + '}\n';
      break;
    case 'UNION':
      out += `union ${t.name}${appliedSdl(t)} = ${(t.possibleTypes || []).map((p) => p.name).join(' | ')}\n`;
      break;
    case 'INTERFACE':
    case 'OBJECT': {
      const kw = t.kind === 'OBJECT' ? 'type' : 'interface';
      const impl = t.interfaces && t.interfaces.length ? ' implements ' + t.interfaces.map((i) => i.name).join(' & ') : '';
      out += `${kw} ${t.name}${impl}${appliedSdl(t)} {\n` + (t.fields || []).map((f) => descriptionSdl(f.description, 2) + `  ${f.name}${argsSdl(f.args, 2)}: ${typeToString(f.type)}${deprecatedSdl(f)}${appliedSdl(f)}\n`).join('') + '}\n';
      break;
    }
    default:
      out += `# ${t.kind} ${t.name}\n`;
  }
  return out;
}

export function directiveToSdl(d) {
  return descriptionSdl(d.description, 0) + `directive @${d.name}${argsSdl(d.args, 0)}${d.isRepeatable ? ' repeatable' : ''} on ${(d.locations || []).join(' | ')}\n`;
}

/** Whole schema as SDL (introspection types and built-in scalars/directives are skipped). */
export function schemaToSdl(schema) {
  const parts = [];
  const qn = schema.queryType && schema.queryType.name;
  const mn = schema.mutationType && schema.mutationType.name;
  const sn = schema.subscriptionType && schema.subscriptionType.name;
  if ((qn && qn !== 'Query') || (mn && mn !== 'Mutation') || (sn && sn !== 'Subscription')) {
    parts.push(`schema {\n${qn ? `  query: ${qn}\n` : ''}${mn ? `  mutation: ${mn}\n` : ''}${sn ? `  subscription: ${sn}\n` : ''}}\n`);
  }
  const order = { OBJECT: 1, INTERFACE: 2, UNION: 3, INPUT_OBJECT: 4, ENUM: 5, SCALAR: 6 };
  const types = (schema.types || [])
    .filter((t) => !t.name.startsWith('__') && !(t.kind === 'SCALAR' && BUILTIN_SCALARS.has(t.name)))
    .slice()
    .sort((a, b) => {
      const rank = (t) => (t.name === qn ? 0 : t.name === mn ? 0.1 : t.name === sn ? 0.2 : order[t.kind] || 9);
      return rank(a) - rank(b) || a.name.localeCompare(b.name);
    });
  for (const d of (schema.directives || []).filter((x) => !BUILTIN_DIRECTIVES.has(x.name))) parts.push(directiveToSdl(d));
  for (const t of types) parts.push(typeToSdl(t));
  return parts.join('\n');
}

// ---------------------------------------------------------------------------------------------
// Starter query

const LIMIT_ARGS = new Set(['first', 'take', 'limit', 'pageSize', 'top']);

function sampleValue(index, typeRef, depth = 0) {
  const u = unwrapType(typeRef);
  const wrap = (v) => (u.list ? [v] : v);
  if (u.kind === 'SCALAR') {
    switch (u.name) {
      case 'Int': return wrap(10);
      case 'Float': return wrap(1.5);
      case 'Boolean': return wrap(true);
      case 'ID': return wrap('1');
      case 'String': return wrap('');
      case 'Date': return wrap('2024-01-01');
      case 'DateTime': return wrap('2024-01-01T00:00:00Z');
      case 'Long': case 'BigInt': return wrap('1');
      case 'Decimal': case 'BigDecimal': return wrap('1.0');
      default: return wrap('');
    }
  }
  if (u.kind === 'ENUM') {
    const t = index.types.get(u.name);
    return wrap(t && t.enumValues && t.enumValues.length ? t.enumValues[0].name : '');
  }
  if (u.kind === 'INPUT_OBJECT') {
    const t = index.types.get(u.name);
    const obj = {};
    if (t && depth < 3) for (const f of t.inputFields || []) if (isRequiredArg(f)) obj[f.name] = sampleValue(index, f.type, depth + 1);
    return wrap(obj);
  }
  return null;
}

function scalarFieldNames(index, type, max = 14) {
  const out = [];
  for (const f of type.fields || []) {
    if (f.isDeprecated) continue;
    if ((f.args || []).some(isRequiredArg)) continue;
    const u = unwrapType(f.type);
    if (u.kind === 'SCALAR' || u.kind === 'ENUM') out.push(f.name);
    if (out.length >= max) break;
  }
  return out;
}

function selectionFor(index, typeName, indent, depth = 0) {
  const type = index.types.get(typeName);
  if (!type || !type.fields) return '';
  const pad = '  '.repeat(indent);
  const scalars = scalarFieldNames(index, type);
  // connection shapes: descend into nodes/items/edges.node
  const connKey = ['nodes', 'items'].find((k) => fieldOf(type, k));
  const edges = fieldOf(type, 'edges');
  const lines = [];
  if (connKey && depth < 2) {
    const f = fieldOf(type, connKey);
    const u = unwrapType(f.type);
    lines.push(`${pad}${connKey} {\n${selectionFor(index, u.name, indent + 1, depth + 1)}${pad}}`);
    for (const extra of ['totalCount']) if (fieldOf(type, extra)) lines.push(`${pad}${extra}`);
    if (fieldOf(type, 'pageInfo')) lines.push(`${pad}pageInfo { hasNextPage endCursor }`);
  } else if (edges && depth < 2) {
    const nodeType = unwrapType(edges.type);
    const et = index.types.get(nodeType.name);
    const nodeField = et && fieldOf(et, 'node');
    if (nodeField) lines.push(`${pad}edges {\n${pad}  node {\n${selectionFor(index, unwrapType(nodeField.type).name, indent + 2, depth + 1)}${pad}  }\n${pad}}`);
    if (fieldOf(type, 'totalCount')) lines.push(`${pad}totalCount`);
    if (fieldOf(type, 'pageInfo')) lines.push(`${pad}pageInfo { hasNextPage endCursor }`);
  } else {
    for (const s of scalars) lines.push(`${pad}${s}`);
    if (!scalars.length) {
      // object-only type: take the first object-typed field
      for (const f of type.fields) {
        const u = unwrapType(f.type);
        if ((u.kind === 'OBJECT') && depth < 2 && !(f.args || []).some(isRequiredArg)) {
          lines.push(`${pad}${f.name} {\n${selectionFor(index, u.name, indent + 1, depth + 1)}${pad}}`);
          break;
        }
      }
    }
  }
  if (!lines.length) lines.push(`${pad}__typename`);
  return lines.join('\n') + '\n';
}

/**
 * Starter query for a root field. Returns { query, variables }.
 * Required arguments become variables; optional paging arguments (first/take/limit) get a literal 10.
 */
export function buildStarterQuery(index, rootKind, field) {
  const varDefs = [];
  const callArgs = [];
  const variables = {};
  for (const a of field.args || []) {
    if (isRequiredArg(a)) {
      varDefs.push(`$${a.name}: ${typeToString(a.type)}`);
      callArgs.push(`${a.name}: $${a.name}`);
      variables[a.name] = sampleValue(index, a.type);
    } else if (LIMIT_ARGS.has(a.name) && unwrapType(a.type).name === 'Int') {
      callArgs.push(`${a.name}: 10`);
    }
  }
  const u = unwrapType(field.type);
  const opName = field.name.charAt(0).toUpperCase() + field.name.slice(1);
  const head = `${rootKind} ${opName}${varDefs.length ? `(${varDefs.join(', ')})` : ''}`;
  let body = `  ${field.name}${callArgs.length ? `(${callArgs.join(', ')})` : ''}`;
  if (u.kind === 'OBJECT' || u.kind === 'INTERFACE' || u.kind === 'UNION') {
    const sel = u.kind === 'UNION' ? '    __typename\n' : selectionFor(index, u.name, 2);
    body += ` {\n${sel}  }`;
  }
  return { query: `${head} {\n${body}\n}\n`, variables };
}
