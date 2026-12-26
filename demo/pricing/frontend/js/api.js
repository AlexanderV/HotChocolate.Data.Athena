// GraphQL HTTP client, health probe, cURL builder, introspection loader/cache.

import { buildSchemaIndex, introspectionQueries } from './schemamodel.js';
import { settings } from './storage.js';

export const BIG_RESPONSE_BYTES = 5 * 1024 * 1024;

/** HTTP methods the demo can use for GraphQL requests. QUERY is the IETF "safe method with a body"; mutations need POST. */
export const HTTP_METHODS = ['POST', 'QUERY'];

/** The method chosen in the header switch (persisted); anything unknown falls back to POST. Always upper case. */
export function getHttpMethod() {
  const m = settings.get('method');
  return HTTP_METHODS.includes(m) ? m : 'POST';
}

export function getConfig() {
  const c = (typeof window !== 'undefined' && window.DEMO_CONFIG) || {};
  return { graphqlUrl: '/graphql', healthUrl: '/health/live', requestTimeoutMs: 300000, ...c };
}

function byteLength(text) {
  try { return new TextEncoder().encode(text).length; } catch { return text.length; }
}

/**
 * Execute a GraphQL request. Never throws: always resolves with a result object
 * { method, status, statusText, ok, elapsedMs, bytes, json, text, contentType, allow, error: null | { kind, message, detail } }
 * error.kind: 'network' | 'method' | 'aborted' | 'timeout' | 'parse' | 'http'
 * `method` is the HTTP method used (the header switch unless given); the name is sent as is, in upper case, without normalisation.
 */
export async function execute({ query, variables, operationName, headers = {}, signal, url, timeoutMs, method }) {
  const cfg = getConfig();
  const target = url || cfg.graphqlUrl;
  const verb = method || getHttpMethod();
  const body = { query };
  if (variables && Object.keys(variables).length) body.variables = variables;
  if (operationName) body.operationName = operationName;
  const started = performance.now();
  const controller = new AbortController();
  let timedOut = false;
  const limit = timeoutMs ?? cfg.requestTimeoutMs;
  const timer = limit > 0 ? setTimeout(() => { timedOut = true; controller.abort(); }, limit) : null;
  const onAbort = () => controller.abort();
  if (signal) { if (signal.aborted) controller.abort(); else signal.addEventListener('abort', onAbort, { once: true }); }
  const result = { method: verb, status: 0, statusText: '', ok: false, elapsedMs: 0, bytes: 0, json: null, text: '', contentType: '', allow: '', error: null };
  try {
    const resp = await fetch(target, {
      method: verb,
      headers: { 'Content-Type': 'application/json', Accept: 'application/json', ...headers },
      body: JSON.stringify(body),
      signal: controller.signal,
    });
    result.status = resp.status;
    result.statusText = resp.statusText;
    result.ok = resp.ok;
    result.contentType = resp.headers.get('content-type') || '';
    result.allow = resp.headers.get('allow') || '';
    const text = await resp.text();
    result.text = text;
    result.bytes = byteLength(text);
    try {
      result.json = text ? JSON.parse(text) : null;
    } catch {
      result.json = null;
    }
    const looksLikeGraphql = result.json && typeof result.json === 'object' && ('data' in result.json || 'errors' in result.json || 'extensions' in result.json);
    if (!looksLikeGraphql) {
      if (!resp.ok) {
        result.error = { kind: 'http', message: `HTTP ${resp.status}${resp.statusText ? ' ' + resp.statusText : ''}`, detail: snippet(text) };
      } else {
        result.error = { kind: 'parse', message: 'Відповідь сервера не є GraphQL JSON', detail: snippet(text) };
      }
    }
  } catch (e) {
    if (controller.signal.aborted) {
      result.error = timedOut
        ? { kind: 'timeout', message: `Перевищено час очікування (${Math.round(limit / 1000)} с)`, detail: '' }
        : { kind: 'aborted', message: 'Запит скасовано', detail: '' };
    } else if (verb !== 'POST') {
      // fetch() rejects with a TypeError when a proxy, a CORS preflight or the server drops a method it does not know; never retried silently
      result.error = { kind: 'method', message: `Сервер або проксі не прийняв метод ${verb}. Перемкніть на POST.`, detail: String(e && e.message ? e.message : e) };
    } else {
      result.error = { kind: 'network', message: 'Не вдалося з\'єднатися з сервером', detail: String(e && e.message ? e.message : e) };
    }
  } finally {
    if (timer) clearTimeout(timer);
    if (signal) signal.removeEventListener('abort', onAbort);
    result.elapsedMs = performance.now() - started;
  }
  return result;
}

function snippet(text) {
  const t = String(text || '').trim();
  if (!t) return '';
  return t.length > 1200 ? t.slice(0, 1200) + '…' : t;
}

/** GET health URL. Resolves true when 200. */
export async function checkHealth() {
  const cfg = getConfig();
  const ctl = new AbortController();
  const timer = setTimeout(() => ctl.abort(), 4000);
  try {
    const r = await fetch(cfg.healthUrl, { method: 'GET', cache: 'no-store', signal: ctl.signal });
    return r.status === 200;
  } catch {
    return false;
  } finally {
    clearTimeout(timer);
  }
}

function shellQuote(s) {
  return "'" + String(s).replace(/'/g, "'\\''") + "'";
}

export function buildCurl({ query, variables, operationName, headers = {}, method }) {
  const cfg = getConfig();
  const verb = method || getHttpMethod();
  let url = cfg.graphqlUrl;
  try { url = new URL(url, window.location.href).href; } catch { /* keep relative */ }
  const body = { query };
  if (variables && Object.keys(variables).length) body.variables = variables;
  if (operationName) body.operationName = operationName;
  const lines = [`curl -X ${verb} ${shellQuote(url)}`, `  -H ${shellQuote('Content-Type: application/json')}`];
  for (const [k, v] of Object.entries(headers)) lines.push(`  -H ${shellQuote(`${k}: ${v}`)}`);
  lines.push(`  --data-raw ${shellQuote(JSON.stringify(body))}`);
  return lines.join(' \\\n');
}

// ---------------------------------------------------------------------------------------------
// Introspection cache (in memory, keyed by the request headers)

const cache = new Map(); // key -> { promise, value }
const failures = new Map(); // key -> { at, error }
const RETRY_AFTER_MS = 15000;
const subscribers = new Set();
let lastKey = null;

const keyOf = (headers) => JSON.stringify(Object.entries(headers || {}).sort());

export const schemaStore = {
  /** Cached index for the last requested key, or null. */
  peek() {
    const e = lastKey && cache.get(lastKey);
    return e && e.value ? e.value : null;
  },
  subscribe(fn) { subscribers.add(fn); return () => subscribers.delete(fn); },
  /** Load (or reuse) the schema for these headers. Rejects with Error(message) on failure. */
  load(headers = {}, { force = false } = {}) {
    const key = keyOf(headers);
    lastKey = key;
    const failed = failures.get(key);
    if (failed && !force && Date.now() - failed.at < RETRY_AFTER_MS) return Promise.reject(failed.error);
    const existing = cache.get(key);
    if (existing && !force && (existing.value || existing.promise)) return existing.promise || Promise.resolve(existing.value);
    const entry = { promise: null, value: null };
    entry.promise = fetchSchema(headers).then((value) => {
      entry.value = value;
      entry.promise = null;
      failures.delete(key);
      for (const fn of subscribers) { try { fn(value); } catch (e) { console.warn(e); } }
      return value;
    }, (err) => {
      cache.delete(key);
      failures.set(key, { at: Date.now(), error: err });
      throw err;
    });
    cache.set(key, entry);
    return entry.promise;
  },
};

async function fetchSchema(headers) {
  let lastError = null;
  for (const query of introspectionQueries()) {
    const res = await execute({ query, headers, timeoutMs: 60000 });
    if (res.error) { lastError = new Error(res.error.message + (res.error.detail ? `: ${res.error.detail.slice(0, 200)}` : '')); if (res.error.kind === 'network' || res.error.kind === 'method' || res.error.kind === 'timeout') break; continue; }
    const schema = res.json && res.json.data && res.json.data.__schema;
    if (schema) return { schema, index: buildSchemaIndex(schema), bytes: res.bytes, elapsedMs: res.elapsedMs };
    const msg = (res.json.errors && res.json.errors[0] && res.json.errors[0].message) || 'Сервер не повернув __schema';
    lastError = new Error(msg);
  }
  throw lastError || new Error('Не вдалося завантажити схему');
}
