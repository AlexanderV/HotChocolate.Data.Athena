// Chart tab: configuration controls + SVG chart (from chart.js) + legend + tooltip.

import { h, icon, observeWidth } from './dom.js';
import { CHART_TYPES, MAX_SERIES, buildChartData, pickChartConfig, renderChart } from './chart.js';
import { pickChartTable } from './tablemodel.js';
import { escapeHtml } from './format.js';

export function renderChartPanel(container, tables, hint = {}) {
  container.textContent = '';
  const listTables = tables.filter((t) => t.kind === 'list' && t.rows.length > 0);
  if (!listTables.length) {
    container.appendChild(h('div', { class: 'empty-state' }, icon('chart', 28), h('p', { text: 'Немає табличних даних для графіка.' }), h('p', { class: 'dim', text: 'Потрібен список рядків із числовим стовпцем.' })));
    return () => {};
  }
  let table = pickChartTable(listTables, hint.source) || listTables[0];
  let cfg = pickChartConfig(table, hint);

  const controls = h('div', { class: 'chart-controls' });
  const legendEl = h('div', { class: 'chart-legend' });
  const notesEl = h('div', { class: 'chart-notes dim' });
  const plot = h('div', { class: 'chart-plot' });
  const tip = h('div', { class: 'chart-tip', hidden: true, role: 'tooltip' });
  const wrap = h('div', { class: 'chart-wrap' }, plot, tip);
  container.append(controls, legendEl, wrap, notesEl);

  let lastTips = [];
  let width = 0;
  let hot = null;

  const draw = () => {
    plot.textContent = '';
    legendEl.textContent = '';
    notesEl.textContent = '';
    if (!cfg) {
      plot.appendChild(h('div', { class: 'empty-state' }, icon('chart', 28), h('p', { text: 'У цій таблиці немає числових стовпців для осі Y.' }), h('p', { class: 'dim', text: 'Оберіть іншу таблицю або стовпці вище.' })));
      return;
    }
    if (!width) return;
    const data = buildChartData(table, cfg);
    const out = renderChart(data, cfg, { width: Math.max(280, Math.floor(width)), height: 360 });
    if (out.empty) {
      plot.appendChild(h('div', { class: 'empty-state' }, h('p', { text: 'Немає значень для побудови.' }), out.notes.length ? h('p', { class: 'dim', text: out.notes.join('; ') }) : null));
      return;
    }
    plot.innerHTML = out.svg;
    lastTips = out.tips;
    if (out.legend.length) {
      for (const l of out.legend) {
        legendEl.appendChild(h('span', { class: 'legend-item' }, h('span', { class: 'swatch', style: { background: l.color } }), h('span', { class: 'legend-label', text: l.label }), l.value ? h('span', { class: 'legend-value', text: l.value }) : null));
      }
    }
    if (out.notes.length) notesEl.textContent = out.notes.join(' · ');
  };

  const buildControls = () => {
    controls.textContent = '';
    if (!cfg) { if (listTables.length > 1) controls.appendChild(tableSelect()); return; }
    if (listTables.length > 1) controls.appendChild(tableSelect());
    const typeSel = h('select', { class: 'sel', 'aria-label': 'Тип графіка', onchange: () => { cfg = { ...cfg, type: typeSel.value }; draw(); } },
      CHART_TYPES.map((t) => h('option', { value: t.id, text: t.label, selected: t.id === cfg.type })));
    const xSel = h('select', { class: 'sel', 'aria-label': 'Вісь X', onchange: () => { cfg = { ...cfg, x: xSel.value }; draw(); } },
      cfg.xCandidates.map((c) => h('option', { value: c.key, text: c.label, selected: c.key === cfg.x })));
    controls.append(
      h('label', { class: 'ctl' }, h('span', { text: 'Тип' }), typeSel),
      h('label', { class: 'ctl' }, h('span', { text: 'Вісь X' }), xSel),
    );
    const ys = h('div', { class: 'ctl ctl-y', role: 'group', 'aria-label': 'Серії (вісь Y)' }, h('span', { text: 'Значення' }));
    for (const c of cfg.yCandidates) {
      const id = 'y-' + Math.random().toString(36).slice(2, 8);
      const cb = h('input', { type: 'checkbox', id, checked: cfg.y.includes(c.key), onchange: () => {
        const set = new Set(cfg.y);
        if (cb.checked) set.add(c.key); else set.delete(c.key);
        // keep the table's column order
        cfg = { ...cfg, y: cfg.yCandidates.map((x) => x.key).filter((k) => set.has(k)) };
        if (!cfg.y.length) { cfg = { ...cfg, y: [c.key] }; cb.checked = true; }
        if (cfg.y.length > MAX_SERIES) { cfg.y = cfg.y.slice(0, MAX_SERIES); buildControls(); }
        draw();
      } });
      ys.appendChild(h('label', { class: 'check', for: id }, cb, h('span', { text: c.label })));
    }
    controls.appendChild(ys);
    controls.appendChild(h('button', { type: 'button', class: 'btn btn-sm btn-ghost', title: 'Скинути до автоматичного вибору', onclick: () => { cfg = pickChartConfig(table, {}); buildControls(); draw(); } }, icon('reset', 14), h('span', { class: 'btn-label', text: 'Авто' })));
  };

  const tableSelect = () => {
    const sel = h('select', { class: 'sel', 'aria-label': 'Таблиця', onchange: () => {
      table = listTables.find((t) => t.name === sel.value) || table;
      cfg = pickChartConfig(table, table.name === hint.source ? hint : {});
      buildControls();
      draw();
    } }, listTables.map((t) => h('option', { value: t.name, text: t.name, selected: t === table })));
    return h('label', { class: 'ctl' }, h('span', { text: 'Таблиця' }), sel);
  };

  // Tooltip / hover via event delegation
  const setHot = (i) => {
    if (hot === i) return;
    for (const el of plot.querySelectorAll('.hot')) el.classList.remove('hot');
    hot = i;
    if (i !== null) for (const el of plot.querySelectorAll(`[data-g="${i}"]`)) el.classList.add('hot');
  };
  wrap.addEventListener('mousemove', (e) => {
    const target = e.target.closest ? e.target.closest('[data-i]') : null;
    if (!target) { tip.hidden = true; setHot(null); return; }
    const i = Number(target.dataset.i);
    const t = lastTips[i];
    if (!t) { tip.hidden = true; return; }
    tip.innerHTML = `<div class="tip-title">${escapeHtml(t.title)}</div>` + t.rows.map((r) => `<div class="tip-row"><span class="swatch" style="background:${r.color}"></span><span class="tip-name">${escapeHtml(r.name)}</span><b>${escapeHtml(r.value)}</b></div>`).join('');
    tip.hidden = false;
    setHot(i);
    const box = wrap.getBoundingClientRect();
    let x = e.clientX - box.left + 14;
    let y = e.clientY - box.top + 14;
    const tw = tip.offsetWidth;
    const th = tip.offsetHeight;
    if (x + tw > box.width - 4) x = Math.max(4, e.clientX - box.left - tw - 14);
    if (y + th > box.height - 4) y = Math.max(4, e.clientY - box.top - th - 14);
    tip.style.left = x + 'px';
    tip.style.top = y + 'px';
  });
  wrap.addEventListener('mouseleave', () => { tip.hidden = true; setHot(null); });

  buildControls();
  const stop = observeWidth(wrap, (w) => { width = w; draw(); });
  return stop;
}
