// Minimal static dev server with a reverse proxy for /graphql and /health.
//   node dev-server.mjs                       (PORT=8088, API=http://localhost:5080)
//   API=http://localhost:8080 PORT=3000 node dev-server.mjs
// No dependencies; serves this directory as-is (no build step).

import http from 'node:http';
import { createReadStream, statSync } from 'node:fs';
import { extname, join, normalize, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(fileURLToPath(new URL('.', import.meta.url)));
const port = Number(process.env.PORT || 8088);
const api = new URL(process.env.API || 'http://localhost:5080');

const MIME = {
  '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.mjs': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8', '.json': 'application/json; charset=utf-8', '.svg': 'image/svg+xml', '.png': 'image/png',
  '.ico': 'image/x-icon', '.txt': 'text/plain; charset=utf-8', '.map': 'application/json',
};
const HIDDEN = ['tools', 'node_modules', 'Dockerfile', 'nginx.conf', 'dev-server.mjs', 'README.md'];

// The proxy passes the request method through untouched (POST, the IETF HTTP QUERY, anything else) together with the body and headers.
function proxy(req, res) {
  const upstream = http.request({
    protocol: api.protocol, hostname: api.hostname, port: api.port || (api.protocol === 'https:' ? 443 : 80),
    method: req.method, path: req.url, headers: { ...req.headers, host: api.host },
    timeout: 300000,
  }, (up) => {
    res.writeHead(up.statusCode || 502, up.headers);
    up.pipe(res);
  });
  upstream.on('timeout', () => upstream.destroy(new Error('upstream timeout')));
  upstream.on('error', (e) => {
    if (res.headersSent) return res.end();
    res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
    res.end(`502 Bad Gateway: ${e.message} (API=${api.href})`);
  });
  req.pipe(upstream);
}

function serveStatic(req, res) {
  const url = new URL(req.url, 'http://localhost');
  let rel = decodeURIComponent(url.pathname);
  if (rel === '/') rel = '/index.html';
  const file = normalize(join(root, rel));
  const top = rel.split('/').filter(Boolean)[0];
  if (!file.startsWith(root + sep) && file !== root) { res.writeHead(403); return res.end('Forbidden'); }
  if (HIDDEN.includes(top) || top?.startsWith('.')) { res.writeHead(404); return res.end('Not found'); }
  let st;
  try { st = statSync(file); } catch { st = null; }
  if (!st || !st.isFile()) {
    // SPA fallback is not needed (hash routing), but be friendly for unknown paths without an extension
    if (!extname(rel)) { res.writeHead(302, { Location: '/' }); return res.end(); }
    res.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' });
    return res.end('Not found');
  }
  res.writeHead(200, { 'Content-Type': MIME[extname(file).toLowerCase()] || 'application/octet-stream', 'Content-Length': st.size, 'Cache-Control': 'no-store' });
  createReadStream(file).pipe(res);
}

http.createServer((req, res) => {
  if (req.url.startsWith('/graphql') || req.url.startsWith('/health')) return proxy(req, res);
  return serveStatic(req, res);
}).listen(port, () => {
  console.log(`demo frontend:  http://localhost:${port}/`);
  console.log(`proxy /graphql, /health -> ${api.href}`);
});
