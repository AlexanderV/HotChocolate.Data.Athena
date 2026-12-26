// Tiny mock GraphQL server for exercising the frontend without the real backend.
//   node tools/mock-server.mjs            (PORT env, default 5080)
// Implements: GET /health/live, POST and QUERY /graphql with introspection, a mini executor (selection sets, aliases, variables),
// fake data, extensions.athena (statistics + explain), role masking (X-Demo-Role: viewer), a guard-rail error,
// partial data + errors, a slow field, a 502 trigger and a huge payload.
// HTTP QUERY: handled like POST; a mutation over QUERY gets 405 + Allow: POST; with MOCK_REJECT_QUERY=1 the connection is dropped
// (imitates a proxy that does not know the method); every /graphql response carries Accept-Query.

import http from 'node:http';
import { tokenize } from '../js/gql.js';
import { buildIntrospection } from './mock-schema.mjs';

const PORT = Number(process.env.PORT || 5080);
const introspection = buildIntrospection();

// ---------------------------------------------------------------------------------------------
// Parser (just enough GraphQL for the demo queries)

function parse(src) {
  const toks = tokenize(src).filter((t) => t.type !== 'ws' && t.type !== 'comment' && t.text !== ',');
  let i = 0;
  const peek = () => toks[i];
  const next = () => toks[i++];
  const is = (text) => toks[i] && toks[i].text === text;
  const expect = (text) => { if (!is(text)) throw new Error(`Syntax Error: Expected "${text}" but found "${toks[i] ? toks[i].text : '<EOF>'}".`); return next(); };

  function value() {
    const t = next();
    if (!t) throw new Error('Syntax Error: Unexpected <EOF>.');
    if (t.type === 'variable') return { kind: 'var', name: t.text.slice(1) };
    if (t.type === 'number') return Number(t.text);
    if (t.type === 'string') return t.text.startsWith('"""') ? t.text.slice(3, -3) : JSON.parse(t.text);
    if (t.text === '[') { const arr = []; while (!is(']')) { if (!peek()) throw new Error('Syntax Error: Unexpected <EOF>.'); arr.push(value()); } next(); return arr; }
    if (t.text === '{') { const obj = {}; while (!is('}')) { const k = next(); expect(':'); obj[k.text] = value(); } next(); return obj; }
    if (t.text === 'true') return true;
    if (t.text === 'false') return false;
    if (t.text === 'null') return null;
    return { kind: 'enum', name: t.text };
  }
  function args() {
    const out = {};
    if (!is('(')) return out;
    next();
    while (!is(')')) { const k = next(); expect(':'); out[k.text] = value(); }
    next();
    return out;
  }
  function directives() {
    const out = [];
    while (peek() && peek().type === 'directive') { const name = next().text.slice(1); out.push({ name, args: args() }); }
    return out;
  }
  function selectionSet() {
    expect('{');
    const sels = [];
    while (!is('}')) {
      if (!peek()) throw new Error('Syntax Error: Expected Name, found <EOF>.');
      if (peek().type === 'spread') {
        next();
        if (is('on')) { next(); const on = next().text; const dirs = directives(); sels.push({ inline: true, on, directives: dirs, selections: selectionSet() }); }
        else { const name = next().text; sels.push({ spread: name, directives: directives() }); }
        continue;
      }
      let name = next().text;
      let alias = null;
      if (is(':')) { next(); alias = name; name = next().text; }
      const a = args();
      const d = directives();
      const sub = is('{') ? selectionSet() : null;
      sels.push({ name, alias, args: a, directives: d, selections: sub });
    }
    next();
    return sels;
  }
  const doc = { operations: [], fragments: {} };
  while (i < toks.length) {
    const t = peek();
    if (t.text === '{') { doc.operations.push({ type: 'query', name: null, directives: [], selections: selectionSet() }); continue; }
    if (t.text === 'fragment') { next(); const name = next().text; expect('on'); const on = next().text; directives(); doc.fragments[name] = { on, selections: selectionSet() }; continue; }
    if (['query', 'mutation', 'subscription'].includes(t.text)) {
      next();
      let name = null;
      if (peek() && peek().type === 'name') name = next().text;
      if (is('(')) { let d = 0; do { const x = next(); if (x.text === '(') d++; if (x.text === ')') d--; } while (d > 0 && peek()); }
      const dirs = directives();
      doc.operations.push({ type: t.text, name, directives: dirs, selections: selectionSet() });
      continue;
    }
    throw new Error(`Syntax Error: Unexpected "${t.text}".`);
  }
  if (!doc.operations.length) throw new Error('Syntax Error: Unexpected <EOF>.');
  return doc;
}

// ---------------------------------------------------------------------------------------------
// Fake data

function rng(seed) {
  let s = seed >>> 0 || 1;
  return () => { s ^= s << 13; s >>>= 0; s ^= s >>> 17; s ^= s << 5; s >>>= 0; return s / 4294967296; };
}
const INSTANCE_TYPES = ['t3.micro', 't3.large', 'm5.large', 'm5.xlarge', 'm6i.large', 'm6i.2xlarge', 'c5.large', 'c5.4xlarge', 'c6g.xlarge', 'r5.large', 'r5.2xlarge', 'r6i.xlarge', 'i3.large', 'i3en.xlarge', 'g4dn.xlarge', 'p3.2xlarge', 'x1e.xlarge', 'd3.xlarge', 'm7g.large', 'c7g.2xlarge', 'r7g.large', 'inf1.xlarge', 'a1.large', 'hpc6a.48xlarge', 'u-3tb1.56xlarge'];
const REGIONS = ['eu-central-1', 'eu-west-1', 'eu-north-1', 'us-east-1', 'us-east-2', 'us-west-2', 'ap-southeast-1', 'ap-northeast-1'];
const CATEGORIES = ['General purpose', 'Compute optimized', 'Memory optimized', 'Storage optimized', 'Accelerated computing', 'High performance computing'];
const FAMILIES = ['t3', 'm5', 'c5', 'r5', 'i3', 'g4dn', 'p3', 'm6i', 'c6g', 'r6i', 'x1e', 'd3'];
const OPERATING_SYSTEMS = ['Linux', 'Windows', 'RHEL', 'SUSE', null];
const TERM_TYPES = ['ON_DEMAND', 'RESERVED', 'SPOT'];

function row(n, role) {
  const r = rng(n * 2654435761);
  const vcpu = 1 << Math.floor(r() * 7);
  const price = 0.01 + r() * 4;
  const pricePerUnit = (vcpu * price / 4).toFixed(4);
  const cat = Math.floor(r() * CATEGORIES.length);
  const day = new Date(Date.UTC(2023, 0, 1) + Math.floor(r() * 730) * 86400000);
  const skuNumber = String(100000000000 + Math.floor(r() * 9e9));
  const masked = role === 'viewer';
  return {
    id: String(n),
    effectiveDate: day.toISOString().slice(0, 10),
    instanceType: INSTANCE_TYPES[Math.floor(r() * INSTANCE_TYPES.length)],
    region: REGIONS[Math.floor(r() * REGIONS.length)],
    family: FAMILIES[cat % FAMILIES.length],
    category: CATEGORIES[cat],
    vcpu,
    pricePerUnit,
    upfrontFee: masked ? null : (pricePerUnit * 8760 * 0.4).toFixed(2),
    skuNumber: masked ? null : skuNumber,
    termType: TERM_TYPES[Math.floor(r() * 3)],
    features: r() > 0.6 ? ['arm', 'nvme'].slice(0, 1 + Math.floor(r() * 2)) : [],
    product: masked ? null : { id: skuNumber, name: 'Compute Instance ' + (n % 9973), operatingSystem: OPERATING_SYSTEMS[Math.floor(r() * 5)] },
  };
}

class GuardError extends Error {
  constructor(message, code, extra = {}) { super(message); this.code = code; this.extra = extra; }
}

const enumName = (v) => (v && typeof v === 'object' && v.kind === 'enum' ? v.name : v);

function resolveValue(v, vars) {
  if (v && typeof v === 'object' && !Array.isArray(v) && v.kind === 'var') return vars[v.name];
  if (v && typeof v === 'object' && !Array.isArray(v) && v.kind === 'enum') return v.name;
  if (Array.isArray(v)) return v.map((x) => resolveValue(x, vars));
  if (v && typeof v === 'object') return Object.fromEntries(Object.entries(v).map(([k, x]) => [k, resolveValue(x, vars)]));
  return v;
}

function groupsFor(dims, first, orderBy) {
  const domains = dims.map((d) => ({
    INSTANCE_TYPE: INSTANCE_TYPES.map((v) => ({ instanceType: v })),
    REGION: REGIONS.map((v) => ({ region: v })),
    CATEGORY: CATEGORIES.map((v) => ({ category: v })),
    TERM_TYPE: TERM_TYPES.map((v) => ({ termType: v })),
    MONTH: Array.from({ length: 24 }, (_, i) => ({ month: new Date(Date.UTC(2023, i, 1)).toISOString().slice(0, 10) })),
  }[d] || [{}]));
  let combos = [{}];
  for (const dom of domains) combos = combos.flatMap((c) => dom.map((x) => ({ ...c, ...x })));
  const groups = combos.map((keys, i) => {
    const r = rng(i * 7919 + dims.length * 31 + 5);
    const count = Math.floor(50000 + r() * 400000 / Math.sqrt(combos.length));
    const avg = 0.05 + r() * 2;
    return { keys, count: String(count), maxPrice: (avg * (2 + r() * 6)).toFixed(4), avgPrice: avg.toFixed(4) };
  });
  const sortKey = { COUNT: 'count', AVG_PRICE: 'avgPrice', MAX_PRICE: 'maxPrice' }[orderBy || 'AVG_PRICE'];
  if (!dims.includes('MONTH')) groups.sort((a, b) => Number(b[sortKey]) - Number(a[sortKey]));
  return groups.slice(0, first);
}

function matchesWhere(r, where) {
  if (!where) return true;
  const a = where.pricePerUnit;
  const price = Number(r.pricePerUnit);
  if (a) {
    if (a.gte != null && !(price >= Number(a.gte))) return false;
    if (a.gt != null && !(price > Number(a.gt))) return false;
    if (a.lte != null && !(price <= Number(a.lte))) return false;
    if (a.lt != null && !(price < Number(a.lt))) return false;
  }
  if (where.instanceType && where.instanceType.eq && r.instanceType !== where.instanceType.eq) return false;
  return true;
}

const TOTAL = 10_000_000;

const resolvers = {
  prices(args, { role }) {
    const first = Math.min(args.first ?? 100, 500);
    const skip = args.skip ?? 0;
    let rows = [];
    for (let n = 1 + skip; rows.length < first && n < 5000 + skip; n++) { const r = row(n, role); if (matchesWhere(r, args.where)) rows.push(r); }
    const o = Array.isArray(args.order) ? args.order[0] : null;
    if (o && o.pricePerUnit) rows.sort((a, b) => (Number(a.pricePerUnit) - Number(b.pricePerUnit)) * (o.pricePerUnit === 'DESC' ? -1 : 1));
    if (o && o.effectiveDate) rows.sort((a, b) => a.effectiveDate.localeCompare(b.effectiveDate) * (o.effectiveDate === 'DESC' ? -1 : 1));
    return rows;
  },
  pricesConnection(args, { role }) {
    const first = Math.min(args.first ?? 20, 200);
    const offset = args.after ? Number(Buffer.from(args.after, 'base64').toString('utf8')) : 0;
    const nodes = [];
    for (let n = 0; n < first; n++) nodes.push(row(offset + n + 1, role));
    const end = offset + first;
    const cursor = (n) => Buffer.from(String(n)).toString('base64');
    return {
      totalCount: TOTAL,
      pageInfo: { hasNextPage: end < TOTAL, hasPreviousPage: offset > 0, startCursor: cursor(offset + 1), endCursor: cursor(end) },
      nodes,
      edges: nodes.map((node, k) => ({ cursor: cursor(offset + k + 1), node })),
    };
  },
  priceGroups(args) {
    const dims = (args.groupBy || []).map(enumName);
    return groupsFor(dims.length ? dims : ['INSTANCE_TYPE'], args.first ?? 50, enumName(args.orderBy));
  },
  priceById(args, { role }) { return row(Number(args.id) || 1, role); },
  slowReport: async (args, { role }) => { await new Promise((r) => setTimeout(r, 3000)); return [1, 2, 3, 4, 5].map((n) => row(n, role)); },
  guardRail() { throw new GuardError('Оцінка сканування 3,2 ТБ перевищує бюджет 100 ГБ: додайте фільтр за партицією (effectiveDate).', 'ATHENA_SCAN_BUDGET_EXCEEDED', { estimatedScanBytes: 3.2e12, budgetBytes: 1e11, hint: 'where: { effectiveDate: { gte: "2024-01-01" } }' }); },
  hugeReport(args, { role }) { return Array.from({ length: 60000 }, (_, i) => row(i + 1, role)); },
};

// ---------------------------------------------------------------------------------------------
// Executor

function project(value, selections, ctx) {
  if (value === null || value === undefined) return null;
  if (Array.isArray(value)) return value.map((v) => project(v, selections, ctx));
  if (!selections || typeof value !== 'object') return value;
  const out = {};
  const apply = (sels) => {
    for (const s of sels) {
      if (s.spread) { const f = ctx.doc.fragments[s.spread]; if (f) apply(f.selections); continue; }
      if (s.inline) { apply(s.selections); continue; }
      if (s.directives && s.directives.some((d) => (d.name === 'skip' && resolveValue(d.args.if, ctx.vars) === true) || (d.name === 'include' && resolveValue(d.args.if, ctx.vars) === false))) continue;
      const key = s.alias || s.name;
      if (s.name === '__typename') { out[key] = ctx.typename || 'Object'; continue; }
      out[key] = project(value[s.name], s.selections, ctx);
    }
  };
  apply(selections);
  return out;
}

async function executeDoc(doc, vars, operationName, role) {
  const op = operationName ? doc.operations.find((o) => o.name === operationName) : doc.operations[0];
  if (!op) throw new Error(`Unknown operation named '${operationName}'.`);
  const athenaDir = op.directives.find((d) => d.name === 'athena');
  const athena = athenaDir ? Object.fromEntries(Object.entries(athenaDir.args).map(([k, v]) => [k, resolveValue(v, vars)])) : null;
  const ctx = { doc, vars, role, typename: 'Query' };
  const data = {};
  const errors = [];
  const explain = [];
  let queries = 0;
  let scanned = 0;
  for (const s of op.selections) {
    if (s.spread || s.inline) continue;
    const key = s.alias || s.name;
    if (s.name === '__typename') { data[key] = 'Query'; continue; }
    if (s.name === '__schema') {
      // reject the richest introspection query like Hot Chocolate does when a field is unknown
      const text = JSON.stringify(doc);
      if (text.includes('appliedDirectives')) throw Object.assign(new Error('The field `appliedDirectives` does not exist on the type `__Type`.'), { code: 'HC0016', validation: true });
      data[key] = introspection.__schema;
      continue;
    }
    const resolver = resolvers[s.name];
    if (!resolver) { errors.push({ message: `The field \`${s.name}\` does not exist on the type \`Query\`.`, path: [key], extensions: { code: 'HC0009' } }); data[key] = null; continue; }
    const args = Object.fromEntries(Object.entries(s.args).map(([k, v]) => [k, resolveValue(v, vars)]));
    const sql = fakeSql(s.name, args);
    try {
      if (athena && athena.dryRun) {
        data[key] = null;
        explain.push({ field: s.name, sql, executed: false, plan: null, queryExecutionId: null, planError: null });
        continue;
      }
      const result = await resolver(args, ctx);
      data[key] = project(result, s.selections, ctx);
      queries++;
      const bytes = Math.floor(2.4e8 + (s.name.length * 7e6));
      scanned += bytes;
      explain.push({ field: s.name, sql, executed: true, plan: fakePlan(s.name), queryExecutionId: `q-${Math.abs(hash(sql)).toString(16).padStart(8, '0')}-mock`, planError: null });
    } catch (e) {
      if (e instanceof GuardError) {
        errors.push({ message: e.message, path: [key], locations: [{ line: 1, column: 1 }], extensions: { code: e.code, ...e.extra } });
        data[key] = null;
      } else throw e;
    }
  }
  const result = { data };
  if (errors.length) result.errors = errors;
  if (athena && (athena.statistics || athena.explain || athena.dryRun)) {
    const ext = { queries, dataScannedInBytes: scanned, engineExecutionTimeMs: 400 + queries * 650, queryExecutionIds: explain.filter((e) => e.queryExecutionId).map((e) => e.queryExecutionId) };
    if (athena.statistics) {
      ext.estimatedCost = { usd: +(scanned / 1e12 * 5).toFixed(6), pricePerTerabyte: 5 };
      ext.cache = { hit: false, ttlSeconds: 300 };
      ext.quota = { scannedToday: scanned, dailyLimit: 5e10, remaining: 5e10 - scanned };
      ext.perField = explain.filter((e) => e.executed).map((e) => ({ field: e.field, rows: 25, partitionsRead: 12 }));
    }
    if (athena.explain || athena.dryRun) ext.explain = explain;
    result.extensions = { athena: ext };
  }
  return result;
}

const hash = (s) => { let h = 0; for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) | 0; return h; };

function fakeSql(field, args) {
  if (field === 'priceGroups') {
    const dims = (args.groupBy || []).map((d) => ({ INSTANCE_TYPE: 'instance_type', REGION: 'region', CATEGORY: 'category', TERM_TYPE: 'term_type', MONTH: "date_trunc('month', effective_date)" }[enumName(d)] || 'x'));
    return `SELECT ${dims.join(', ')},\n       count(*) AS "count",\n       max(price_per_unit) AS max_price,\n       avg(price_per_unit) AS avg_price\nFROM "hive"."demo"."price" AS t\nGROUP BY ${dims.map((_, i) => i + 1).join(', ')}\nORDER BY avg_price DESC\nLIMIT ${args.first ?? 50}`;
  }
  return `SELECT id, effective_date, instance_type, region, family, category, vcpu, price_per_unit, upfront_fee, sku_number, term_type, features\nFROM "hive"."demo"."price" AS t\n${args.where ? "WHERE price_per_unit >= CAST(? AS decimal(18,4)) -- parameters: ['0.5']\n" : ''}ORDER BY price_per_unit DESC\nLIMIT ${args.first ?? 100}`;
}

function fakePlan(field) {
  return `Fragment 0 [SINGLE]\n    Output layout: [instance_type, count, avg_price]\n    Output partitioning: SINGLE []\n    TopN[25 by avg_price DESC NULLS LAST]\n    └─ RemoteSource[sourceFragmentIds = [1]]\n\nFragment 1 [HASH]\n    Aggregate(FINAL)[instance_type]\n    └─ ScanProject[table = hive:demo:price]   -- ${field}\n           Estimates: {rows: 10000000, cpu: 2.4G, memory: 0B, network: 0B}`;
}

// ---------------------------------------------------------------------------------------------
// HTTP

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://localhost');
  const send = (status, body, type = 'application/json', extra = {}) => { res.writeHead(status, { 'Content-Type': type + '; charset=utf-8', ...(url.pathname === '/graphql' ? { 'Accept-Query': 'application/json' } : {}), ...extra }); res.end(typeof body === 'string' ? body : JSON.stringify(body)); };
  if (req.method === 'GET' && url.pathname.startsWith('/health')) return send(200, 'Healthy', 'text/plain');
  if (url.pathname !== '/graphql') return send(404, 'Not found', 'text/plain');
  // POST and the IETF HTTP QUERY method (safe, idempotent, with a body) are both accepted; QUERY is handled exactly like POST.
  if (req.method !== 'POST' && req.method !== 'QUERY') return send(405, { errors: [{ message: 'Use POST or QUERY', extensions: { code: 'HTTP_METHOD_NOT_ALLOWED' } }] }, 'application/json', { Allow: 'POST, QUERY' });
  // MOCK_REJECT_QUERY=1 imitates a proxy that does not know the method: the connection is dropped, fetch() fails with a TypeError.
  if (req.method === 'QUERY' && process.env.MOCK_REJECT_QUERY) { req.socket.destroy(); return; }
  let raw = '';
  for await (const chunk of req) raw += chunk;
  let body;
  try { body = JSON.parse(raw); } catch { return send(400, { errors: [{ message: 'The request body is not valid JSON.', extensions: { code: 'HC0013' } }] }); }
  const role = String(req.headers['x-demo-role'] || 'analyst');
  const query = String(body.query || '');
  console.log(new Date().toISOString().slice(11, 19), req.method, `role=${role}`, (body.operationName || '-'), query.replace(/\s+/g, ' ').slice(0, 90));
  // a mutation over the safe method QUERY is refused like the real backend does: 405 with Allow: POST and a GraphQL error body
  if (req.method === 'QUERY' && /^\s*(#[^\n]*\n\s*)*mutation\b/.test(query)) return send(405, { errors: [{ message: 'A mutation cannot be executed with the HTTP method QUERY. Use POST.', extensions: { code: 'HTTP_METHOD_NOT_ALLOWED' } }] }, 'application/json', { Allow: 'POST' });
  if (query.includes('bad502')) return send(502, '<html><body><h1>502 Bad Gateway</h1><p>nginx</p></body></html>', 'text/html');
  if (query.includes('notjson')) return send(200, 'OK this is not JSON', 'text/plain');
  if (!introspectionQuery(query)) await sleep(60 + Math.random() * 120);
  try {
    const doc = parse(query);
    const out = await executeDoc(doc, body.variables || {}, body.operationName, role);
    send(200, out);
  } catch (e) {
    const status = e.validation ? 200 : 200;
    send(status, { errors: [{ message: e.message, extensions: { code: e.code || 'HC0011' } }] });
  }
});

function introspectionQuery(q) { return q.includes('__schema'); }

server.listen(PORT, () => console.log(`mock GraphQL server on http://localhost:${PORT}/graphql`));
