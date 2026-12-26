// Workbench: query editor + variables + headers + toolbar + results. Shared by the catalog and the sandbox.

import { h, icon, button, toast, copyText, debounce, observeWidth, clear } from './dom.js';
import { Editor } from './editor.js';
import { ResultsPanel } from './results.js';
import { execute, buildCurl, schemaStore } from './api.js';
import { settings } from './storage.js';
import { prettify, pickOperation, parseVariableDefs, parseHeaderLines, hasStatsDirective, hasDryRunDirective, setStatsDirective, setDryRunDirective } from './gql.js';

function pretty(obj) {
  if (obj === undefined || obj === null) return '';
  if (typeof obj === 'string') return obj;
  if (typeof obj === 'object' && !Object.keys(obj).length) return '';
  return JSON.stringify(obj, null, 2);
}

export class Workbench {
  /**
   * @param {object} o
   * @param {'catalog'|'sandbox'} o.mode
   * @param {() => string} o.getRole
   * @param {() => void} [o.onStateChange]
   * @param {(entry: object) => void} [o.onExecuted]
   * @param {Array<HTMLElement>} [o.extraActions]
   * @param {() => void} [o.onOpenSandbox]
   */
  constructor(o) {
    this.mode = o.mode;
    this.getRole = o.getRole;
    this.onStateChange = o.onStateChange || (() => {});
    this.onExecuted = o.onExecuted || (() => {});
    this.original = null;
    this.meta = {};
    this.controller = null;
    this.running = false;
    this.lastResult = null;

    const notify = debounce(() => this.onStateChange(), 120);
    this._notify = notify;

    this.queryEditor = new Editor({
      lang: 'graphql', ariaLabel: 'GraphQL-запит',
      onChange: () => { this._notify(); },
      onRun: () => this.run(),
      onFormat: () => this.prettify(),
      getSchemaIndex: () => { const s = schemaStore.peek(); return s ? s.index : null; },
      ensureSchema: () => this.ensureSchema(),
    });
    this.varsEditor = new Editor({
      lang: 'json', lineNumbers: false, ariaLabel: 'Змінні (JSON)',
      onChange: () => { this._validateVars(); this._notify(); },
      onRun: () => this.run(),
    });
    this.headersArea = h('textarea', { class: 'headers-area', rows: '3', spellcheck: 'false', 'aria-label': 'Додаткові заголовки', placeholder: 'X-Custom-Header: значення\n# по одному заголовку в рядку' });
    this.headersArea.addEventListener('input', () => { this._renderHeadersHint(); this._notify(); });
    this.headersArea.addEventListener('keydown', (e) => { if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); this.run(); } });

    this.varsError = h('div', { class: 'field-error', hidden: true, role: 'alert' });
    this.headersHint = h('div', { class: 'headers-hint' });
    this.varsDetails = h('details', { class: 'wb-details' },
      h('summary', {}, icon('braces', 14), h('span', { text: 'Змінні' }), h('span', { class: 'summary-chip', hidden: true })),
      h('div', { class: 'vars-box' }, this.varsEditor.el), this.varsError);
    this.headersDetails = h('details', { class: 'wb-details' },
      h('summary', {}, icon('terminal', 14), h('span', { text: 'Заголовки' }), h('span', { class: 'summary-chip', hidden: true })),
      this.headersHint, this.headersArea);

    this.runBtn = button('Виконати', { icon: 'play', primary: true, title: 'Виконати запит (Ctrl+Enter)', onClick: () => this.run() });
    this.cancelBtn = button('Скасувати', { icon: 'stop', cls: 'btn-danger', title: 'Скасувати виконання', onClick: () => this.cancel() });
    this.cancelBtn.hidden = true;
    this.prettifyBtn = button('Prettify', { icon: 'format', cls: 'btn-ghost', title: 'Відформатувати запит (Shift+Alt+F)', onClick: () => this.prettify() });
    this.resetBtn = button('Скинути', { icon: 'reset', cls: 'btn-ghost', title: 'Повернути оригінальний запит із каталогу', onClick: () => this.reset() });
    this.resetBtn.hidden = o.mode !== 'catalog';
    this.curlBtn = button('cURL', { icon: 'copy', cls: 'btn-ghost', title: 'Копіювати запит як cURL', onClick: () => this.copyCurl() });
    this.dryBtn = button('Лише SQL', { icon: 'eye', cls: 'btn-ghost', title: 'Додати @athena(dryRun: true): показати SQL без виконання', onClick: () => this.toggleDryRun() });
    this.dryBtn.setAttribute('aria-pressed', 'false');
    this.layoutBtn = button('', { icon: 'columns', cls: 'btn-ghost btn-icon', title: 'Перемкнути розташування результату (збоку / знизу)', onClick: () => settings.set('layout', settings.get('layout') === 'side' ? 'stacked' : 'side') });
    this.sandboxBtn = o.onOpenSandbox ? button('У пісочниці', { icon: 'open', cls: 'btn-ghost', title: 'Відкрити цей запит у пісочниці', onClick: o.onOpenSandbox }) : null;

    this.toolbar = h('div', { class: 'wb-toolbar' },
      h('div', { class: 'wb-actions-main' }, this.runBtn, this.cancelBtn),
      h('div', { class: 'wb-actions-more' }, this.prettifyBtn, this.dryBtn, this.resetBtn, this.curlBtn, this.sandboxBtn, ...(o.extraActions || []), this.layoutBtn));

    this.hintLine = h('div', { class: 'wb-hint dim', html: '<kbd>Ctrl</kbd>+<kbd>Enter</kbd> — виконати · <kbd>Ctrl</kbd>+<kbd>Пробіл</kbd> — підказки зі схеми · <kbd>Shift</kbd>+<kbd>Alt</kbd>+<kbd>F</kbd> — форматувати' });
    this.left = h('div', { class: 'wb-left' }, this.toolbar, h('div', { class: 'wb-editor' }, this.queryEditor.el), this.varsDetails, this.headersDetails, this.hintLine);

    this.results = new ResultsPanel({ getContext: () => this._resultContext() });
    this.right = h('div', { class: 'wb-right' }, this.results.el);
    this.el = h('div', { class: 'wb layout-stacked' }, this.left, this.right);

    this._layoutDispose = observeWidth(this.el, () => this._applyLayout());
    this._unsubSettings = settings.subscribe((k) => { if (k === 'layout') this._applyLayout(); });
    this._applyLayout();
    this._renderHeadersHint();
  }

  // ---- layout ------------------------------------------------------------------------------

  _applyLayout() {
    const pref = settings.get('layout');
    // hysteresis: the switch itself can add or remove the page scrollbar (a few px), which must not flip the layout back and forth
    const width = this.el.clientWidth;
    let wide = this._wide === undefined ? width >= 1000 : this._wide;
    if (width >= 1040) wide = true; else if (width < 960) wide = false;
    this._wide = wide;
    const side = pref === 'side' && wide;
    this.el.classList.toggle('layout-side', side);
    this.el.classList.toggle('layout-stacked', !side);
    const swap = this.layoutBtn.querySelector('.icon');
    this.layoutBtn.title = pref === 'side' ? 'Результат збоку (натисніть, щоб розмістити знизу)' : 'Результат знизу (натисніть, щоб розмістити збоку)';
    this.layoutBtn.classList.toggle('active', pref === 'side');
    this.layoutBtn.hidden = !wide;
    if (swap) swap.replaceWith(icon(pref === 'side' ? 'columns' : 'rows'));
  }

  // ---- state -------------------------------------------------------------------------------

  /** Load a query into the workbench. */
  load({ query, variables, headers, original, chart, expectError, notes, keepResult = false } = {}) {
    this.cancel(true);
    this.queryEditor.setValue(query || '');
    this.varsEditor.setValue(pretty(variables));
    this.headersArea.value = typeof headers === 'string' ? headers : Object.entries(headers || {}).map(([k, v]) => `${k}: ${v}`).join('\n');
    this.original = original || null;
    this.meta = { chart: chart || {}, expectError: expectError || null, notes: notes || [] };
    this.resetBtn.hidden = !(this.mode === 'catalog' && this.original);
    this.queryEditor.fitHeight(150, 420);
    this._validateVars();
    this._renderHeadersHint();
    this._syncSummaries(true);
    if (!keepResult) this.results.showIdle();
    this._syncFlags();
    this.onStateChange();
  }

  getState() {
    return { query: this.queryEditor.getValue(), variables: this.varsEditor.getValue(), headers: this.headersArea.value };
  }

  hasStats() { return hasStatsDirective(this.queryEditor.getValue()); }
  hasDryRun() { return hasDryRunDirective(this.queryEditor.getValue()); }

  _syncFlags() {
    const dry = this.hasDryRun();
    this.dryBtn.setAttribute('aria-pressed', String(dry));
    this.dryBtn.classList.toggle('active', dry);
  }

  /** Insert / remove @athena(statistics: true, explain: true) in the editor text (undoable). */
  setStats(on) {
    const cur = this.queryEditor.getValue();
    const next = setStatsDirective(cur, on);
    if (next !== cur) this.queryEditor.setValue(next, { undoable: true, keepCursor: true });
    this._syncFlags();
  }

  toggleDryRun() {
    const cur = this.queryEditor.getValue();
    const on = !this.hasDryRun();
    const next = setDryRunDirective(cur, on);
    if (next === cur) { toast('Не знайдено операцію, до якої можна додати @athena', { kind: 'warn' }); return; }
    this.queryEditor.setValue(next, { undoable: true, keepCursor: true });
    this._syncFlags();
    this._notify();
  }

  prettify() {
    const cur = this.queryEditor.getValue();
    const next = prettify(cur);
    if (next === cur) { toast('Запит уже відформатований', { timeout: 1500 }); return; }
    this.queryEditor.setValue(next, { undoable: true });
    this.queryEditor.fitHeight(150, 420);
  }

  reset() {
    if (!this.original) return;
    this.load({ ...this.original, original: this.original, chart: this.meta.chart, expectError: this.meta.expectError, notes: this.meta.notes, keepResult: true });
    if (settings.get('sql')) this.setStats(true);
    toast('Запит повернено до оригіналу', { timeout: 1500 });
  }

  _syncSummaries(initial = false) {
    const vtext = this.varsEditor.getValue().trim();
    const vchip = this.varsDetails.querySelector('.summary-chip');
    vchip.hidden = !vtext;
    vchip.textContent = vtext ? `${vtext.split('\n').length} ряд.` : '';
    if (initial) this.varsDetails.open = !!vtext;
    const { headers } = parseHeaderLines(this.headersArea.value);
    const n = Object.keys(headers).length;
    const hchip = this.headersDetails.querySelector('.summary-chip');
    hchip.hidden = !n;
    hchip.textContent = n ? String(n) : '';
    if (initial) this.headersDetails.open = n > 0;
  }

  _renderHeadersHint() {
    const role = this.getRole();
    const { errors } = parseHeaderLines(this.headersArea.value);
    clear(this.headersHint).append(
      h('span', { class: 'dim', text: 'Роль із перемикача надсилається як ' }),
      h('code', { text: `X-Demo-Role: ${role}` }),
      h('span', { class: 'dim', text: '. Заголовок нижче з тим самим іменем її перевизначить.' }),
      ...(errors.length ? [h('div', { class: 'field-error', text: 'Рядки без «Ім\'я: значення» буде проігноровано — ' + errors.join('; ') })] : []));
    this._syncSummaries();
  }

  _validateVars() {
    const text = this.varsEditor.getValue();
    if (!text.trim()) { this.varsError.hidden = true; this._syncSummaries(); return { ok: true, value: {} }; }
    try {
      const value = JSON.parse(text);
      if (value === null || typeof value !== 'object' || Array.isArray(value)) throw new Error('змінні мають бути JSON-об\'єктом, наприклад { "first": 10 }');
      this.varsError.hidden = true;
      this._syncSummaries();
      return { ok: true, value };
    } catch (e) {
      this.varsError.textContent = 'JSON змінних некоректний: ' + (e && e.message ? e.message : e);
      this.varsError.hidden = false;
      return { ok: false, error: e };
    }
  }

  getHeaders() {
    const { headers } = parseHeaderLines(this.headersArea.value);
    const out = { 'X-Demo-Role': this.getRole() };
    // user headers win, but compare names case-insensitively for the role header
    for (const [k, v] of Object.entries(headers)) {
      if (k.toLowerCase() === 'x-demo-role') delete out['X-Demo-Role'];
      out[k] = v;
    }
    return out;
  }

  ensureSchema() {
    schemaStore.load({ 'X-Demo-Role': this.getRole() }).catch(() => {});
  }

  _resultContext() {
    return {
      chartHint: this.meta.chart || {},
      expectError: this.meta.expectError,
      notes: this.meta.notes,
      enableStats: () => { this.setStats(true); this.run(); },
      loadMore: (cursor) => this.loadMore(cursor),
    };
  }

  loadMore(cursor) {
    const query = this.queryEditor.getValue();
    const op = pickOperation(query, this.queryEditor.getCursor());
    const defs = parseVariableDefs(query, op);
    if (!defs.some((d) => d.name === 'after')) {
      toast('Щоб гортати сторінки, оголосіть у запиті змінну $after і передайте її в аргумент after.', { kind: 'warn', timeout: 5000 });
      return;
    }
    const v = this._validateVars();
    if (!v.ok) return;
    const value = { ...v.value, after: cursor };
    this.varsEditor.setValue(JSON.stringify(value, null, 2), { undoable: true });
    this.run();
  }

  // ---- execution ---------------------------------------------------------------------------

  cancel(silent = false) {
    if (this.controller) {
      if (silent) this._discardRun = this.controller; // the user moved on: the aborted result must not be shown
      this.controller.abort();
      this.controller = null;
    }
    if (silent) this._setRunning(false);
  }

  _setRunning(on) {
    this.running = on;
    this.runBtn.disabled = on;
    this.cancelBtn.hidden = !on;
    this.el.classList.toggle('is-running', on);
  }

  async run() {
    if (this.running) return;
    const query = this.queryEditor.getValue();
    if (!query.trim()) { toast('Запит порожній', { kind: 'warn', timeout: 2000 }); this.queryEditor.focus(); return; }
    const v = this._validateVars();
    if (!v.ok) { this.varsDetails.open = true; toast('Виправте JSON змінних', { kind: 'warn' }); return; }
    const op = pickOperation(query, this.queryEditor.getCursor());
    const headers = this.getHeaders();
    const controller = new AbortController();
    this.controller = controller;
    this._setRunning(true);
    this.results.showRunning({ onCancel: () => this.cancel() });
    // the schema is needed for autocomplete anyway; warm it up in the background
    if (!schemaStore.peek()) this.ensureSchema();
    const res = await execute({ query, variables: v.value, operationName: op && op.name ? op.name : undefined, headers, signal: controller.signal });
    if (this.controller === controller) this.controller = null;
    if (this._discardRun === controller) { this._discardRun = null; return; }
    this._setRunning(false);
    this.lastResult = res;
    this.results.showResult(res, this._resultContext());
    this.onExecuted({ query, variables: this.varsEditor.getValue(), headers: this.headersArea.value, ok: !res.error && !(res.json && res.json.errors && res.json.errors.length), ms: res.elapsedMs, ts: Date.now() });
  }

  copyCurl() {
    const v = this._validateVars();
    const query = this.queryEditor.getValue();
    const op = pickOperation(query, this.queryEditor.getCursor());
    const curl = buildCurl({ query, variables: v.ok ? v.value : {}, operationName: op && op.name ? op.name : undefined, headers: this.getHeaders() });
    copyText(curl, 'cURL скопійовано');
  }

  destroy() {
    this._layoutDispose();
    this._unsubSettings();
    this.queryEditor.destroy();
    this.varsEditor.destroy();
  }
}
