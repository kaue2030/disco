// ============================================================
// WebDAV mínimo (PROPFIND/GET/HEAD/PUT/DELETE) sobre 127.0.0.1
// Equivale a TeleDisco.Core/WebDav/WebDavServer + WebDavMiddleware.
// Basic Auth com token aleatório por execução, comparado em tempo constante.
// ============================================================

import http from 'node:http';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { paths, readJSON, writeJSON } from './paths.mjs';
import { loadIndex, saveIndex, ensureStorageChannel, publishIndexSnapshot } from './storage.mjs';
import { createCinemaServer, newCinemaAuth } from './cinema.mjs';
import { createVideoStreamHandler, listVideos } from './stream.mjs';

const XML = '<?xml version="1.0" encoding="utf-8"?>';

function timingSafeEqual(a, b) {
  const ba = Buffer.from(String(a));
  const bb = Buffer.from(String(b));
  if (ba.length !== bb.length) return false;
  return crypto.timingSafeEqual(ba, bb);
}

/** XML-escaping para caminhos e HREFs. */
export function escapeXml(value) {
  return String(value)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&apos;');
}

export function encodeHref(pathname) {
  return pathname
    .split('/')
    .map((segment) => encodeURIComponent(segment))
    .join('/');
}

function normalizePathname(raw) {
  const withoutQuery = String(raw || '/').split('?')[0];
  const decoded = decodeURIComponent(withoutQuery);
  let clean = decoded.replace(/\/+/g, '/');
  if (!clean.startsWith('/')) clean = `/${clean}`;
  if (clean.length > 1) clean = clean.replace(/\/+$/, '');
  return clean || '/';
}

function parentOf(p) {
  if (p === '/') return null;
  const idx = p.lastIndexOf('/');
  return idx <= 0 ? '/' : p.slice(0, idx);
}

function nameOf(p) {
  if (p === '/') return '/';
  return p.slice(p.lastIndexOf('/') + 1);
}

/**
 * Conteúdo direto de uma pasta a partir dos caminhos planos do índice.
 * Pastas são entradas com path e sem tamanho (size=0) ou pastas implícitas
 * (prefixo comum de outros caminhos) — iguais no WebDAV.
 */
export function childrenOf(index, folderPath) {
  const prefix = folderPath === '/' ? '/' : `${folderPath}/`;
  const map = new Map();

  for (const entry of index.files || []) {
    const entryPath = String(entry.path || '');
    if (!entryPath.startsWith(prefix) || entryPath === folderPath) continue;

    const rest = entryPath.slice(prefix.length);
    if (!rest) continue;
    const segments = rest.split('/');
    const head = segments[0];

    if (segments.length === 1) {
      const isFolder = entry.type === 'folder' || (!entry.size && !entry.messageId);
      map.set(head, {
        name: head,
        path: entryPath,
        isFolder,
        size: isFolder ? 0 : Number(entry.size) || 0,
        mtime: entry.uploadedAt || Date.now(),
      });
    } else if (!map.has(head)) {
      map.set(head, {
        name: head,
        path: `${prefix}${head}`,
        isFolder: true,
        size: 0,
        mtime: entry.uploadedAt || Date.now(),
      });
    }
  }

  // Uma pasta explícita (size=0) prevalece sobre a versão implícita criada antes.
  for (const entry of index.files || []) {
    const entryPath = String(entry.path || '');
    if (!entryPath.startsWith(prefix) || entryPath === folderPath) continue;
    const rest = entryPath.slice(prefix.length);
    if (rest.includes('/')) continue;
    const isFolder = entry.type === 'folder' || (!entry.size && !entry.messageId);
    if (isFolder && map.has(rest)) {
      map.set(rest, { ...map.get(rest), isFolder: true, size: 0, mtime: entry.uploadedAt || map.get(rest).mtime });
    }
  }

  return [...map.values()].sort((a, b) => (a.isFolder === b.isFolder ? a.name.localeCompare(b.name) : a.isFolder ? -1 : 1));
}

function findFile(index, p) {
  const entry = (index.files || []).find((item) => item.path === p);
  if (!entry) return null;
  const isFolder = entry.type === 'folder' || (!entry.size && !entry.messageId);
  return isFolder ? null : entry;
}

function propResponse({ href, isFolder, size, mtime }) {
  const mtimeUtc = new Date(mtime || Date.now()).toUTCString();
  const sizeBlock = isFolder ? '' : `<D:getcontentlength>${size}</D:getcontentlength>`;
  return (
    `<D:response><D:href>${escapeXml(encodeHref(href))}</D:href><D:propstat><D:prop>` +
    `<D:displayname>${escapeXml(nameOf(href))}</D:displayname>` +
    (isFolder
      ? '<D:resourcetype><D:collection/></D:resourcetype>'
      : '<D:resourcetype/>') +
    `<D:getlastmodified>${mtimeUtc}</D:getlastmodified>${sizeBlock}` +
    `</D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>`
  );
}

function send(res, status, body = '', headers = {}) {
  res.writeHead(status, { 'Content-Type': 'text/plain; charset=utf-8', 'Cache-Control': 'no-store', ...headers });
  res.end(body);
}

function unauthorized(res) {
  send(res, 401, 'Unauthorized', { 'WWW-Authenticate': 'Basic realm="TeleDisco"' });
}

/**
 * Cria o servidor WebDAV (não escuta). Retorna { server, auth } para testes e CLI.
 * @param {object} options
 * @param {{ username: string, password: string }} options.auth  credenciais Basic Auth desta execução
 * @param {object}  [options.client]   gramJS conectado (para upload/download reais)
 * @param {object}  [options.channel]  entidade do canal privado
 */
export function createWebDavServer({ auth, client = null, channel = null, log = () => {}, cinemaUrl = null }) {
  const options = { cinemaUrl };
  // O streaming também é servido pelo próprio WebDAV (/__cinema/stream/...).
  // Motivo: o <video> não envia Basic Auth para outro host:porta; ficando na mesma
  // origem, o navegador reaproveita a credencial da página e o Range funciona.
  const streamHandler = client && channel ? createVideoStreamHandler({ client, channel, log }) : null;
  const server = http.createServer(async (req, res) => {
    try {
      // Segurança igual ao C#: rejeita Origin (CSRF/DNS rebinding) e exige Basic Auth.
      if (req.headers.origin) {
        send(res, 403, 'Forbidden');
        return;
      }
      const header = req.headers.authorization || '';
      if (!header.startsWith('Basic ')) {
        unauthorized(res);
        return;
      }
      const [user, pass] = Buffer.from(header.slice(6), 'base64').toString('utf8').split(':');
      if (!(timingSafeEqual(user || '', auth.username) && timingSafeEqual(pass || '', auth.password))) {
        unauthorized(res);
        return;
      }

      const url = normalizePathname(req.url || '/');
      const method = (req.method || 'GET').toUpperCase();
      const index = loadIndex();

      if (url.startsWith('/__cinema')) {
        const target = options.cinemaUrl;
        const suffix = url.replace('/__cinema', '') || '/';
        // Página, API e stream são servidos AQUI (mesma origem/credenciais do WebDAV).
        // O servidor Cinema interno continua existindo como alternativa direta.
        if (suffix === '/' || suffix === '') {
          const { renderCinemaPage } = await import('./cinema.mjs');
          const html = renderCinemaPage(listVideos(), { streamBase: '/__cinema' });
          res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' });
          res.end(html);
          return;
        }
        if (suffix === '/api/videos' && method === 'GET') {
          res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
          res.end(JSON.stringify({ videos: listVideos(), streaming: Boolean(streamHandler) }));
          return;
        }
        if (suffix.startsWith('/stream/')) {
          if (!streamHandler) {
            send(res, 501, 'Streaming indisponível: suba com conexão ao Telegram.');
            return;
          }
          const videoPath = suffix.slice('/stream'.length);
          const entry = (index.files || []).find((file) => file.path === videoPath);
          if (!entry) {
            send(res, 404, 'Vídeo não encontrado no índice.');
            return;
          }
          await streamHandler(req, res, entry);
          return;
        }
        if (!target) {
          send(res, 404, 'Not found');
          return;
        }
        res.writeHead(302, { Location: `${target}${suffix}` });
        res.end();
        return;
      }

      if (method === 'OPTIONS') {
        res.writeHead(200, {
          DAV: '1, 2',
          Allow: 'OPTIONS, PROPFIND, GET, HEAD, PUT, DELETE',
          'MS-Author-Via': 'DAV',
        });
        res.end();
        return;
      }

      if (method === 'PROPFIND') {
        const depth = String(req.headers.depth || '1');
        const rows = [];
        if (url === '/') {
          rows.push(propResponse({ href: '/', isFolder: true, size: 0, mtime: index.updatedAt || Date.now() }));
          if (depth !== '0') for (const child of childrenOf(index, '/')) rows.push(propResponse({ href: child.path, ...child }));
        } else {
          const file = findFile(index, url);
          const children = childrenOf(index, url);
          if (!file && children.length === 0) {
            send(res, 404, 'Not Found');
            return;
          }
          rows.push(propResponse({ href: url, isFolder: !file, size: file?.size || 0, mtime: file?.uploadedAt }));
          if (!file && depth !== '0') for (const child of children) rows.push(propResponse({ href: child.path, ...child }));
        }
        const xml = `${XML}<D:multistatus xmlns:D="DAV:">${rows.join('')}</D:multistatus>`;
        res.writeHead(207, { 'Content-Type': 'application/xml; charset=utf-8' });
        res.end(xml);
        return;
      }

      if (method === 'GET' || method === 'HEAD') {
        const file = findFile(index, url);
        if (!file) {
          send(res, url === '/' ? 405 : 404, url === '/' ? 'Method Not Allowed' : 'Not Found');
          return;
        }
        if (!client || !channel) {
          send(res, 501, 'Download indisponível: suba o bridge com o WebDAV conectado ao Telegram (scripts/serve.mjs).');
          return;
        }
        const buffer = await client.downloadMedia(file.message ?? file, {});
        if (!buffer) {
          send(res, 404, 'Conteúdo indisponível no Telegram (mensagem pode ter sido apagada).');
          return;
        }
        const total = Buffer.isBuffer(buffer) ? buffer.length : Number(file.size || 0);
        const range = req.headers.range;
        if (range && /^bytes=\d*-\d*$/.test(range)) {
          const [startRaw, endRaw] = range.replace('bytes=', '').split('-');
          const start = startRaw ? Number(startRaw) : Math.max(0, total - Number(endRaw || 0));
          const end = endRaw ? Math.min(total - 1, Number(endRaw)) : total - 1;
          const slice = Buffer.isBuffer(buffer) ? buffer.subarray(start, end + 1) : Buffer.alloc(0);
          res.writeHead(206, {
            'Content-Type': 'application/octet-stream',
            'Content-Range': `bytes ${start}-${end}/${total}`,
            'Content-Length': slice.length,
            'Accept-Ranges': 'bytes',
          });
          res.end(method === 'HEAD' ? undefined : slice);
          return;
        }
        res.writeHead(200, {
          'Content-Type': 'application/octet-stream',
          'Content-Length': total,
          'Accept-Ranges': 'bytes',
        });
        res.end(method === 'HEAD' ? undefined : buffer);
        return;
      }

      if (method === 'PUT') {
        if (!client || !channel) {
          send(res, 501, 'Upload indisponível: use scripts/put.mjs (bridge conectado ao Telegram).');
          return;
        }
        const chunks = [];
        for await (const chunk of req) chunks.push(chunk);
        const data = Buffer.concat(chunks);
        const fileName = nameOf(url);
        const tmp = path.join(paths().staging, `${Date.now()}-${crypto.randomUUID()}-${fileName}`);
        fs.writeFileSync(tmp, data);
        try {
          const message = await client.sendFile(channel, { file: tmp, caption: url, forceDocument: true });
          index.files = (index.files || []).filter((entry) => entry.path !== url);
          index.files.push({ path: url, size: data.length, messageId: message.id, uploadedAt: Date.now() });
          index.revision = Number(index.revision || 0) + 1;
          saveIndex(index);
          log(`PUT ${url} (${data.length} bytes) → mensagem ${message.id}`);
          send(res, 201, 'Created');
        } finally {
          fs.rmSync(tmp, { force: true });
        }
        return;
      }

      if (method === 'DELETE') {
        const file = findFile(index, url);
        if (!file) {
          send(res, 404, 'Not Found');
          return;
        }
        if (client && channel && file.messageId) {
          try {
            await client.deleteMessages(channel, [Number(file.messageId)], { revoke: true });
          } catch (error) {
            log(`Falha ao apagar mensagem ${file.messageId}: ${error.message}`);
          }
        }
        index.files = (index.files || []).filter((entry) => entry.path !== url);
        index.revision = Number(index.revision || 0) + 1;
        saveIndex(index);
        send(res, 204);
        return;
      }

      send(res, 405, 'Method Not Allowed');
    } catch (error) {
      log(`Erro ${req.method} ${req.url}: ${error.message}`);
      send(res, 500, `Erro interno: ${error.message}`);
    }
  });

  return server;
}

/** Gera credenciais aleatórias por execução (Basic Auth 256-bit, como no C#). */
export function newAuth() {
  return {
    username: 'teledisco',
    password: crypto.randomBytes(32).toString('base64url'),
  };
}

/**
 * Sobe WebDAV e, opcionalmente, o Cinema (servidor separado, porta própria).
 * O WebDAV redireciona /__cinema/ para o Cinema (mesmas credenciais nesta execução).
 */
export async function startWebDav({ auth, client, channel, port = 0, host = '127.0.0.1', cinemaPort = 0, log = () => {} }) {
  const cinemaAuth = newCinemaAuth();
  const cinemaServer = createCinemaServer({ auth: cinemaAuth, client, channel, log });

  // Escuta o Cinema primeiro para o WebDAV já conhecer a URL de redirecionamento.
  await new Promise((resolve, reject) => {
    cinemaServer.once('error', reject);
    cinemaServer.listen(cinemaPort, host, resolve);
  });
  const cinemaAddress = cinemaServer.address();
  const cinemaUrl = `http://${host}:${cinemaAddress.port}`;

  const server = createWebDavServer({ auth, client, channel, log, cinemaUrl });
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(port, host, resolve);
  });

  const address = server.address();
  const info = {
    url: `http://${host}:${address.port}`,
    port: address.port,
    host,
    auth,
    cinemaUrl,
    cinemaPort: cinemaAddress.port,
    cinemaAuth,
    pid: process.pid,
    startedAt: Date.now(),
  };
  writeJSON(paths().webdav, info);
  return { server, cinemaServer, ...info };
}

export { readJSON };
