// ============================================================
// TeleDisco Cinema — servidor separado (parte "streaming" da base)
// Escuta só 127.0.0.1, Basic Auth por execução, player HTML5 com Range real.
// Serve apenas vídeos DO SEU PRÓPRIO índice (canal privado "Armazenamento").
// ============================================================

import http from 'node:http';
import crypto from 'node:crypto';
import { loadIndex } from './storage.mjs';
import { listVideos, createVideoStreamHandler } from './stream.mjs';

function timingSafeEqual(a, b) {
  const ba = Buffer.from(String(a));
  const bb = Buffer.from(String(b));
  return ba.length === bb.length && crypto.timingSafeEqual(ba, bb);
}

function basicAuthOk(req, auth) {
  const header = req.headers.authorization || '';
  if (!header.startsWith('Basic ')) return false;
  const [user, pass] = Buffer.from(header.slice(6), 'base64').toString('utf8').split(':');
  return timingSafeEqual(user || '', auth.username) && timingSafeEqual(pass || '', auth.password);
}

/** Codifica cada segmento do caminho, preservando as barras (ex.: /Filmes/A B.mp4 → /Filmes/A%20B.mp4). */
function encodePath(path) {
  return String(path)
    .split('/')
    .map((segment) => encodeURIComponent(segment))
    .join('/');
}

function escapeHtml(value) {
  return String(value)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function formatBytes(bytes) {
  const units = ['B', 'KB', 'MB', 'GB'];
  let value = Number(bytes) || 0;
  let i = 0;
  while (value >= 1024 && i < units.length - 1) {
    value /= 1024;
    i += 1;
  }
  return `${value.toFixed(1).replace('.', ',')} ${units[i]}`;
}

/** Página com a lista de vídeos + player (mesma estética Obsidian Violet). */
export function renderCinemaPage(videos, { streamBase = '' } = {}) {
  const items = videos
    .map(
      (video, index) => `
      <li class="item${index === 0 ? ' active' : ''}" data-src="${escapeHtml(`${streamBase}/stream${encodePath(video.path)}`)}" data-title="${escapeHtml(video.title)}" data-size="${video.size}">
        <span class="title">${escapeHtml(video.title)}</span>
        <span class="meta">${escapeHtml(video.folder)} · ${formatBytes(video.size)}</span>
      </li>`,
    )
    .join('');

  return `<!doctype html>
<html lang="pt-BR">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>TeleDisco Cinema</title>
<style>
  :root{--bg:#0a0a10;--card:#131220;--border:#24213b;--violet:#a78bfa;--violet2:#8b5cf6;--amber:#fbbf24;--text:#f5f3ff;--muted:#9b96b8}
  *{box-sizing:border-box}
  body{margin:0;background:var(--bg);color:var(--text);font:14px/1.45 Inter,system-ui,-apple-system,Segoe UI,sans-serif}
  header{display:flex;align-items:center;gap:12px;padding:18px 24px;border-bottom:1px solid var(--border)}
  header h1{margin:0;font-size:17px}
  header .badge{margin-left:auto;background:#1e1838;border:1px solid #4c3b8f;color:var(--violet);border-radius:999px;padding:3px 10px;font-size:11px;font-weight:600}
  main{display:grid;grid-template-columns:minmax(0,1fr) 340px;min-height:calc(100dvh - 63px)}
  .player{padding:20px;display:flex;flex-direction:column;gap:12px;min-width:0}
  video{width:100%;aspect-ratio:16/9;background:#000;border-radius:12px;border:1px solid var(--border)}
  .player h2{margin:0;font-size:15px;font-weight:600;color:var(--amber)}
  .player .hint{color:var(--muted);font-size:12px}
  aside{border-left:1px solid var(--border);overflow-y:auto;padding:12px}
  ul{list-style:none;margin:0;padding:0;display:flex;flex-direction:column;gap:6px}
  .item{background:var(--card);border:1px solid var(--border);border-radius:9px;padding:10px 12px;cursor:pointer;display:flex;flex-direction:column;gap:3px}
  .item:hover{border-color:#4c3b8f}
  .item.active{border-color:var(--violet2);background:#191534}
  .item .title{font-weight:600;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
  .item .meta{color:var(--muted);font-size:11.5px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
  .empty{color:var(--muted);padding:20px;text-align:center}
  @media(max-width:860px){main{grid-template-columns:1fr}aside{border-left:0;border-top:1px solid var(--border)}}
</style>
</head>
<body>
<header>
  <span style="font-size:20px">🎬</span>
  <h1>TeleDisco <span style="color:var(--violet)">Cinema</span></h1>
  <span class="badge">SÓ A SUA BIBLIOTECA</span>
</header>
<main>
  <section class="player">
    <video id="player" controls playsinline preload="metadata"></video>
    <h2 id="now">${videos[0] ? escapeHtml(videos[0].title) : 'Nenhum vídeo no índice'}</h2>
    <p class="hint">Streaming via MTProto com HTTP Range: cada busca no player baixa só o trecho necessário do seu canal privado.
    Reproduza apenas conteúdo que você tem direito de assistir.</p>
  </section>
  <aside>
    ${videos.length === 0 ? '<p class="empty">Nenhum vídeo. Envie com <code>node scripts/put.mjs filme.mp4</code>.</p>' : `<ul>${items}</ul>`}
  </aside>
</main>
<script>
  const player = document.getElementById('player');
  const now = document.getElementById('now');
  const items = [...document.querySelectorAll('.item')];
  function play(item) {
    items.forEach((i) => i.classList.remove('active'));
    item.classList.add('active');
    now.textContent = item.dataset.title;
    player.src = item.dataset.src;
    player.play().catch(() => {});
  }
  items.forEach((item) => item.addEventListener('click', () => play(item)));
  if (items[0]) player.src = items[0].dataset.src;
</script>
</body>
</html>`;
}

/**
 * Cria o servidor Cinema (não escuta).
 * Rotas: GET / (página), GET /api/videos (JSON), GET /stream/<caminho> (Range real).
 */
export function createCinemaServer({ auth, client, channel, log = () => {} }) {
  const stream = client && channel ? createVideoStreamHandler({ client, channel, log }) : null;

  return http.createServer(async (req, res) => {
    if (req.headers.origin) {
      res.writeHead(403, { 'Content-Type': 'text/plain', Connection: 'close' });
      res.end('Forbidden');
      return;
    }
    if (!basicAuthOk(req, auth)) {
      res.writeHead(401, {
        'WWW-Authenticate': 'Basic realm="TeleDisco Cinema"',
        'Content-Type': 'text/plain',
        Connection: 'close',
      });
      res.end('Unauthorized');
      return;
    }

    const url = new URL(req.url || '/', 'http://127.0.0.1');
    const method = (req.method || 'GET').toUpperCase();
    try {
      // Origem relativa: o player fala com o mesmo host que serviu a página
      // (WebDAV em produção, ou o próprio Cinema em testes/uso direto).
      const streamBase = '';

      if (url.pathname === '/' && method === 'GET') {
        const html = renderCinemaPage(listVideos());
        res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' });
        res.end(html);
        return;
      }

      if (url.pathname === '/api/videos' && method === 'GET') {
        res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
        res.end(JSON.stringify({ videos: listVideos(), streaming: Boolean(stream) }));
        return;
      }

      let pathname = url.pathname;
      try {
        pathname = decodeURIComponent(pathname);
      } catch {
        /* pathname malformado: segue com o cru */
      }
      if (pathname.startsWith('/stream/')) {
        if (!stream) {
          res.writeHead(501, { 'Content-Type': 'text/plain; charset=utf-8' });
          res.end('Streaming indisponível: suba com conexão ao Telegram (scripts/serve.mjs).');
          return;
        }
        const videoPath = pathname.replace('/stream', '');
        const entry = (loadIndex().files || []).find((file) => file.path === videoPath);
        if (!entry) {
          res.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' });
          res.end('Vídeo não encontrado no índice.');
          return;
        }
        await stream(req, res, entry);
        return;
      }

      res.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' });
      res.end('Not found');
    } catch (error) {
      log(`erro cinema ${req.method} ${req.url}: ${error.message}`);
      if (!res.headersSent) {
        res.writeHead(500, { 'Content-Type': 'text/plain; charset=utf-8' });
        res.end(`Erro: ${error.message}`);
      } else {
        res.destroy(error);
      }
    }
  });
}

export function newCinemaAuth() {
  return { username: 'cinema', password: crypto.randomBytes(24).toString('base64url') };
}
