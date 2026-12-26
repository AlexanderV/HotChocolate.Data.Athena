// Code editor: a transparent <textarea> over a syntax-highlighted <pre>, line numbers, auto-indent, auto-close brackets,
// bracket matching and schema-aware autocomplete. The textarea value is only replaced through execCommand('insertText')
// (or setRangeText as a fallback) so the browser undo stack stays intact.

import { h, icon } from './dom.js';
import { highlight, highlightJson, matchBracket } from './gql.js';
import { escapeHtml } from './format.js';
import { computeCompletions } from './complete.js';

const PAIRS = { '(': ')', '[': ']', '{': '}', '"': '"' };
const CLOSERS = new Set([')', ']', '}', '"']);
const MAX_HIGHLIGHT = 300000;

const KIND_BADGE = { field: 'ƒ', arg: 'a', enum: 'E', type: 'T', directive: '@', variable: '$', keyword: 'k', value: 'v' };

export class Editor {
  /**
   * @param {object} o
   * @param {'graphql'|'json'|'text'} [o.lang]
   * @param {string} [o.value]
   * @param {boolean} [o.lineNumbers]
   * @param {string} [o.ariaLabel]
   * @param {(value: string) => void} [o.onChange]
   * @param {() => void} [o.onRun]
   * @param {() => void} [o.onFormat]
   * @param {() => any} [o.getSchemaIndex]  returns the schema index or null
   * @param {() => void} [o.ensureSchema]   asks the owner to load the schema in the background
   */
  constructor(o = {}) {
    this.lang = o.lang || 'graphql';
    this.onChange = o.onChange || (() => {});
    this.onRun = o.onRun || null;
    this.onFormat = o.onFormat || null;
    this.getSchemaIndex = o.getSchemaIndex || null;
    this.ensureSchema = o.ensureSchema || null;
    this.marks = new Set();
    this.ac = null;
    this._composing = false;

    this.gutterInner = h('div', { class: 'ed-gutter-inner' });
    this.gutter = h('div', { class: 'ed-gutter', 'aria-hidden': 'true' }, this.gutterInner);
    this.code = h('code');
    this.pre = h('pre', { class: 'ed-hl', 'aria-hidden': 'true' }, this.code);
    this.ta = h('textarea', {
      class: 'ed-input', spellcheck: 'false', autocapitalize: 'off', autocomplete: 'off', autocorrect: 'off', wrap: 'off',
      'aria-label': o.ariaLabel || 'Редактор', placeholder: o.placeholder || null,
    });
    this.measure = h('span', { class: 'ed-measure', 'aria-hidden': 'true', text: '0000000000' });
    this.acBox = h('div', { class: 'ed-ac', hidden: true, role: 'listbox' });
    this.body = h('div', { class: 'ed-body' }, this.pre, this.ta, this.measure);
    this.el = h('div', { class: `editor editor-${this.lang}${o.lineNumbers === false ? ' no-gutter' : ''}` },
      o.lineNumbers === false ? null : this.gutter, this.body, this.acBox);

    this.ta.value = o.value || '';
    this._bind();
    this.render();
  }

  // ---- public API --------------------------------------------------------------------------

  getValue() { return this.ta.value; }

  /** Replace the whole text. With `undoable` the change is one step of the browser undo stack. */
  setValue(text, { undoable = false, keepCursor = false } = {}) {
    text = String(text ?? '');
    const old = this.ta.value;
    if (text === old) return;
    const pos = this.ta.selectionStart;
    if (undoable) {
      const prevFocus = document.activeElement;
      this._replace(0, old.length, text);
      if (keepCursor) {
        // keep the caret on the same text: shift it by the size of the change that happened before it
        let pre = 0;
        while (pre < old.length && pre < text.length && old[pre] === text[pre]) pre++;
        let suf = 0;
        while (suf < old.length - pre && suf < text.length - pre && old[old.length - 1 - suf] === text[text.length - 1 - suf]) suf++;
        const np = pos <= pre ? pos : pos >= old.length - suf ? pos + (text.length - old.length) : pre;
        this.ta.setSelectionRange(np, np);
      } else this.ta.setSelectionRange(text.length, text.length);
      // programmatic edits (header switch, buttons) must not steal the focus from the control that caused them
      if (prevFocus && prevFocus !== this.ta && prevFocus !== document.body && prevFocus.focus) prevFocus.focus({ preventScroll: true });
      else if (prevFocus !== this.ta) this.ta.blur();
    } else {
      this.ta.value = text;
      this.ta.setSelectionRange(0, 0);
      this.ta.scrollTop = 0;
      this.ta.scrollLeft = 0;
      this.closeAc();
      this.marks = new Set();
      this.render();
    }
  }

  focus() { this.ta.focus({ preventScroll: true }); }
  getCursor() { return this.ta.selectionStart; }

  /** Set the height of the editor from its content (clamped). */
  fitHeight(min = 140, max = 460) {
    const lines = this.ta.value.split('\n').length;
    const px = Math.max(min, Math.min(max, lines * 20 + 28));
    this.el.style.height = px + 'px';
    this.syncScroll();
  }

  // ---- internals ---------------------------------------------------------------------------

  _bind() {
    const ta = this.ta;
    ta.addEventListener('input', (e) => this._onInput(e));
    ta.addEventListener('scroll', () => this.syncScroll());
    ta.addEventListener('keydown', (e) => this._onKeyDown(e));
    ta.addEventListener('blur', () => setTimeout(() => this.closeAc(), 120));
    ta.addEventListener('click', () => { this.closeAc(); this._updateMarks(); });
    ta.addEventListener('compositionstart', () => { this._composing = true; });
    ta.addEventListener('compositionend', () => { this._composing = false; });
    this._selListener = () => { if (document.activeElement === ta) this._updateMarks(); };
    document.addEventListener('selectionchange', this._selListener);
    this._scrollListener = (e) => { if (this.ac && e.target !== this.ta && !this.acBox.contains(e.target)) this.closeAc(); };
    window.addEventListener('scroll', this._scrollListener, true);
    if (typeof ResizeObserver !== 'undefined') {
      // synced in the next frame, not inside the observer delivery (no same-frame resize loop)
      this._ro = new ResizeObserver(() => {
        if (this._raf) return;
        this._raf = requestAnimationFrame(() => { this._raf = 0; this.syncScroll(); });
      });
      this._ro.observe(this.el);
    }
    this.acBox.addEventListener('mousedown', (e) => {
      e.preventDefault();
      const li = e.target.closest('[data-i]');
      if (li && this.ac) { this.ac.index = Number(li.dataset.i); this.acceptAc(); }
    });
  }

  render() {
    const value = this.ta.value;
    let html;
    if (value.length > MAX_HIGHLIGHT || this.lang === 'text') html = escapeHtml(value);
    else if (this.lang === 'json') html = highlightJson(value);
    else html = highlight(value, this.marks);
    this.code.innerHTML = html + '\n\u200b';
    this._renderGutter(value);
    this.syncScroll();
  }

  _renderGutter(value) {
    if (this.el.classList.contains('no-gutter')) return;
    let n = 1;
    for (let i = 0; i < value.length; i++) if (value.charCodeAt(i) === 10) n++;
    if (n === this._lines) return;
    this._lines = n;
    let s = '';
    for (let i = 1; i <= n; i++) s += i + '\n';
    this.gutterInner.textContent = s;
    this.gutter.style.width = Math.max(34, String(n).length * 8 + 24) + 'px';
  }

  syncScroll() {
    const ta = this.ta;
    const sbw = ta.offsetWidth - ta.clientWidth;
    const sbh = ta.offsetHeight - ta.clientHeight;
    if (sbw !== this._sbw || sbh !== this._sbh) {
      this._sbw = sbw;
      this._sbh = sbh;
      this.body.style.setProperty('--ed-sbw', sbw + 'px');
      this.body.style.setProperty('--ed-sbh', sbh + 'px');
    }
    this.pre.scrollTop = ta.scrollTop;
    this.pre.scrollLeft = ta.scrollLeft;
    this.gutterInner.style.transform = `translateY(${-ta.scrollTop}px)`;
  }

  _updateMarks() {
    if (this.lang === 'text') return;
    const ta = this.ta;
    const next = new Set();
    if (ta.selectionStart === ta.selectionEnd && ta.value.length < 100000) {
      const v = ta.value;
      const p = ta.selectionStart;
      for (const pos of [p - 1, p]) {
        if (pos >= 0 && pos < v.length && '(){}[]'.includes(v[pos])) {
          const m = matchBracket(v, pos);
          if (m !== null) { next.add(pos); next.add(m); break; }
        }
      }
    }
    const same = next.size === this.marks.size && [...next].every((x) => this.marks.has(x));
    if (!same) { this.marks = next; this.render(); }
  }

  _replace(start, end, text, caretOffset = null) {
    const ta = this.ta;
    if (document.activeElement !== ta) ta.focus({ preventScroll: true });
    ta.setSelectionRange(start, end);
    let ok = false;
    try { ok = document.execCommand('insertText', false, text); } catch { ok = false; }
    if (!ok || ta.value.slice(start, start + text.length) !== text) {
      ta.setRangeText(text, start, end, 'end');
      ta.dispatchEvent(new Event('input', { bubbles: true }));
    }
    if (caretOffset !== null) ta.setSelectionRange(start + caretOffset, start + caretOffset);
  }

  _onInput(e) {
    this.render();
    this.onChange(this.ta.value);
    if (this._composing || e.isComposing) return;
    if (this.lang !== 'graphql') return;
    const data = e.inputType === 'insertText' ? e.data : null;
    if (this.ac) {
      if ((data && /[A-Za-z0-9_$@]/.test(data)) || e.inputType === 'deleteContentBackward') this.openAc(false);
      else this.closeAc();
    } else if (data && /[A-Za-z_$@]/.test(data)) {
      this.openAc(false);
    }
  }

  _onKeyDown(e) {
    const ta = this.ta;
    if (e.isComposing || this._composing) return;
    if (this.ac) {
      if (e.key === 'ArrowDown') { e.preventDefault(); this._moveAc(1); return; }
      if (e.key === 'ArrowUp') { e.preventDefault(); this._moveAc(-1); return; }
      if (e.key === 'PageDown') { e.preventDefault(); this._moveAc(8); return; }
      if (e.key === 'PageUp') { e.preventDefault(); this._moveAc(-8); return; }
      if ((e.key === 'Enter' || e.key === 'Tab') && !e.ctrlKey && !e.metaKey && !e.shiftKey) { e.preventDefault(); this.acceptAc(); return; }
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); this.closeAc(); return; }
      if (e.key === 'ArrowLeft' || e.key === 'ArrowRight' || e.key === 'Home' || e.key === 'End') this.closeAc();
    }
    const mod = e.ctrlKey || e.metaKey;
    if (mod && e.key === 'Enter') { e.preventDefault(); this.closeAc(); if (this.onRun) this.onRun(); return; }
    if (mod && (e.key === ' ' || e.code === 'Space') && this.lang === 'graphql') { e.preventDefault(); this.openAc(true); return; }
    if (e.altKey && e.shiftKey && (e.key === 'F' || e.key === 'f')) { e.preventDefault(); if (this.onFormat) this.onFormat(); return; }
    if (mod && e.key === '/' && this.lang === 'graphql') { e.preventDefault(); this._toggleComment(); return; }
    if (e.key === 'Tab' && !mod && !e.altKey) { e.preventDefault(); this._tab(e.shiftKey); return; }
    if (e.key === 'Enter' && !mod && !e.altKey && !e.shiftKey) { if (this._smartEnter()) e.preventDefault(); return; }
    if (e.key === 'Backspace' && !mod && !e.altKey) { if (this._smartBackspace()) e.preventDefault(); return; }
    if (!mod && !e.altKey && e.key.length === 1 && this.lang !== 'text') {
      if (this._autoPair(e.key)) e.preventDefault();
    }
  }

  _autoPair(key) {
    const ta = this.ta;
    const v = ta.value;
    const s = ta.selectionStart;
    const eEnd = ta.selectionEnd;
    const next = v[eEnd];
    const prev = v[s - 1];
    if (CLOSERS.has(key) && s === eEnd && next === key) {
      // typing a closer over the same closer: just step over it
      if (key !== '"' || prev !== '\\') { ta.setSelectionRange(s + 1, s + 1); this._updateMarks(); return true; }
    }
    if (!(key in PAIRS)) return false;
    const close = PAIRS[key];
    if (s !== eEnd) {
      // wrap the selection
      const sel = v.slice(s, eEnd);
      this._replace(s, eEnd, key + sel + close);
      ta.setSelectionRange(s + 1, s + 1 + sel.length);
      return true;
    }
    if (key === '"') {
      // do not pair after a word character or another quote (closing / block strings / apostrophes)
      if (prev && /[A-Za-z0-9_"\\]/.test(prev)) return false;
      if (this._insideString(s)) return false;
    }
    if (next && !/[\s)\]},;]/.test(next)) return false;
    this._replace(s, eEnd, key + close, 1);
    return true;
  }

  _insideString(pos) {
    // cheap check: odd number of unescaped quotes on the current line before pos
    const v = this.ta.value;
    const ls = v.lastIndexOf('\n', pos - 1) + 1;
    const line = v.slice(ls, pos);
    const m = line.match(/(?<!\\)"/g);
    return !!m && m.length % 2 === 1;
  }

  _smartEnter() {
    const ta = this.ta;
    const v = ta.value;
    const s = ta.selectionStart;
    const e = ta.selectionEnd;
    const ls = v.lastIndexOf('\n', s - 1) + 1;
    const linePrefix = v.slice(ls, s);
    const indent = /^[ \t]*/.exec(linePrefix)[0];
    const lastCh = linePrefix.trimEnd().slice(-1);
    const next = v[e];
    const opens = '{([';
    const closeOf = { '{': '}', '(': ')', '[': ']' };
    if (opens.includes(lastCh) && lastCh === linePrefix.slice(-1) && next === closeOf[lastCh]) {
      const text = '\n' + indent + '  ' + '\n' + indent;
      this._replace(s, e, text, 1 + indent.length + 2);
      return true;
    }
    if (opens.includes(lastCh)) { this._replace(s, e, '\n' + indent + '  '); return true; }
    if (indent) { this._replace(s, e, '\n' + indent); return true; }
    return false;
  }

  _smartBackspace() {
    const ta = this.ta;
    const v = ta.value;
    const s = ta.selectionStart;
    if (s !== ta.selectionEnd || s === 0) return false;
    const prev = v[s - 1];
    const next = v[s];
    if (prev in PAIRS && PAIRS[prev] === next) {
      this._replace(s - 1, s + 1, '', 0);
      return true;
    }
    // delete one indent level (two spaces) at once
    const ls = v.lastIndexOf('\n', s - 1) + 1;
    const before = v.slice(ls, s);
    if (before.length >= 2 && /^ +$/.test(before) && before.length % 2 === 0) {
      this._replace(s - 2, s, '', 0);
      return true;
    }
    return false;
  }

  _tab(shift) {
    const ta = this.ta;
    const v = ta.value;
    const s = ta.selectionStart;
    const e = ta.selectionEnd;
    const multiline = v.slice(s, e).includes('\n');
    if (!shift && !multiline) {
      const ls = v.lastIndexOf('\n', s - 1) + 1;
      const col = s - ls;
      this._replace(s, e, ' '.repeat(2 - (col % 2)));
      return;
    }
    const blockStart = v.lastIndexOf('\n', s - 1) + 1;
    let blockEnd = v.indexOf('\n', e);
    if (blockEnd === -1) blockEnd = v.length;
    if (e > s && v[e - 1] === '\n') blockEnd = e - 1;
    const block = v.slice(blockStart, blockEnd);
    const lines = block.split('\n');
    let firstDelta = 0;
    let total = 0;
    const out = lines.map((l, i) => {
      if (!shift) { if (i === 0) firstDelta = 2; total += 2; return '  ' + l; }
      const m = /^ {1,2}/.exec(l);
      const n = m ? m[0].length : 0;
      if (i === 0) firstDelta = -n;
      total -= n;
      return l.slice(n);
    });
    this._replace(blockStart, blockEnd, out.join('\n'));
    const ns = Math.max(blockStart, s + firstDelta);
    ta.setSelectionRange(ns, Math.max(ns, e + total));
  }

  _toggleComment() {
    const ta = this.ta;
    const v = ta.value;
    const s = ta.selectionStart;
    const e = ta.selectionEnd;
    const blockStart = v.lastIndexOf('\n', s - 1) + 1;
    let blockEnd = v.indexOf('\n', e);
    if (blockEnd === -1) blockEnd = v.length;
    const lines = v.slice(blockStart, blockEnd).split('\n');
    const allCommented = lines.every((l) => l.trim() === '' || /^\s*#/.test(l));
    const out = lines.map((l) => {
      if (l.trim() === '') return l;
      if (allCommented) return l.replace(/^(\s*)# ?/, '$1');
      return l.replace(/^(\s*)/, '$1# ');
    });
    this._replace(blockStart, blockEnd, out.join('\n'));
    ta.setSelectionRange(blockStart, blockStart + out.join('\n').length);
  }

  // ---- autocomplete ------------------------------------------------------------------------

  openAc(force) {
    if (!this.getSchemaIndex) return;
    const index = this.getSchemaIndex();
    if (!index) { if (this.ensureSchema) this.ensureSchema(); if (force) this._showAcMessage('Схема ще завантажується…'); return; }
    const res = computeCompletions(this.ta.value, this.ta.selectionStart, index, { force });
    if (!res) { this.closeAc(); if (force) this._showAcMessage('Немає підказок у цьому місці'); return; }
    const prevLabel = this.ac && this.ac.items[this.ac.index] ? this.ac.items[this.ac.index].label : null;
    let idx = prevLabel ? res.items.findIndex((i) => i.label === prevLabel) : 0;
    if (idx < 0) idx = 0;
    this.ac = { ...res, index: idx };
    this._renderAc();
  }

  _showAcMessage(text) {
    this.ac = null;
    this.acBox.hidden = false;
    this.acBox.innerHTML = `<div class="ac-empty">${escapeHtml(text)}</div>`;
    this._placeAc();
    clearTimeout(this._msgTimer);
    this._msgTimer = setTimeout(() => { if (!this.ac) this.acBox.hidden = true; }, 1600);
  }

  closeAc() {
    this.ac = null;
    this.acBox.hidden = true;
  }

  _moveAc(delta) {
    if (!this.ac) return;
    const n = this.ac.items.length;
    this.ac.index = Math.max(0, Math.min(n - 1, this.ac.index + delta));
    this._renderAc();
  }

  _renderAc() {
    const { items, index, from, to } = this.ac;
    const typed = this.ta.value.slice(from, to).replace(/^[@$]/, '');
    const rows = items.map((it, i) => {
      const label = it.label;
      const off = label.startsWith('@') || label.startsWith('$') ? 1 : 0;
      let labelHtml;
      if (typed && label.slice(off).toLowerCase().startsWith(typed.toLowerCase())) {
        labelHtml = escapeHtml(label.slice(0, off)) + `<b>${escapeHtml(label.slice(off, off + typed.length))}</b>` + escapeHtml(label.slice(off + typed.length));
      } else labelHtml = escapeHtml(label);
      return `<div class="ac-item${i === index ? ' sel' : ''}${it.deprecated ? ' dep' : ''}" role="option" data-i="${i}" aria-selected="${i === index}">` +
        `<span class="ac-kind k-${it.kind}">${KIND_BADGE[it.kind] || '·'}</span><span class="ac-label">${labelHtml}${it.required ? '<i class="ac-req">*</i>' : ''}</span>` +
        `<span class="ac-detail">${escapeHtml(it.detail || '')}</span></div>`;
    }).join('');
    const sel = items[index];
    const doc = sel && sel.doc ? `<div class="ac-doc">${escapeHtml(sel.doc)}</div>` : '';
    this.acBox.innerHTML = `<div class="ac-list">${rows}</div>${doc}`;
    this.acBox.hidden = false;
    this._placeAc();
    const cur = this.acBox.querySelector('.ac-item.sel');
    if (cur) cur.scrollIntoView({ block: 'nearest' });
  }

  _caretXY() {
    const ta = this.ta;
    const v = ta.value;
    const p = this.ac ? this.ac.from : ta.selectionStart;
    const ls = v.lastIndexOf('\n', p - 1) + 1;
    let line = 0;
    for (let i = 0; i < p; i++) if (v.charCodeAt(i) === 10) line++;
    const cs = getComputedStyle(ta);
    const lh = parseFloat(cs.lineHeight) || 20;
    const cw = this.measure.getBoundingClientRect().width / 10 || 7.8;
    const padL = parseFloat(cs.paddingLeft) || 0;
    const padT = parseFloat(cs.paddingTop) || 0;
    const rect = ta.getBoundingClientRect();
    return { x: rect.left + padL + (p - ls) * cw - ta.scrollLeft, y: rect.top + padT + (line + 1) * lh - ta.scrollTop, lh };
  }

  /** The popup is position: fixed (the editor clips its content), so coordinates are viewport-based. */
  _placeAc() {
    const { x, y, lh } = this._caretXY();
    const box = this.acBox;
    const bw = Math.min(box.offsetWidth || 320, window.innerWidth - 16);
    const bh = box.offsetHeight || 200;
    box.style.left = Math.max(8, Math.min(x, window.innerWidth - bw - 8)) + 'px';
    const flip = y + bh > window.innerHeight - 8 && y - lh - bh > 8;
    box.style.top = (flip ? y - lh - bh : y + 2) + 'px';
  }

  acceptAc() {
    if (!this.ac) return;
    const it = this.ac.items[this.ac.index];
    const { from, to } = this.ac;
    this.closeAc();
    if (!it) return;
    let insert = it.insert;
    // do not duplicate the colon when the user already typed "name:"
    const after = this.ta.value.slice(to, to + 2);
    if (insert.endsWith(': ') && after.startsWith(':')) insert = insert.slice(0, -2);
    this._replace(from, to, insert, insert.length);
    if (it.kind === 'field' && it.hasRequiredArgs) {
      // nudge: required arguments follow
      const pos = this.ta.selectionStart;
      const nx = this.ta.value[pos];
      if (nx !== '(') { this._replace(pos, pos, '()', 1); this.openAc(true); }
    }
  }

  destroy() {
    document.removeEventListener('selectionchange', this._selListener);
    window.removeEventListener('scroll', this._scrollListener, true);
    if (this._ro) this._ro.disconnect();
    if (this._raf) cancelAnimationFrame(this._raf);
  }
}
