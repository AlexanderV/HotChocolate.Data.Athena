// Pure-function checks, run with plain node:  node tools/selftest.mjs
import assert from 'node:assert/strict';
import { tokenize, classify, highlight, prettify, getAthenaDirective, setAthenaArgs, setStatsDirective, setDryRunDirective, hasStatsDirective,
  hasDryRunDirective, parseDefinitions, pickOperation, parseVariableDefs, matchBracket, parseHeaderLines, posToLineCol } from '../js/gql.js';
import { renderMarkdown, renderInline } from '../js/markdown.js';
import { buildTables, flattenRow, sortRows, tableToCsv, pickChartTable } from '../js/tablemodel.js';
import { niceTicks, formatTick, pickChartConfig, buildChartData, renderChart } from '../js/chart.js';
import { formatBytes, formatMs, formatNumberLike, groupDigits, isNumericLike, isDateLike, formatCompact, toBase64Url, fromBase64Url, formatMoney, pluralUk } from '../js/format.js';
import { buildSchemaIndex, schemaToSdl, buildStarterQuery, typeToString, unwrapType, introspectionQueries } from '../js/schemamodel.js';
import { computeCompletions } from '../js/complete.js';
import { highlightSql } from '../js/sqlhl.js';
import { buildIntrospection } from './mock-schema.mjs';
import { execute, buildCurl, getHttpMethod } from '../js/api.js';
import { settings } from '../js/storage.js';

let passed = 0;
const failures = [];
function test(name, fn) {
  try { fn(); passed++; } catch (e) { failures.push(`${name}: ${e.message}`); }
}

// ---- tokenizer / highlighter
test('tokenizer covers the whole text', () => {
  const src = 'query Q($a: Int = 5) @athena(x: true) { f(a: "s\\"x", b: [1, 2.5e3]) { ...F ... on T { id } } } # tail\n"""block\n""" fragment F on T { id }';
  const t = tokenize(src);
  assert.equal(t.map((x) => x.text).join(''), src);
});
test('tokenizer survives garbage and unterminated strings', () => {
  for (const src of ['"abc', '{ a(b: "x', '\u0000{{}}', '@', '$', '"""x', '1.2.3e', '#']) {
    assert.equal(tokenize(src).map((x) => x.text).join(''), src);
  }
});
test('highlight reproduces text', () => {
  const src = 'query Q($d: Date!) { prices(first: 5, where: {a: {eq: "x"}}) { id ...F } }';
  const html = highlight(src);
  const text = html.replace(/<[^>]+>/g, '').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&').replace(/&quot;/g, '"').replace(/&#39;/g, "'");
  assert.equal(text, src);
  assert.match(html, /tk-kw">query/);
  assert.match(html, /tk-var">\$d/);
  assert.match(html, /tk-type">Date/);
  assert.match(html, /tk-arg">first/);
  assert.match(html, /tk-field">prices/);
});
test('classify marks enum values and directives', () => {
  const html = highlight('{ a(order: DESC) @include(if: true) }');
  assert.match(html, /tk-enum">DESC/);
  assert.match(html, /tk-dir">@include/);
  assert.match(html, /tk-const">true/);
});
test('matchBracket skips strings', () => {
  const s = '{ a(b: "}") }';
  assert.equal(matchBracket(s, 0), s.length - 1);
  assert.equal(matchBracket(s, s.length - 1), 0);
  assert.equal(matchBracket(s, 3), s.indexOf(')'));
});

// ---- directive editing
test('insert @athena into a named query with variables', () => {
  const src = 'query Prices($d: Date) {\n  prices { id }\n}';
  const out = setStatsDirective(src, true);
  assert.equal(out, 'query Prices($d: Date) @athena(statistics: true, explain: true) {\n  prices { id }\n}');
  assert.ok(hasStatsDirective(out));
});
test('insert @athena into shorthand query', () => {
  const out = setStatsDirective('{ prices { id } }', true);
  assert.equal(out, 'query @athena(statistics: true, explain: true) { prices { id } }');
});
test('insert @athena without variables, keeps comments and string braces', () => {
  const src = '# first {\nquery A { x(a: "{") } query B { y }';
  const out = setStatsDirective(src, true);
  assert.ok(out.includes('query A @athena(statistics: true, explain: true) { x(a: "{") }'));
  assert.ok(out.includes('query B { y }'));
});
test('variables with nested parens and defaults are skipped', () => {
  const src = 'query Q($f: In = {a: "(" , b: [1]}, $x: Int) { a }';
  const out = setStatsDirective(src, true);
  assert.equal(out, 'query Q($f: In = {a: "(" , b: [1]}, $x: Int) @athena(statistics: true, explain: true) { a }');
});
test('existing directive is merged / replaced', () => {
  let src = 'query Q @athena(statistics: false, cacheTtl: 5) { a }';
  let out = setStatsDirective(src, true);
  assert.equal(out, 'query Q @athena(statistics: true, cacheTtl: 5, explain: true) { a }');
  out = setStatsDirective(out, false);
  assert.equal(out, 'query Q @athena(cacheTtl: 5) { a }');
  out = setAthenaArgs(out, { cacheTtl: null });
  assert.equal(out, 'query Q { a }');
});
test('dryRun toggles independently', () => {
  let out = setStatsDirective('query Q { a }', true);
  out = setDryRunDirective(out, true);
  assert.equal(out, 'query Q @athena(statistics: true, explain: true, dryRun: true) { a }');
  assert.ok(hasDryRunDirective(out));
  out = setStatsDirective(out, false);
  assert.equal(out, 'query Q @athena(dryRun: true) { a }');
  out = setDryRunDirective(out, false);
  assert.equal(out, 'query Q { a }');
});
test('other directives before @athena are preserved', () => {
  const out = setStatsDirective('query Q @cached(ttl: 1) { a }', true);
  assert.equal(out, 'query Q @cached(ttl: 1) @athena(statistics: true, explain: true) { a }');
});
test('fragments before the operation are skipped', () => {
  const src = 'fragment F on T { id }\nquery Q { ...F }';
  assert.equal(setStatsDirective(src, true), 'fragment F on T { id }\nquery Q @athena(statistics: true, explain: true) { ...F }');
});
test('no operation: text unchanged', () => {
  assert.equal(setStatsDirective('', true), '');
  assert.equal(setStatsDirective('query', true), 'query');
});
test('getAthenaDirective parses values', () => {
  assert.deepEqual(getAthenaDirective('query Q @athena(statistics: true, note: "a, b") { a }'), { statistics: 'true', note: '"a, b"' });
  assert.equal(getAthenaDirective('query Q { a }'), null);
});

// ---- operations / variables
test('pickOperation by cursor', () => {
  const src = 'query A { a }\nquery B($x: Int!, $y: [String!] = ["a"]) { b }';
  assert.equal(pickOperation(src, 2).name, 'A');
  const op = pickOperation(src, src.length - 3);
  assert.equal(op.name, 'B');
  const vars = parseVariableDefs(src, op);
  assert.deepEqual(vars.map((v) => [v.name, v.type, v.required]), [['x', 'Int!', true], ['y', '[String!]', false]]);
  assert.equal(parseDefinitions('fragment F on T { a }').length, 1);
});

// ---- prettify
test('prettify basic', () => {
  const out = prettify('query Q($a:Int=5,$b:[String!]!){prices(first:5,order:{pricePerUnit:DESC}){id name  product{id}}}');
  assert.equal(out, 'query Q($a: Int = 5, $b: [String!]!) {\n  prices(first: 5, order: { pricePerUnit: DESC }) {\n    id\n    name\n    product {\n      id\n    }\n  }\n}\n');
});
test('prettify keeps aliases, fragments, directives and comments', () => {
  const out = prettify('query { a: prices @include(if: true) { ...F ... on T { id } } } # tail\nfragment F on T { x # c\n y }');
  assert.match(out, /^query \{\n {2}a: prices @include\(if: true\) \{\n {4}\.\.\.F\n {4}\.\.\. on T \{\n {6}id\n {4}\}\n {2}\}\n\} # tail\n\nfragment F on T \{\n {2}x # c\n {2}y\n\}\n$/);
});
test('prettify is idempotent', () => {
  const a = prettify('query Q($a:Int){ prices(first:5,where:{a:{eq:"x"}}){ id\n\n  name } }');
  assert.equal(prettify(a), a);
});
test('prettify breaks long argument lists', () => {
  const out = prettify('{ prices(where: {instanceType: {in: ["m5.large", "c5.xlarge", "r5.2xlarge"]}, pricePerUnit: {gte: "0.5"}, effectiveDate: {gte: "2024-01-01"}}, first: 100) { id } }');
  assert.ok(out.split('\n').some((l) => l.trim() === 'first: 100'), out);
});
test('prettify leaves unbalanced text alone', () => {
  assert.equal(prettify('{ a { b }'), '{ a { b }');
});
test('prettify keeps block strings and keeps the directive', () => {
  const out = prettify('query Q @athena(statistics:true,explain:true){a}');
  assert.equal(out, 'query Q @athena(statistics: true, explain: true) {\n  a\n}\n');
});

// ---- helpers
test('header lines', () => {
  const r = parseHeaderLines('X-Foo: bar\n# comment\nbad line\nAuthorization:  Bearer a:b');
  assert.deepEqual(r.headers, { 'X-Foo': 'bar', Authorization: 'Bearer a:b' });
  assert.equal(r.errors.length, 1);
});
test('posToLineCol', () => assert.deepEqual(posToLineCol('ab\ncd', 4), { line: 2, col: 2 }));

// ---- markdown
test('markdown blocks', () => {
  const html = renderMarkdown('Перший **абзац** з `код` і [лінк](https://x.y).\nПродовження.\n\n- один\n- два\n  - вкладений\n\n1. a\n2. b\n\n> примітка\n\n```graphql\nquery { a }\n```\n\n## Заголовок');
  assert.match(html, /<p>Перший <strong>абзац<\/strong> з <code>код<\/code> і <a href="https:\/\/x.y" target="_blank" rel="noopener noreferrer">лінк<\/a>\. Продовження\.<\/p>/);
  assert.match(html, /<ul><li>один<\/li><li>два<ul><li>вкладений<\/li><\/ul><\/li><\/ul>/);
  assert.match(html, /<ol><li>a<\/li><li>b<\/li><\/ol>/);
  assert.match(html, /<blockquote class="md-note"><p>примітка<\/p><\/blockquote>/);
  assert.match(html, /<pre class="md-code" data-lang="graphql"><code><span class="tk-kw">query<\/span>/);
  assert.match(html, /<h4>Заголовок<\/h4>/);
});
test('markdown escapes html and tolerates junk', () => {
  assert.equal(renderInline('<script>alert(1)</script> a_b_c *x*'), '&lt;script&gt;alert(1)&lt;/script&gt; a_b_c <em>x</em>');
  assert.equal(renderMarkdown(''), '');
  assert.equal(renderMarkdown(null), '');
  assert.ok(renderMarkdown('```\nunterminated').includes('unterminated'));
  assert.ok(!renderMarkdown('[x](javascript:alert(1))').includes('href'));
  assert.ok(renderMarkdown('x'.repeat(5000)).length > 5000);
});
test('markdown inline code with backticks and bold inside code untouched', () => {
  assert.equal(renderInline('`**не жирний**` і **жирний**'), '<code>**не жирний**</code> і <strong>жирний</strong>');
});

// ---- tables
test('flatten and tables: list, connection, object, nested', () => {
  assert.deepEqual(flattenRow({ a: 1, b: { c: 2, d: { e: 3 } }, f: [1], g: null, h: {} }), { a: 1, 'b.c': 2, 'b.d.e': 3, f: [1], g: null, h: {} });
  const data = {
    prices: [{ id: '1', amount: '10.5', keys: { x: 'a' } }, { id: '2', amount: 3, keys: { x: 'b' } }],
    pricesConnection: { totalCount: 7, pageInfo: { hasNextPage: true, endCursor: 'c' }, edges: [{ cursor: 'c1', node: { id: 1 } }] },
    one: { id: 1, name: 'x', nested: { a: 1 } },
    agg: { totals: { n: 1 }, groups: [{ k: 'a', n: 2 }] },
    nothing: null,
    nodesConn: { nodes: [{ a: 1 }, { a: 2 }], totalCount: 2 },
  };
  const tables = buildTables(data);
  const names = tables.map((t) => t.name);
  assert.deepEqual(names, ['prices', 'pricesConnection', 'one', 'agg', 'agg.groups', 'nodesConn']);
  assert.deepEqual(tables[0].columns.map((c) => [c.key, c.numeric]), [['id', true], ['amount', true], ['keys.x', false]]);
  assert.equal(tables[1].meta.totalCount, 7);
  assert.equal(tables[1].rows.length, 1);
  assert.deepEqual(tables[2].rows.map((r) => r.field), ['id', 'name', 'nested.a']);
  assert.equal(tables[5].meta.totalCount, 2);
});
test('sort rows numeric strings, nulls last', () => {
  const col = { key: 'v', numeric: true };
  const rows = [{ v: '10' }, { v: null }, { v: 9 }, { v: '100' }];
  assert.deepEqual(sortRows(rows, col, 1).map((r) => r.v), [9, '10', '100', null]);
  assert.deepEqual(sortRows(rows, col, -1).map((r) => r.v), ['100', '10', 9, null]);
});
test('csv', () => {
  const t = buildTables({ a: [{ x: 'a,b', y: 1 }, { x: 'q"', y: null }] })[0];
  assert.equal(tableToCsv(t), 'x,y\n"a,b",1\n"q""",');
});
test('big arrays are capped, not crashed', () => {
  const rows = Array.from({ length: 30000 }, (_, i) => ({ i }));
  const t = buildTables({ r: rows })[0];
  assert.equal(t.total, 30000);
  assert.equal(t.rows.length, 20000);
});

// ---- format
test('number formatting', () => {
  assert.equal(groupDigits('1234567'), '1\u00A0234\u00A0567');
  assert.equal(formatNumberLike('1234567.891'), '1\u00A0234\u00A0567.89');
  assert.equal(formatNumberLike('12345678901234567890'), '12\u00A0345\u00A0678\u00A0901\u00A0234\u00A0567\u00A0890');
  assert.equal(formatNumberLike(-0.5), '-0.5');
  assert.equal(formatNumberLike(1e21 > 0 ? 1.5e-7 : 0).includes('e'), false);
  assert.ok(isNumericLike('12.5') && isNumericLike(3) && !isNumericLike('abc') && !isNumericLike('') && !isNumericLike(NaN));
  assert.ok(isDateLike('2024-01-02') && isDateLike('2024-01-02T10:00:00Z') && !isDateLike('2024'));
});
test('bytes / ms / money / compact', () => {
  assert.equal(formatBytes(0), '0\u00A0Б');
  assert.equal(formatBytes(1048576), '1\u00A0МБ');
  assert.equal(formatBytes(1536), '1.5\u00A0КБ');
  assert.equal(formatMs(800), '800\u00A0мс');
  assert.equal(formatMs(1500), '1.5\u00A0с');
  assert.equal(formatMs(125000), '2\u00A0хв\u00A05\u00A0с');
  assert.equal(formatMoney(0.0123), '$0.0123');
  assert.equal(formatMoney(12), '$12');
  assert.equal(formatCompact(1200000), '1.2\u00A0млн');
  assert.equal(formatCompact(0.0123456), '0.0123');
  assert.equal(pluralUk(1, 'рядок', 'рядки', 'рядків'), 'рядок');
  assert.equal(pluralUk(3, 'рядок', 'рядки', 'рядків'), 'рядки');
  assert.equal(pluralUk(12, 'рядок', 'рядки', 'рядків'), 'рядків');
});
test('base64url round trip with unicode', () => {
  const s = JSON.stringify({ q: 'query { привіт(a: "😀") }', v: {} });
  assert.equal(fromBase64Url(toBase64Url(s)), s);
  assert.ok(!/[+/=]/.test(toBase64Url(s)));
});

// ---- chart scale
test('nice ticks', () => {
  const a = niceTicks(0, 97, 5);
  assert.deepEqual(a.ticks, [0, 20, 40, 60, 80, 100]);
  const b = niceTicks(0, 1, 5);
  assert.deepEqual(b.ticks, [0, 0.2, 0.4, 0.6, 0.8, 1]);
  const c = niceTicks(-3, 7, 5);
  assert.ok(c.min <= -3 && c.max >= 7);
  const d = niceTicks(5, 5, 5);
  assert.ok(d.min < 5 && d.max > 5);
  const e = niceTicks(0, 0, 5);
  assert.deepEqual([e.min, e.max], [0, 1]);
  const f = niceTicks(0, 1234567, 5);
  assert.equal(f.max, 1500000);
  assert.equal(formatTick(1200000, f.step), '1.2\u00A0млн');
  assert.equal(formatTick(0.25, 0.05), '0.25');
  assert.ok(Number.isFinite(niceTicks(NaN, NaN).max));
});
test('chart config + render for bar / line / hbar / pie / stacked', () => {
  const rows = Array.from({ length: 12 }, (_, i) => ({ month: `2024-${String(i + 1).padStart(2, '0')}-01`, avgPrice: String(1000 * (i + 1)), cnt: i * 3, region: 'Регіон ' + i }));
  const table = buildTables({ r: rows })[0];
  const cfg = pickChartConfig(table);
  assert.equal(cfg.x, 'month');
  assert.equal(cfg.type, 'line');
  assert.deepEqual(cfg.y, ['avgPrice']);
  for (const type of ['bar', 'hbar', 'line', 'area', 'stacked', 'pie']) {
    const c = { ...cfg, type, y: ['avgPrice', 'cnt'] };
    const out = renderChart(buildChartData(table, c), c, { width: 640, height: 320 });
    assert.ok(out.svg.startsWith('<svg') && out.svg.endsWith('</svg>'), type);
    assert.ok(out.tips.length > 0, type);
    assert.ok(!/NaN|undefined|Infinity/.test(out.svg), `${type}: ${(out.svg.match(/.{20}(NaN|undefined|Infinity).{20}/) || [''])[0]}`);
  }
});
test('chart: 60 categories, negatives, nulls, single point, empty', () => {
  const mk = (rows, hint) => { const t = buildTables({ r: rows })[0]; const cfg = pickChartConfig(t, hint); return { t, cfg }; };
  const rows = Array.from({ length: 80 }, (_, i) => ({ name: 'Категорія з дуже довгою назвою ' + i, v: i % 7 === 0 ? null : (i - 30) * 11 }));
  const { t, cfg } = mk(rows);
  for (const type of ['bar', 'hbar', 'line']) {
    const c = { ...cfg, type };
    const d = buildChartData(t, c);
    const out = renderChart(d, c, { width: 500, height: 300 });
    assert.ok(out.svg.length > 100 && !/NaN|undefined/.test(out.svg), type);
    if (type !== 'line') assert.ok(out.notes.length === 1, type);
  }
  const one = mk([{ a: 'x', n: 5 }]);
  const o = renderChart(buildChartData(one.t, one.cfg), one.cfg, { width: 400, height: 300 });
  assert.ok(!/NaN/.test(o.svg));
  const allNull = mk([{ a: 'x', n: null }, { a: 'y', n: null }]);
  assert.equal(allNull.cfg, null);
  const strs = mk([{ a: 'x', n: 'q' }]);
  assert.equal(strs.cfg, null);
});
test('chart hint is honoured and bad hint falls back', () => {
  const t = buildTables({ r: [{ a: 'x', b: 1, c: 2 }, { a: 'y', b: 3, c: 4 }] })[0];
  assert.deepEqual(pickChartConfig(t, { type: 'bar', x: 'a', y: ['c'] }).y, ['c']);
  assert.deepEqual(pickChartConfig(t, { type: 'bar', x: 'zzz', y: ['nope'] }).y, ['b']);
  assert.equal(pickChartTable(buildTables({ p: [{ a: 1 }, { a: 2 }], q: [{ b: 1 }, { b: 2 }] }), 'q').name, 'q');
});

// ---- schema
const intro = buildIntrospection().__schema;
const index = buildSchemaIndex(intro);
test('type strings', () => {
  const f = index.queryType.fields.find((x) => x.name === 'prices');
  assert.equal(typeToString(f.type), '[Price!]!');
  assert.equal(unwrapType(f.type).name, 'Price');
  assert.ok(introspectionQueries().length === 3);
});
test('SDL printer', () => {
  const sdl = schemaToSdl(intro);
  assert.match(sdl, /^type Query \{/m);
  assert.match(sdl, /first: Int = 100\n\s+skip: Int\n\s+where: PriceFilterInput\n\s+order: \[PriceSortInput!\]\n\s+\): \[Price!\]!/);
  assert.match(sdl, /enum TermType \{/);
  assert.match(sdl, /SPOT @deprecated\(reason: "Використовуйте ON_DEMAND або RESERVED"\)/);
  assert.match(sdl, /scalar Date @specifiedBy\(url: "https:\/\/scalars/);
  assert.match(sdl, /directive @athena\(statistics: Boolean, explain: Boolean, dryRun: Boolean\) on QUERY \| MUTATION/);
  assert.ok(!/scalar String/.test(sdl) && !/directive @include/.test(sdl));
});
test('starter query', () => {
  const prices = buildStarterQuery(index, 'query', index.queryType.fields.find((x) => x.name === 'prices'));
  assert.match(prices.query, /^query Prices \{\n {2}prices\(first: 10\) \{\n {4}id\n/);
  const byId = buildStarterQuery(index, 'query', index.queryType.fields.find((x) => x.name === 'priceById'));
  assert.match(byId.query, /^query PriceById\(\$id: ID!\) \{\n {2}priceById\(id: \$id\) \{/);
  assert.deepEqual(byId.variables, { id: '1' });
  const conn = buildStarterQuery(index, 'query', index.queryType.fields.find((x) => x.name === 'pricesConnection'));
  assert.match(conn.query, /nodes \{/);
  assert.match(conn.query, /pageInfo \{ hasNextPage endCursor \}/);
  const groups = buildStarterQuery(index, 'query', index.queryType.fields.find((x) => x.name === 'priceGroups'));
  assert.deepEqual(groups.variables, { groupBy: ['INSTANCE_TYPE'] });
});

// ---- autocomplete
const at = (src) => { const i = src.indexOf('|'); return [src.replace('|', ''), i]; };
const comp = (src, opts) => { const [t, c] = at(src); return computeCompletions(t, c, index, opts); };
const labels = (r) => (r ? r.items.map((i) => i.label) : []);
test('complete: root fields', () => {
  const r = comp('query { pr| }');
  assert.equal(r.context, 'field');
  assert.ok(labels(r).includes('prices') && labels(r).includes('pricesConnection') && labels(r).includes('priceGroups'));
  assert.equal(labels(r)[0].startsWith('price'), true);
  assert.equal(r.from, 8);
});
test('complete: nested fields use the return type', () => {
  const r = comp('query { prices(first: 3) { pri| } }');
  assert.deepEqual(labels(r), ['pricePerUnit']);
  const r2 = comp('query { pricesConnection { nodes { product { na| } } } }');
  assert.deepEqual(labels(r2), ['name']);
  const r3 = comp('query { pricesConnection { edges { node { id } cursor } pageInfo { has| } } }');
  assert.deepEqual(labels(r3), ['hasNextPage', 'hasPreviousPage']);
});
test('complete: alias and inline fragments', () => {
  const r = comp('query { a: prices { b: pri| } }');
  assert.deepEqual(labels(r), ['pricePerUnit']);
  const r2 = comp('query { prices { ... on Price { categ| } } }');
  assert.deepEqual(labels(r2), ['category']);
});
test('complete: arguments', () => {
  const r = comp('query { prices(fi|) { id } }');
  assert.equal(r.context, 'argument');
  assert.deepEqual(labels(r), ['first']);
  const r2 = comp('query { prices(first: 1, |) { id } }', { force: true });
  assert.ok(!labels(r2).includes('first') && labels(r2).includes('where') && labels(r2).includes('skip'));
});
test('complete: input object fields and enum values', () => {
  const r = comp('query { prices(where: { ins| }) { id } }');
  assert.deepEqual(labels(r), ['instanceType']);
  const r2 = comp('query { prices(where: { termType: { eq: ON| } }) { id } }');
  assert.deepEqual(labels(r2), ['ON_DEMAND']);
  const r3 = comp('query { prices(order: [{ pricePerUnit: D| }]) { id } }');
  assert.deepEqual(labels(r3), ['DESC']);
  const r4 = comp('query { prices(where: { and: [{ pri| }] }) { id } }');
  assert.deepEqual(labels(r4), ['pricePerUnit']);
});
test('complete: directives, variables, types', () => {
  const r = comp('query Q @at| { prices { id } }');
  assert.deepEqual(labels(r), ['@athena']);
  const r2 = comp('query Q($limit: Int, $d: Date) { prices(first: $l|) { id } }');
  assert.deepEqual(labels(r2), ['$limit']);
  const r3 = comp('query Q($t: Term|) { prices { id } }');
  assert.ok(labels(r3).includes('TermType'));
});
test('complete: nothing in strings and comments, nothing for empty prefix unless forced', () => {
  assert.equal(comp('query { prices(where: {instanceType: {eq: "m5|"}}) { id } }'), null);
  assert.equal(comp('query { prices { id } } # pri|'), null);
  assert.equal(comp('query { | }'), null);
  assert.ok(labels(comp('query { | }', { force: true })).length > 3);
});
test('complete: top level keywords and mutation without schema type', () => {
  assert.deepEqual(labels(comp('que|')), ['query']);
  assert.equal(comp('mutation { fo| }'), null);
});
test('complete: after closing a selection the parent type is restored', () => {
  const r = comp('query { prices { id } priceG| }');
  assert.ok(labels(r).includes('priceGroups'));
  const r2 = comp('query { pricesConnection { nodes { id } to| } }');
  assert.deepEqual(labels(r2), ['totalCount']);
});

// ---- sql
test('sql highlight', () => {
  const html = highlightSql("SELECT date_trunc('month', d) AS m, SUM(x) FROM t WHERE a = 'it''s' -- c\nGROUP BY 1");
  assert.match(html, /<span class="tk-kw">SELECT<\/span>/);
  assert.match(html, /<span class="tk-fn">date_trunc<\/span>/);
  assert.match(html, /<span class="tk-str">&#39;it&#39;&#39;s&#39;<\/span>/);
  assert.match(html, /<span class="tk-cmt">-- c<\/span>/);
  assert.equal(highlightSql('a < b').replace(/<[^>]+>/g, ''), 'a &lt; b');
});

// ---- prettify on multi-line input and on the real catalog
test('prettify keeps `arg: $var` and `[{...}]` together', () => {
  const src = 'query Q($after: String) {\n  f(\n    first: 3\n    after: $after\n    order: [{ pricePerUnit: DESC }]\n    where: { vcpu: { eq: 4 }, effectiveDate: { eq: "2024-01-01T00:00:00Z" }, b: { in: [1, 2] } }\n  ) {\n    id\n  }\n}';
  const out = prettify(src);
  assert.match(out, /^ {4}after: \$after$/m);
  assert.match(out, /^ {4}order: \[\{ pricePerUnit: DESC \}\]$/m);
  assert.equal(prettify(out), out, 'idempotent');
  assert.match(prettify('{ a(x: $v, y: [{a: 1}, {b: 2}]) { b } }'), /a\(x: \$v, y: \[\{ a: 1 \}, \{ b: 2 \}\]\)/);
});
await atest('prettify of every catalog query is idempotent and keeps all tokens', async () => {
  const cat = await import('../queries/catalog.js');
  const sig = (s) => tokenize(s).filter((t) => t.type !== 'ws' && t.text !== ',').map((t) => t.text).join(' ');
  let n = 0;
  for (const b of cat.blocks) for (const it of b.items) {
    const q = String(it.query || '');
    if (!q.trim()) continue;
    const once = prettify(q);
    assert.equal(prettify(once), once, `${it.id}: not idempotent`);
    assert.equal(sig(once), sig(q), `${it.id}: tokens changed`);
    assert.ok(!/:\s*\n\s*[$\w[{]/.test(once.replace(/"""[\s\S]*?"""/g, '')), `${it.id}: a value was split from its argument name`);
    n++;
  }
  assert.ok(n > 0);
});

// ---- api layer: the HTTP method of GraphQL requests (POST | QUERY), with a stubbed fetch
async function atest(name, fn) {
  try { await fn(); passed++; } catch (e) { failures.push(`${name}: ${e.message}`); }
}
const realFetch = globalThis.fetch;
function stubFetch(handler) {
  const calls = [];
  globalThis.fetch = async (url, init) => {
    calls.push({ url, init });
    const r = await handler(url, init, calls.length);
    return { status: r.status ?? 200, statusText: r.statusText ?? 'OK', ok: (r.status ?? 200) < 400, headers: { get: (n) => (r.headers || {})[n.toLowerCase()] ?? null }, text: async () => r.body ?? '{"data":{"ok":true}}' };
  };
  return calls;
}
await atest('api sends POST by default', async () => {
  settings.set('method', 'POST');
  const calls = stubFetch(() => ({}));
  const res = await execute({ query: '{ a }' });
  assert.equal(calls.length, 1);
  assert.equal(calls[0].init.method, 'POST');
  assert.equal(res.method, 'POST');
  assert.equal(res.error, null);
});
await atest('api sends the chosen method QUERY with the same body and headers', async () => {
  settings.set('method', 'QUERY');
  assert.equal(getHttpMethod(), 'QUERY');
  const calls = stubFetch(() => ({}));
  const res = await execute({ query: 'query Q($a: Int) { a(x: $a) }', variables: { a: 1 }, operationName: 'Q', headers: { 'X-Demo-Role': 'viewer' } });
  assert.equal(calls[0].init.method, 'QUERY'); // upper case, not normalised
  assert.deepEqual(JSON.parse(calls[0].init.body), { query: 'query Q($a: Int) { a(x: $a) }', variables: { a: 1 }, operationName: 'Q' });
  assert.equal(calls[0].init.headers['Content-Type'], 'application/json');
  assert.equal(calls[0].init.headers['X-Demo-Role'], 'viewer');
  assert.ok(!String(calls[0].url).includes('?'), 'no query string');
  assert.equal(res.method, 'QUERY');
});
await atest('introspection also uses the chosen method', async () => {
  settings.set('method', 'QUERY');
  const calls = stubFetch(() => ({ body: JSON.stringify({ data: buildIntrospection() }) }));
  const res = await execute({ query: introspectionQueries()[0] });
  assert.equal(calls[0].init.method, 'QUERY');
  assert.equal(res.method, 'QUERY');
});
await atest('explicit method overrides the switch; unknown stored value falls back to POST', async () => {
  settings.set('method', 'query');
  assert.equal(getHttpMethod(), 'POST');
  settings.set('method', 'POST');
  const calls = stubFetch(() => ({}));
  await execute({ query: '{ a }', method: 'QUERY' });
  assert.equal(calls[0].init.method, 'QUERY');
});
await atest('curl uses the chosen method', async () => {
  settings.set('method', 'QUERY');
  assert.match(buildCurl({ query: '{ a }' }), /^curl -X QUERY '/);
  settings.set('method', 'POST');
  assert.match(buildCurl({ query: '{ a }' }), /^curl -X POST '/);
  assert.match(buildCurl({ query: '{ a }', method: 'QUERY' }), /^curl -X QUERY '/);
});
await atest('network failure of QUERY gives the method message and is not retried', async () => {
  settings.set('method', 'QUERY');
  const calls = stubFetch(() => { throw new TypeError('Failed to fetch'); });
  const res = await execute({ query: '{ a }' });
  assert.equal(calls.length, 1);
  assert.equal(res.error.kind, 'method');
  assert.equal(res.error.message, 'Сервер або проксі не прийняв метод QUERY. Перемкніть на POST.');
});
await atest('network failure of POST stays a plain network error', async () => {
  settings.set('method', 'POST');
  stubFetch(() => { throw new TypeError('Failed to fetch'); });
  const res = await execute({ query: '{ a }' });
  assert.equal(res.error.kind, 'network');
});
await atest('405 with a GraphQL error body is a normal result with Allow', async () => {
  settings.set('method', 'QUERY');
  stubFetch(() => ({ status: 405, statusText: 'Method Not Allowed', headers: { allow: 'POST' }, body: JSON.stringify({ errors: [{ message: 'A mutation needs POST', extensions: { code: 'X' } }] }) }));
  const res = await execute({ query: 'mutation { m }' });
  assert.equal(res.error, null);
  assert.equal(res.status, 405);
  assert.equal(res.allow, 'POST');
  assert.equal(res.json.errors[0].extensions.code, 'X');
});
await atest('a response with only extensions (GraphQL-Cost: validate) is a GraphQL result, not a parse error', async () => {
  settings.set('method', 'POST');
  stubFetch(() => ({ body: JSON.stringify({ extensions: { operationCost: { fieldCost: 4975, typeCost: 4 } } }) }));
  const res = await execute({ query: '{ a }', headers: { 'GraphQL-Cost': 'validate' } });
  assert.equal(res.error, null);
  assert.equal(res.json.extensions.operationCost.fieldCost, 4975);
});
await atest('a body that is JSON but not a GraphQL response stays a parse error', async () => {
  settings.set('method', 'POST');
  stubFetch(() => ({ body: JSON.stringify({ hello: 'world' }) }));
  const res = await execute({ query: '{ a }' });
  assert.equal(res.error.kind, 'parse');
});
globalThis.fetch = realFetch;
settings.set('method', 'POST');

if (failures.length) {
  console.error(`\n${failures.length} FAILED, ${passed} passed\n`);
  for (const f of failures) console.error(' - ' + f + '\n');
  process.exit(1);
}
console.log(`selftest: ${passed} checks passed`);
