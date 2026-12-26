// markdown-lite: paragraphs, headings, **bold**, *italic*, `code`, links, "- " and "1. " lists (nested by indentation),
// "> " note blocks, fenced code blocks, horizontal rules. Returns an HTML string. Pure and tolerant: never throws.

import { escapeHtml } from './format.js';
import { highlight as highlightGql } from './gql.js';
import { highlightSql } from './sqlhl.js';

function safeUrl(url) {
  const u = url.trim();
  if (/^(https?:\/\/|#\/|\/|mailto:)/i.test(u)) return u;
  return null;
}

/** Inline formatting of an already-trimmed text. */
export function renderInline(text) {
  const codes = [];
  // 1. pull out code spans so nothing inside them is touched
  let s = String(text).replace(/(`+)([\s\S]*?[^`])\1(?!`)/g, (_, _ticks, body) => {
    codes.push(body.trim());
    return `\u0000${codes.length - 1}\u0000`;
  });
  s = escapeHtml(s);
  // 2. links [text](url)
  s = s.replace(/\[([^\]\n]+)\]\(([^)\s]+)\)/g, (m, label, url) => {
    const u = safeUrl(url.replace(/&amp;/g, '&'));
    if (!u) return m;
    const external = /^https?:/i.test(u);
    return `<a href="${escapeHtml(u)}"${external ? ' target="_blank" rel="noopener noreferrer"' : ''}>${label}</a>`;
  });
  // 3. bold / italic (underscore italics only at word boundaries so snake_case stays intact)
  s = s.replace(/\*\*([^\s*](?:[^*]*[^\s*])?)\*\*/g, '<strong>$1</strong>');
  s = s.replace(/(^|[\s(>«"])\*([^\s*](?:[^*]*[^\s*])?)\*(?=$|[\s).,;:!?<»"])/g, '$1<em>$2</em>');
  s = s.replace(/(^|[\s(>«"])_([^\s_](?:[^_]*[^\s_])?)_(?=$|[\s).,;:!?<»"])/g, '$1<em>$2</em>');
  // 4. restore code spans
  s = s.replace(/\u0000(\d+)\u0000/g, (_, i) => `<code>${escapeHtml(codes[Number(i)])}</code>`);
  return s;
}

function renderFence(lang, lines) {
  const code = lines.join('\n');
  const l = (lang || '').toLowerCase();
  let inner;
  if (l === 'graphql' || l === 'gql') inner = highlightGql(code);
  else if (l === 'sql') inner = highlightSql(code);
  else if (l === 'json') inner = escapeHtml(code).replace(/(&quot;[^&\n]*?&quot;)(\s*:)/g, '<span class="tk-arg">$1</span>$2');
  else inner = escapeHtml(code);
  return `<pre class="md-code" data-lang="${escapeHtml(l)}"><code>${inner}</code></pre>`;
}

const RE_FENCE = /^\s*```\s*([A-Za-z0-9_+-]*)\s*$/;
const RE_UL = /^(\s*)[-*•]\s+(.*)$/;
const RE_OL = /^(\s*)(\d+)[.)]\s+(.*)$/;
const RE_QUOTE = /^\s*>\s?(.*)$/;
const RE_HEAD = /^\s{0,3}(#{1,4})\s+(.*?)\s*#*\s*$/;
const RE_HR = /^\s*([-*_])(\s*\1){2,}\s*$/;

export function renderMarkdown(src) {
  try {
    return renderBlocks(String(src ?? '').replace(/\r\n?/g, '\n').split('\n'));
  } catch (e) {
    return `<p>${escapeHtml(String(src ?? ''))}</p>`;
  }
}

function renderBlocks(lines) {
  const out = [];
  let i = 0;
  const n = lines.length;
  while (i < n) {
    const line = lines[i];
    if (line.trim() === '') { i++; continue; }

    const fence = RE_FENCE.exec(line);
    if (fence) {
      const body = [];
      i++;
      while (i < n && !/^\s*```\s*$/.test(lines[i])) { body.push(lines[i]); i++; }
      i++; // closing fence (or end of text)
      out.push(renderFence(fence[1], dedent(body)));
      continue;
    }

    const head = RE_HEAD.exec(line);
    if (head) {
      const level = Math.min(6, head[1].length + 2); // # -> h3 (the page already has h1/h2)
      out.push(`<h${level}>${renderInline(head[2])}</h${level}>`);
      i++;
      continue;
    }

    if (RE_HR.test(line) && !RE_UL.test(line)) { out.push('<hr>'); i++; continue; }

    if (RE_QUOTE.test(line)) {
      const body = [];
      while (i < n && RE_QUOTE.test(lines[i])) { body.push(RE_QUOTE.exec(lines[i])[1]); i++; }
      out.push(`<blockquote class="md-note">${renderBlocks(body)}</blockquote>`);
      continue;
    }

    if (RE_UL.test(line) || RE_OL.test(line)) {
      const res = renderList(lines, i);
      out.push(res.html);
      i = res.next;
      continue;
    }

    // paragraph: consecutive non-blank lines that do not start another block
    const para = [line.trim()];
    i++;
    while (i < n && lines[i].trim() !== '' && !RE_FENCE.test(lines[i]) && !RE_UL.test(lines[i]) && !RE_OL.test(lines[i]) && !RE_QUOTE.test(lines[i]) && !RE_HEAD.test(lines[i])) {
      para.push(lines[i].trim());
      i++;
    }
    out.push(`<p>${renderInline(para.join(' '))}</p>`);
  }
  return out.join('\n');
}

function dedent(lines) {
  let min = Infinity;
  for (const l of lines) {
    if (l.trim() === '') continue;
    const m = /^\s*/.exec(l)[0].length;
    if (m < min) min = m;
  }
  if (!Number.isFinite(min) || min === 0) return lines;
  return lines.map((l) => l.slice(Math.min(min, /^\s*/.exec(l)[0].length)));
}

function listMarker(line) {
  let m = RE_UL.exec(line);
  if (m) return { indent: m[1].replace(/\t/g, '  ').length, ordered: false, text: m[2] };
  m = RE_OL.exec(line);
  if (m) return { indent: m[1].replace(/\t/g, '  ').length, ordered: true, text: m[3], num: Number(m[2]) };
  return null;
}

/** Render a (possibly nested) list that starts at lines[start]. */
function renderList(lines, start) {
  const first = listMarker(lines[start]);
  const baseIndent = first.indent;
  const ordered = first.ordered;
  const items = [];
  let i = start;
  const n = lines.length;
  while (i < n) {
    const line = lines[i];
    if (line.trim() === '') {
      // a blank line ends the list unless the next non-blank line continues it
      let j = i + 1;
      while (j < n && lines[j].trim() === '') j++;
      const nxt = j < n ? listMarker(lines[j]) : null;
      if (nxt && nxt.indent >= baseIndent && (nxt.indent > baseIndent || nxt.ordered === ordered)) { i = j; continue; }
      break;
    }
    const mk = listMarker(line);
    if (mk && mk.indent === baseIndent && mk.ordered === ordered) {
      items.push({ text: [mk.text.trim()], children: [] });
      i++;
      continue;
    }
    if (mk && mk.indent > baseIndent && items.length) {
      const res = renderList(lines, i);
      items[items.length - 1].children.push(res.html);
      i = res.next;
      continue;
    }
    if (mk && mk.indent < baseIndent) break;
    if (mk && mk.indent === baseIndent && mk.ordered !== ordered) break;
    // continuation line of the current item
    if (items.length && !RE_FENCE.test(line) && !RE_QUOTE.test(line) && !RE_HEAD.test(line)) {
      items[items.length - 1].text.push(line.trim());
      i++;
      continue;
    }
    break;
  }
  const tag = ordered ? 'ol' : 'ul';
  const startAttr = ordered && first.num && first.num !== 1 ? ` start="${first.num}"` : '';
  const html = `<${tag}${startAttr}>` + items.map((it) => `<li>${renderInline(it.text.join(' '))}${it.children.join('')}</li>`).join('') + `</${tag}>`;
  return { html, next: i };
}
