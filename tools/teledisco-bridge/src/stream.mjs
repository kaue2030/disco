// ============================================================
// Cinema — streaming de vídeo próprio por HTTP Range (MTProto)
// Cada request Range vira um download parcial do Telegram (sem baixar o arquivo inteiro).
// ============================================================

import { Api } from 'telegram';
import { loadIndex } from './storage.mjs';
import { readJSON, paths } from './paths.mjs';

export const VIDEO_EXTENSIONS = new Set(['mp4', 'mkv', 'webm', 'mov', 'avi', 'm4v', 'ts', 'flv', 'wmv', 'mpg', 'mpeg']);
export const MIME_BY_EXT = {
  mp4: 'video/mp4',
  m4v: 'video/mp4',
  webm: 'video/webm',
  mkv: 'video/x-matroska',
  mov: 'video/quicktime',
  avi: 'video/x-msvideo',
  ts: 'video/mp2t',
  flv: 'video/x-flv',
  wmv: 'video/x-ms-wmv',
  mpg: 'video/mpeg',
  mpeg: 'video/mpeg',
  jpg: 'image/jpeg',
  jpeg: 'image/jpeg',
  png: 'image/png',
  webp: 'image/webp',
};

export function extOf(filePath) {
  const name = String(filePath || '');
  const dot = name.lastIndexOf('.');
  return dot > 0 ? name.slice(dot + 1).toLowerCase() : '';
}

export function mimeOf(filePath) {
  return MIME_BY_EXT[extOf(filePath)] || 'application/octet-stream';
}

export function isVideoEntry(entry) {
  return entry && entry.path && VIDEO_EXTENSIONS.has(extOf(entry.path)) && Number(entry.size) > 0;
}

/** Lista os vídeos do índice (para a aba Cinema). */
export function listVideos() {
  const index = loadIndex();
  return (index.files || [])
    .filter(isVideoEntry)
    .map((entry) => ({
      path: entry.path,
      title: entry.path.split('/').pop(),
      folder: entry.path.slice(0, entry.path.lastIndexOf('/')) || '/',
      size: Number(entry.size) || 0,
      mime: mimeOf(entry.path),
      messageId: entry.messageId ?? null,
      addedAt: entry.uploadedAt ?? null,
    }))
    .sort((a, b) => a.title.localeCompare(b.title, 'pt-BR'));
}

/**
 * Interpreta o header Range (bytes=a-b / bytes=a- / bytes=-n).
 * Retorna null se ausente, { invalid: true } se malformado.
 */
export function parseRangeHeader(rangeHeader, size) {
  if (!rangeHeader) return null;
  const match = /^bytes=(\d*)-(\d*)$/.exec(String(rangeHeader).trim());
  if (!match) return { invalid: true };
  const [, startRaw, endRaw] = match;
  if (!startRaw && !endRaw) return { invalid: true };

  let start;
  let end;
  if (!startRaw) {
    const suffix = Number(endRaw);
    if (!Number.isFinite(suffix) || suffix <= 0) return { invalid: true };
    start = Math.max(0, size - suffix);
    end = size - 1;
  } else {
    start = Number(startRaw);
    end = endRaw ? Number(endRaw) : size - 1;
  }

  if (!Number.isFinite(start) || !Number.isFinite(end) || start > end || start >= size) {
    return { unsatisfiable: true };
  }
  return { start, end: Math.min(end, size - 1) };
}

/** Acha o documento de vídeo no canal pelo messageId salvo no índice. */
export async function resolveVideoMessage(client, channel, entry) {
  if (!entry?.messageId) throw new Error('Vídeo sem messageId no índice. Rode scripts/ls.mjs --scan.');
  const messages = await client.getMessages(channel, { ids: [Number(entry.messageId)] });
  const message = Array.isArray(messages) ? messages[0] : messages;
  if (!message) throw new Error(`Mensagem ${entry.messageId} não encontrada no canal.`);
  const document = message.document || message.video || message.photo;
  if (!document) throw new Error(`A mensagem ${entry.messageId} não contém vídeo/documento.`);
  const size = Number(document.size ?? document.sizes?.at(-1)?.size ?? entry.size ?? 0);
  return { message, document, size };
}

/**
 * Cria o handler de streaming para o servidor HTTP (chamado pelo WebDAV/stream server).
 * Cada requisição faz download parcial real (offset/stride) do Telegram.
 */
export function createVideoStreamHandler({ client, channel, log = () => {} }) {
  return async function streamVideo(req, res, entry) {
    const { document, size } = await resolveVideoMessage(client, channel, entry);
    const mime = mimeOf(entry.path);
    const range = parseRangeHeader(req.headers.range, size);

    if (range?.invalid || range?.unsatisfiable) {
      // 416 precisa consumir/fechar o request, senão o socket leva RST (ECONNRESET no cliente).
      req.resume();
      res.writeHead(416, { 'Content-Range': `bytes */${size}`, Connection: 'close' });
      res.end();
      return;
    }

    const start = range ? range.start : 0;
    const end = range ? range.end : size - 1;
    const length = end - start + 1;

    res.writeHead(range ? 206 : 200, {
      'Content-Type': mime,
      'Content-Length': length,
      'Accept-Ranges': 'bytes',
      ...(range ? { 'Content-Range': `bytes ${start}-${end}/${size}` } : {}),
      'Cache-Control': 'no-store',
    });

    if (req.method === 'HEAD') {
      res.end();
      return;
    }

    log(`stream ${entry.path} bytes ${start}-${end}/${size} (${(length / 1024 ** 2).toFixed(1)} MB)`);
    const iterator = client.iterDownload({
      file: document,
      offset: BigInt(start),
      limit: Math.ceil(length / 1024) * 1024,
      chunkSize: 1024 * 1024,
      requestSize: 1024 * 1024,
    });

    try {
      for await (const chunk of iterator) {
        if (res.writableEnded || res.destroyed) break;
        const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
        if (!buffer.length) continue;
        const remaining = end - (start + (res.writtenBytes || 0)) + 1;
        if (remaining <= 0) break;
        const out = buffer.length > remaining ? buffer.subarray(0, remaining) : buffer;
        res.writtenBytes = (res.writtenBytes || 0) + out.length;
        if (!res.write(out)) {
          await new Promise((resolve) => res.once('drain', resolve));
        }
        if (res.writtenBytes >= length) break;
      }
      // Espera o flush do socket antes de encerrar (evita RST/ECONNRESET em clientes rápidos).
      await new Promise((resolve) => res.end(resolve));
    } catch (error) {
      log(`erro no stream de ${entry.path}: ${error.message}`);
      if (!res.headersSent) {
        res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
        res.end(`Falha no Telegram: ${error.message}`);
      } else {
        res.destroy(error);
      }
    }
  };
}

export function loadPersistedIndex() {
  return readJSON(paths().index, { files: [] });
}

export { Api };
