// Chart model + SVG string renderer. Pure (no DOM): returns SVG markup, a tooltip table and a legend.
// Colours come from CSS variables --c1..--c8 (categorical, fixed order) so the theme decides the actual values.

import { escapeHtml, formatCompact, formatNumberLike, isNumericLike, isIdentifierName, truncate } from './format.js';

export const CHART_TYPES = [
  { id: 'bar', label: 'Стовпчики' },
  { id: 'hbar', label: 'Горизонтальні' },
  { id: 'stacked', label: 'Накопичені' },
  { id: 'line', label: 'Лінія' },
  { id: 'area', label: 'Область' },
  { id: 'pie', label: 'Кругова' },
];

export const MAX_SERIES = 8;
const MAX_CATEGORIES_BAR = 60;
const MAX_POINTS_LINE = 400;
const FONT_PX = 11;
const CHAR_PX = 6.3;

// ---------------------------------------------------------------------------------------------
// Scales

function niceNum(range, round) {
  const exp = Math.floor(Math.log10(range));
  const f = range / Math.pow(10, exp);
  let nf;
  if (round) nf = f < 1.5 ? 1 : f < 3 ? 2 : f < 7 ? 5 : 10;
  else nf = f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : 10;
  return nf * Math.pow(10, exp);
}

/** "Nice" axis ticks covering [min, max]. Returns { ticks, min, max, step }. */
export function niceTicks(min, max, count = 5) {
  if (!Number.isFinite(min) || !Number.isFinite(max)) { min = 0; max = 1; }
  if (min > max) [min, max] = [max, min];
  if (min === max) {
    if (min === 0) max = 1;
    else { const d = Math.abs(min) * 0.1; min -= d; max += d; }
  }
  const range = niceNum(max - min, false);
  const step = niceNum(range / Math.max(1, count - 1), true);
  const niceMin = Math.floor(min / step + 1e-9) * step;
  const niceMax = Math.ceil(max / step - 1e-9) * step;
  const decimals = Math.max(0, -Math.floor(Math.log10(step)) + 1);
  const ticks = [];
  const n = Math.round((niceMax - niceMin) / step);
  for (let k = 0; k <= n; k++) ticks.push(+(niceMin + k * step).toFixed(Math.min(12, decimals)));
  return { ticks, min: ticks[0], max: ticks[ticks.length - 1], step };
}

export function formatTick(v, step) {
  if (step >= 1 || v === 0) return formatCompact(v);
  const decimals = Math.min(8, Math.max(0, -Math.floor(Math.log10(step))));
  return v.toFixed(decimals);
}

// ---------------------------------------------------------------------------------------------
// Config and data

const toNumber = (v) => {
  if (v === null || v === undefined || v === '') return null;
  if (typeof v === 'number') return Number.isFinite(v) ? v : null;
  if (typeof v === 'string' && isNumericLike(v)) return Number(v);
  return null;
};

function categoryLabel(v) {
  if (v === null || v === undefined) return '∅';
  if (typeof v === 'object') return JSON.stringify(v);
  const s = String(v);
  if (/^\d{4}-\d{2}-\d{2}T00:00:00(?:\.0+)?(?:Z|[+-]00:?00)?$/.test(s)) return s.slice(0, 10);
  return s;
}

/**
 * Choose a default chart configuration for a table. `hint` is the catalog `chart` object (all fields optional).
 * Returns { type, x, y: [], xCandidates, yCandidates } or null if there is nothing to plot.
 */
export function pickChartConfig(table, hint = {}) {
  if (!table || table.kind !== 'list' || !table.rows.length || !table.columns.length) return null;
  const cols = table.columns;
  const byKey = new Map(cols.map((c) => [c.key, c]));
  const yCandidates = cols.filter((c) => c.numeric);
  const measure = yCandidates.filter((c) => !isIdentifierName(c.key));
  const dims = cols.filter((c) => !c.numeric || isIdentifierName(c.key));

  let x = hint.x && byKey.has(hint.x) ? hint.x : null;
  if (!x) {
    const text = cols.find((c) => c.date) || cols.find((c) => !c.numeric);
    const ident = cols.find((c) => c.numeric && isIdentifierName(c.key));
    x = (text || ident || cols[0]).key;
    if (cols.length === 1) x = '__index';
  }

  let y = Array.isArray(hint.y) ? hint.y.filter((k) => byKey.has(k)) : [];
  if (!y.length) {
    const pool = (measure.length ? measure : yCandidates).filter((c) => c.key !== x);
    if (pool.length) y = [pool[0].key];
    else if (yCandidates.length) y = [yCandidates[0].key];
  }
  if (!y.length) return null;

  const xCol = byKey.get(x);
  const nCat = table.rows.length;
  const maxLabel = xCol ? Math.max(...table.rows.slice(0, 60).map((r) => categoryLabel(r[x]).length)) : 4;
  let type = hint.type && hint.type !== 'none' && CHART_TYPES.some((t) => t.id === hint.type) ? hint.type : null;
  if (!type) {
    if (xCol && xCol.date && nCat >= 3) type = 'line';
    else if (nCat > 12 && maxLabel > 16 && nCat <= 40) type = 'hbar';
    else type = 'bar';
  }
  return { type, x, y, xCandidates: [{ key: '__index', label: '№ рядка' }, ...cols.map((c) => ({ key: c.key, label: c.label }))], yCandidates: yCandidates.map((c) => ({ key: c.key, label: c.label })) , dims, hinted: !!hint.type };
}

/** Build categories + series from a table. */
export function buildChartData(table, cfg) {
  const limit = cfg.type === 'line' || cfg.type === 'area' ? MAX_POINTS_LINE : MAX_CATEGORIES_BAR;
  const rows = table.rows.slice(0, limit);
  const categories = rows.map((r, i) => (cfg.x === '__index' ? String(i + 1) : categoryLabel(r[cfg.x])));
  const yKeys = cfg.y.slice(0, MAX_SERIES);
  const series = yKeys.map((key) => ({ key, name: key, values: rows.map((r) => toNumber(r[key])) }));
  const rawTotal = table.rows.length;
  return { categories, series, truncated: rawTotal > rows.length ? { shown: rows.length, total: rawTotal } : null, droppedSeries: cfg.y.length - yKeys.length };
}

// ---------------------------------------------------------------------------------------------
// SVG helpers

const f1 = (n) => (Math.round(n * 10) / 10).toString();
const color = (i) => `var(--c${(i % MAX_SERIES) + 1})`;

function roundedBar(x, y0, y1, w, r) {
  // Bar from baseline y0 to y1 (data end), rounded at the data end only.
  const up = y1 <= y0;
  const top = Math.min(y0, y1);
  const h = Math.abs(y1 - y0);
  if (h < 0.5) return `M${f1(x)},${f1(y0)}h${f1(w)}v0.5h-${f1(w)}z`;
  const rad = Math.max(0, Math.min(r, w / 2, h));
  if (up) return `M${f1(x)},${f1(top + h)}V${f1(top + rad)}a${f1(rad)},${f1(rad)} 0 0 1 ${f1(rad)},-${f1(rad)}h${f1(w - 2 * rad)}a${f1(rad)},${f1(rad)} 0 0 1 ${f1(rad)},${f1(rad)}V${f1(top + h)}z`;
  return `M${f1(x)},${f1(top)}V${f1(top + h - rad)}a${f1(rad)},${f1(rad)} 0 0 0 ${f1(rad)},${f1(rad)}h${f1(w - 2 * rad)}a${f1(rad)},${f1(rad)} 0 0 0 ${f1(rad)},-${f1(rad)}V${f1(top)}z`;
}

function roundedBarH(y, x0, x1, h, r) {
  const right = x1 >= x0;
  const left = Math.min(x0, x1);
  const w = Math.abs(x1 - x0);
  if (w < 0.5) return `M${f1(x0)},${f1(y)}h0.5v${f1(h)}h-0.5z`;
  const rad = Math.max(0, Math.min(r, h / 2, w));
  if (right) return `M${f1(left)},${f1(y)}H${f1(left + w - rad)}a${f1(rad)},${f1(rad)} 0 0 1 ${f1(rad)},${f1(rad)}v${f1(h - 2 * rad)}a${f1(rad)},${f1(rad)} 0 0 1 -${f1(rad)},${f1(rad)}H${f1(left)}z`;
  return `M${f1(left + w)},${f1(y)}H${f1(left + rad)}a${f1(rad)},${f1(rad)} 0 0 0 -${f1(rad)},${f1(rad)}v${f1(h - 2 * rad)}a${f1(rad)},${f1(rad)} 0 0 0 ${f1(rad)},${f1(rad)}H${f1(left + w)}z`;
}

function fmtValue(v) {
  if (v === null || v === undefined) return '—';
  return formatNumberLike(v, { maxFrac: 4 });
}

function tipRows(series, i) {
  return series.map((s, k) => ({ color: color(k), name: s.name, value: fmtValue(s.values[i]) }));
}

/**
 * Render the chart. Returns { svg, tips, legend, notes, empty }.
 * tips[i] = { title, rows: [{ color, name, value }] } — referenced from hit areas through data-i.
 */
export function renderChart(data, cfg, { width = 720, height = 360 } = {}) {
  const { categories, series } = data;
  const notes = [];
  if (data.truncated) notes.push(`показано перші ${data.truncated.shown} з ${data.truncated.total} рядків`);
  if (data.droppedSeries > 0) notes.push(`показано ${MAX_SERIES} з ${MAX_SERIES + data.droppedSeries} серій`);
  const hasData = series.some((s) => s.values.some((v) => v !== null));
  if (!categories.length || !series.length || !hasData) return { svg: '', tips: [], legend: [], notes, empty: true };
  if (cfg.type === 'pie') return renderPie(data, cfg, width, notes);
  if (cfg.type === 'hbar') return renderHBar(data, cfg, width, notes);
  return renderVertical(data, cfg, width, height, notes);
}

function valueRange(series, stacked, includeZero) {
  let min = Infinity;
  let max = -Infinity;
  const n = Math.max(...series.map((s) => s.values.length));
  if (stacked) {
    for (let i = 0; i < n; i++) {
      let pos = 0;
      let neg = 0;
      for (const s of series) { const v = s.values[i]; if (v === null || v === undefined) continue; if (v >= 0) pos += v; else neg += v; }
      max = Math.max(max, pos);
      min = Math.min(min, neg);
    }
  } else {
    for (const s of series) for (const v of s.values) { if (v === null || v === undefined) continue; if (v < min) min = v; if (v > max) max = v; }
  }
  if (!Number.isFinite(min)) { min = 0; max = 1; }
  if (includeZero) { min = Math.min(min, 0); max = Math.max(max, 0); }
  return { min, max };
}

function renderVertical(data, cfg, width, height, notes) {
  const { categories, series } = data;
  const n = categories.length;
  const isLine = cfg.type === 'line' || cfg.type === 'area';
  const stacked = cfg.type === 'stacked';
  let { min, max } = valueRange(series, stacked, true);
  if (isLine && min > 0 && (max - min) < 0.4 * max) min = Math.max(0, min - (max - min) * 0.6);
  const scale = niceTicks(min, max, Math.max(3, Math.round(height / 70)));
  const yLabels = scale.ticks.map((t) => formatTick(t, scale.step));
  const left = Math.min(110, Math.max(...yLabels.map((s) => s.length)) * CHAR_PX + 22) + 14;
  const right = 14;
  const top = 12;
  const plotW = Math.max(60, width - left - right);

  // category labels: rotate when they do not fit
  const maxLabelChars = Math.min(18, Math.max(...categories.map((c) => c.length)));
  const slot = plotW / n;
  const rotate = maxLabelChars * CHAR_PX > slot - 4;
  const labelStep = rotate ? Math.max(1, Math.ceil(14 / slot)) : Math.max(1, Math.ceil((maxLabelChars * CHAR_PX + 6) / slot));
  const bottom = (rotate ? Math.min(100, maxLabelChars * CHAR_PX * 0.64 + 22) : 26) + 18;
  const plotH = Math.max(80, height - top - bottom);

  const y = (v) => top + plotH - ((v - scale.min) / (scale.max - scale.min)) * plotH;
  const xCenter = (i) => left + slot * i + slot / 2;
  const xLine = (i) => (n === 1 ? left + plotW / 2 : left + 8 + (i / (n - 1)) * (plotW - 16));
  const baseY = y(Math.max(scale.min, Math.min(0, scale.max)));

  const parts = [];
  // grid + y axis
  scale.ticks.forEach((t, k) => {
    const yy = y(t);
    parts.push(`<line class="ax-grid${t === 0 ? ' ax-zero' : ''}" x1="${f1(left)}" x2="${f1(left + plotW)}" y1="${f1(yy)}" y2="${f1(yy)}"/>`);
    parts.push(`<text class="ax-label" x="${f1(left - 6)}" y="${f1(yy + 3.5)}" text-anchor="end">${escapeHtml(yLabels[k])}</text>`);
  });
  // category labels
  categories.forEach((c, i) => {
    if (i % labelStep !== 0) return;
    const cx = isLine ? xLine(i) : xCenter(i);
    const txt = escapeHtml(truncate(c, 18));
    if (rotate) parts.push(`<text class="ax-label" transform="translate(${f1(cx + 3)},${f1(top + plotH + 10)}) rotate(-40)" text-anchor="end">${txt}<title>${escapeHtml(c)}</title></text>`);
    else parts.push(`<text class="ax-label" x="${f1(cx)}" y="${f1(top + plotH + 16)}" text-anchor="middle">${txt}<title>${escapeHtml(c)}</title></text>`);
  });
  // axis titles
  if (cfg.x && cfg.x !== '__index') parts.push(`<text class="ax-title" x="${f1(left + plotW / 2)}" y="${f1(height - 4)}" text-anchor="middle">${escapeHtml(cfg.x)}</text>`);
  parts.push(`<text class="ax-title" transform="translate(11,${f1(top + plotH / 2)}) rotate(-90)" text-anchor="middle">${escapeHtml(truncate(series.length === 1 ? series[0].name : 'значення', 40))}</text>`);

  const tips = categories.map((c, i) => ({ title: c, rows: tipRows(series, i) }));

  if (isLine) {
    series.forEach((s, k) => {
      const pts = [];
      let seg = [];
      s.values.forEach((v, i) => {
        if (v === null || v === undefined) { if (seg.length) pts.push(seg); seg = []; return; }
        seg.push([xLine(i), y(v)]);
      });
      if (seg.length) pts.push(seg);
      for (const sg of pts) {
        const d = sg.map((p, i) => `${i ? 'L' : 'M'}${f1(p[0])},${f1(p[1])}`).join('');
        if (cfg.type === 'area' && series.length === 1 && sg.length > 1) {
          parts.push(`<path class="area" style="fill:${color(k)}" d="${d}L${f1(sg[sg.length - 1][0])},${f1(baseY)}L${f1(sg[0][0])},${f1(baseY)}z"/>`);
        }
        parts.push(`<path class="line" style="stroke:${color(k)}" d="${d}"/>`);
      }
      if (n <= 40) {
        s.values.forEach((v, i) => {
          if (v === null || v === undefined) return;
          parts.push(`<circle class="dot" data-g="${i}" style="fill:${color(k)}" cx="${f1(xLine(i))}" cy="${f1(y(v))}" r="3.5"/>`);
        });
      }
    });
    // crosshair + hit columns
    const colW = n === 1 ? plotW : plotW / (n - 1);
    categories.forEach((c, i) => {
      const cx = xLine(i);
      parts.push(`<line class="xhair" data-g="${i}" x1="${f1(cx)}" x2="${f1(cx)}" y1="${f1(top)}" y2="${f1(top + plotH)}"/>`);
      parts.push(`<rect class="hit" data-i="${i}" x="${f1(cx - colW / 2)}" y="${f1(top)}" width="${f1(colW)}" height="${f1(plotH)}"/>`);
    });
  } else {
    const groupW = Math.min(slot * 0.78, stacked ? 64 : series.length === 1 ? 44 : 22 * series.length + 6);
    const barW = stacked ? Math.max(2, groupW) : Math.max(2, groupW / series.length - 2);
    categories.forEach((c, i) => {
      const gx = left + slot * i + (slot - groupW) / 2;
      if (stacked) {
        let pos = 0;
        let neg = 0;
        series.forEach((s, k) => {
          const v = s.values[i];
          if (v === null || v === undefined || v === 0) return;
          const from = v >= 0 ? pos : neg;
          const to = from + v;
          if (v >= 0) pos = to; else neg = to;
          const y0 = y(from);
          const y1 = y(to);
          parts.push(`<rect class="bar stk" data-g="${i}" style="fill:${color(k)}" x="${f1(gx)}" y="${f1(Math.min(y0, y1))}" width="${f1(barW)}" height="${f1(Math.max(0.5, Math.abs(y1 - y0)))}"/>`);
        });
      } else {
        series.forEach((s, k) => {
          const v = s.values[i];
          if (v === null || v === undefined) return;
          const bx = gx + k * (groupW / series.length) + 1;
          parts.push(`<path class="bar" data-g="${i}" style="fill:${color(k)}" d="${roundedBar(bx, baseY, y(v), barW, 4)}"/>`);
        });
      }
      parts.push(`<rect class="hit" data-i="${i}" x="${f1(left + slot * i)}" y="${f1(top)}" width="${f1(slot)}" height="${f1(plotH)}"/>`);
    });
  }
  const svg = `<svg class="chart-svg" xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${f1(width)} ${f1(height)}" width="${f1(width)}" height="${f1(height)}" role="img" aria-label="Графік">${parts.join('')}</svg>`;
  return { svg, tips, legend: series.length > 1 ? series.map((s, k) => ({ color: color(k), label: s.name })) : [], notes, empty: false };
}

function renderHBar(data, cfg, width, notes) {
  const { categories, series } = data;
  const n = categories.length;
  const slotH = series.length > 1 ? 14 * series.length + 10 : 28;
  const top = 8;
  const bottom = 40;
  const height = Math.max(160, n * slotH + top + bottom);
  const maxLabel = Math.min(26, Math.max(...categories.map((c) => c.length)));
  const left = Math.min(210, maxLabel * CHAR_PX + 16);
  const right = 56;
  const plotW = Math.max(60, width - left - right);
  const plotH = n * slotH;
  let { min, max } = valueRange(series, false, true);
  const scale = niceTicks(min, max, Math.max(3, Math.round(plotW / 90)));
  const x = (v) => left + ((v - scale.min) / (scale.max - scale.min)) * plotW;
  const baseX = x(Math.max(scale.min, Math.min(0, scale.max)));
  const parts = [];
  scale.ticks.forEach((t) => {
    const xx = x(t);
    parts.push(`<line class="ax-grid${t === 0 ? ' ax-zero' : ''}" x1="${f1(xx)}" x2="${f1(xx)}" y1="${f1(top)}" y2="${f1(top + plotH)}"/>`);
    parts.push(`<text class="ax-label" x="${f1(xx)}" y="${f1(top + plotH + 15)}" text-anchor="middle">${escapeHtml(formatTick(t, scale.step))}</text>`);
  });
  const barH = series.length > 1 ? 12 : 18;
  const showValues = series.length === 1 && n <= 40;
  categories.forEach((c, i) => {
    const cy = top + i * slotH;
    parts.push(`<text class="ax-label" x="${f1(left - 8)}" y="${f1(cy + slotH / 2 + 3.5)}" text-anchor="end">${escapeHtml(truncate(c, 26))}<title>${escapeHtml(c)}</title></text>`);
    series.forEach((s, k) => {
      const v = s.values[i];
      if (v === null || v === undefined) return;
      const by = cy + (slotH - barH * series.length - (series.length - 1) * 2) / 2 + k * (barH + 2);
      parts.push(`<path class="bar" data-g="${i}" style="fill:${color(k)}" d="${roundedBarH(by, baseX, x(v), barH, 4)}"/>`);
      if (showValues) parts.push(`<text class="val-label" x="${f1(v >= 0 ? x(v) + 5 : x(v) - 5)}" y="${f1(by + barH / 2 + 3.5)}" text-anchor="${v >= 0 ? 'start' : 'end'}">${escapeHtml(formatCompact(v))}</text>`);
    });
    parts.push(`<rect class="hit" data-i="${i}" x="${f1(left)}" y="${f1(cy)}" width="${f1(plotW)}" height="${f1(slotH)}"/>`);
  });
  if (series.length === 1) parts.push(`<text class="ax-title" x="${f1(left + plotW / 2)}" y="${f1(height - 4)}" text-anchor="middle">${escapeHtml(truncate(series[0].name, 50))}</text>`);
  const tips = categories.map((c, i) => ({ title: c, rows: tipRows(series, i) }));
  const svg = `<svg class="chart-svg" xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${f1(width)} ${f1(height)}" width="${f1(width)}" height="${f1(height)}" role="img" aria-label="Графік">${parts.join('')}</svg>`;
  return { svg, tips, legend: series.length > 1 ? series.map((s, k) => ({ color: color(k), label: s.name })) : [], notes, empty: false };
}

function renderPie(data, cfg, width, notes) {
  const s = data.series[0];
  let items = data.categories.map((c, i) => ({ label: c, value: s.values[i] })).filter((it) => it.value !== null && it.value > 0);
  if (!items.length) return { svg: '', tips: [], legend: [], notes: notes.concat(['кругова діаграма потребує додатних значень']), empty: true };
  items.sort((a, b) => b.value - a.value);
  if (items.length > MAX_SERIES) {
    const rest = items.slice(MAX_SERIES - 1);
    items = items.slice(0, MAX_SERIES - 1);
    items.push({ label: `Інше (${rest.length})`, value: rest.reduce((a, b) => a + b.value, 0), other: true });
  }
  const total = items.reduce((a, b) => a + b.value, 0);
  const size = Math.min(width, 320);
  const cx = size / 2;
  const cy = size / 2;
  const R = size / 2 - 6;
  const r0 = R * 0.58;
  let ang = -Math.PI / 2;
  const parts = [];
  const tips = [];
  const legend = [];
  items.forEach((it, i) => {
    const frac = it.value / total;
    const a0 = ang;
    const a1 = ang + frac * Math.PI * 2;
    ang = a1;
    const col = it.other ? 'var(--c-other)' : color(i);
    const large = a1 - a0 > Math.PI ? 1 : 0;
    const p = (r, a) => `${f1(cx + r * Math.cos(a))},${f1(cy + r * Math.sin(a))}`;
    let d;
    if (frac > 0.9999) d = `M${p(R, 0)}A${f1(R)},${f1(R)} 0 1 1 ${p(R, Math.PI)}A${f1(R)},${f1(R)} 0 1 1 ${p(R, 0)}M${p(r0, 0)}A${f1(r0)},${f1(r0)} 0 1 0 ${p(r0, Math.PI)}A${f1(r0)},${f1(r0)} 0 1 0 ${p(r0, 0)}z`;
    else d = `M${p(R, a0)}A${f1(R)},${f1(R)} 0 ${large} 1 ${p(R, a1)}L${p(r0, a1)}A${f1(r0)},${f1(r0)} 0 ${large} 0 ${p(r0, a0)}z`;
    parts.push(`<path class="slice" data-i="${i}" data-g="${i}" style="fill:${col}" fill-rule="evenodd" d="${d}"/>`);
    const pct = (frac * 100).toFixed(frac < 0.1 ? 1 : 0) + '%';
    tips.push({ title: it.label, rows: [{ color: col, name: s.name, value: fmtValue(it.value) + ' (' + pct + ')' }] });
    legend.push({ color: col, label: it.label, value: `${formatCompact(it.value)} · ${pct}` });
    if (frac >= 0.06) {
      const am = (a0 + a1) / 2;
      parts.push(`<text class="pie-label" x="${f1(cx + ((R + r0) / 2) * Math.cos(am))}" y="${f1(cy + ((R + r0) / 2) * Math.sin(am) + 3.5)}" text-anchor="middle">${pct}</text>`);
    }
  });
  parts.push(`<text class="pie-total" x="${f1(cx)}" y="${f1(cy - 2)}" text-anchor="middle">${escapeHtml(formatCompact(total))}</text>`);
  parts.push(`<text class="ax-label" x="${f1(cx)}" y="${f1(cy + 14)}" text-anchor="middle">${escapeHtml(truncate(s.name, 22))}</text>`);
  const svg = `<svg class="chart-svg pie" xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${size} ${size}" width="${size}" height="${size}" role="img" aria-label="Кругова діаграма">${parts.join('')}</svg>`;
  return { svg, tips, legend, notes, empty: false, pie: true };
}

