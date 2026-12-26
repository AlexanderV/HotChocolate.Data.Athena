// localStorage wrapper that never throws (private mode, quota, disabled storage) + a tiny settings store with subscriptions.

const PREFIX = 'athena-demo:';
const memory = new Map();

function backend() {
  try {
    const k = PREFIX + '__probe';
    window.localStorage.setItem(k, '1');
    window.localStorage.removeItem(k);
    return window.localStorage;
  } catch {
    return null;
  }
}

let ls = null;
try { ls = typeof window !== 'undefined' ? backend() : null; } catch { ls = null; }

export const store = {
  get(key, fallback = null) {
    try {
      const raw = ls ? ls.getItem(PREFIX + key) : memory.get(key);
      if (raw === null || raw === undefined) return fallback;
      return JSON.parse(raw);
    } catch {
      return fallback;
    }
  },
  set(key, value) {
    try {
      const raw = JSON.stringify(value);
      if (ls) ls.setItem(PREFIX + key, raw); else memory.set(key, raw);
      return true;
    } catch {
      return false;
    }
  },
  remove(key) {
    try { if (ls) ls.removeItem(PREFIX + key); else memory.delete(key); } catch { /* ignore */ }
  },
};

const DEFAULTS = {
  theme: 'auto', // auto | light | dark
  role: null, // null = first role of the catalog
  method: 'POST', // HTTP method of GraphQL requests: POST | QUERY
  sql: false, // "SQL і статистика" toggle
  layout: 'side', // side | stacked
  lastItem: null, // 'block/item'
  collapsedBlocks: {},
  sidebarOpen: true,
};

const listeners = new Set();
let state = { ...DEFAULTS, ...(store.get('settings', {}) || {}) };

export const settings = {
  get(key) { return state[key]; },
  set(key, value) {
    if (state[key] === value) return;
    state = { ...state, [key]: value };
    store.set('settings', state);
    for (const fn of listeners) { try { fn(key, value); } catch (e) { console.warn(e); } }
  },
  subscribe(fn) { listeners.add(fn); return () => listeners.delete(fn); },
};
