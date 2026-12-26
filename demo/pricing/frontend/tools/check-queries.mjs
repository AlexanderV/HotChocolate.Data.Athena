// Runs every query of the catalog against a live backend and prints the outcome.
//   node tools/check-queries.mjs [--url http://localhost:5080/graphql] [--method POST|QUERY] [--only id,id] [--block id] [--show]
// A query passes when it has no errors, or when the item says `expectError` and the error code (or text) is found.
// `expectNoData` is for the cost mode (`GraphQL-Cost: validate`): no errors and `extensions.operationCost` instead of data.
// A document with several operations is run with its first operation, like the app does when the cursor is outside of them.
import { readdir } from 'node:fs/promises';
import { pathToFileURL, fileURLToPath } from 'node:url';
import path from 'node:path';

const args = process.argv.slice(2);
const opt = (name, fallback) => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : fallback; };
const url = opt('--url', 'http://localhost:5080/graphql');
const only = opt('--only', '')?.split(',').filter(Boolean) ?? [];
const blockOnly = opt('--block', '')?.split(',').filter(Boolean) ?? [];
const show = args.includes('--show');
const method = opt('--method', 'POST');

const here = path.dirname(fileURLToPath(import.meta.url));
const blocksDir = path.join(here, '..', 'queries', 'blocks');
// A block lives in the file named after its id, so with --block only those files are loaded (a file that is being written does not stop the others).
const files = (await readdir(blocksDir)).filter(f => f.endsWith('.js') && (!blockOnly.length || blockOnly.includes(f.slice(0, -3)))).sort();
// The role of an item that names none is the first role of the catalog.
const defaultRole = (await import(pathToFileURL(path.join(here, '..', 'queries', 'roles.js')).href)).roles[0].id;

function firstOperationName(query) {
  const operations = [...query.matchAll(/^\s*(?:query|mutation|subscription)\s+(\w+)/gm)];
  return operations.length > 1 ? operations[0][1] : undefined;
}

let failed = 0, passed = 0, total = 0;
for (const f of files) {
  const block = (await import(pathToFileURL(path.join(blocksDir, f)).href)).default;
  if (blockOnly.length && !blockOnly.includes(block.id)) continue;
  for (const item of block.items) {
    if (only.length && !only.includes(item.id)) continue;
    total++;
    const started = Date.now();
    let res, body, status = 0, networkError = false;
    try {
      res = await fetch(url, {
        method,
        headers: { 'content-type': 'application/json', 'x-demo-role': item.role ?? defaultRole, ...(item.headers ?? {}) },
        body: JSON.stringify({ query: item.query, variables: item.variables ?? undefined, operationName: firstOperationName(item.query) }),
      });
      status = res.status;
      body = await res.json();
    } catch (e) { body = { errors: [{ message: String(e) }] }; networkError = true; }
    const ms = Date.now() - started;
    const errors = body.errors ?? [];
    const codes = errors.map(e => e.extensions?.code ?? e.message);
    let ok;
    if (networkError) ok = false; // the server did not answer: neither a result nor an expected error
    else if (item.expectError) {
      const needle = typeof item.expectError === 'string' ? item.expectError : null;
      ok = errors.length > 0 && (!needle || JSON.stringify(errors).includes(needle));
    } else if (item.expectNoData) ok = errors.length === 0 && body.extensions?.operationCost != null;
    else ok = errors.length === 0 && body.data != null;
    const stats = body.extensions?.athena;
    const info = stats ? ` q=${stats.queries ?? stats.queryCount ?? '?'} scanned=${stats.scannedBytes ?? stats.dataScannedInBytes ?? '?'}` : '';
    console.log(`${ok ? 'OK  ' : 'FAIL'} ${method} ${block.id}/${item.id}  http=${status} ${ms}ms${info}${errors.length ? '  errors=' + JSON.stringify(codes) : ''}`);
    if (!ok) { failed++; console.log('     ' + JSON.stringify(errors).slice(0, 700)); } else passed++;
    if (show) console.log(JSON.stringify(body.data, null, 1).slice(0, 1500));
  }
}
console.log(`\n${passed}/${total} passed, ${failed} failed`);
process.exitCode = failed ? 1 : 0;
