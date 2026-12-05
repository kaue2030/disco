import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';

const tmpHome = fs.mkdtempSync(path.join(os.tmpdir(), `teledisco-cinema-${process.pid}-`));
process.env.TELEDISCO_HOME = tmpHome;

const { saveIndex } = await import('../src/storage.mjs');
const { parseRangeHeader, listVideos, isVideoEntry, mimeOf, extOf } = await import('../src/stream.mjs');
const { createCinemaServer, newCinemaAuth, renderCinemaPage } = await import('../src/cinema.mjs');
const { createWebDavServer } = await import('../src/webdav.mjs');

const VIDEO = Buffer.from('0123456789abcdefghij'); // 20 bytes

function fakeClient() {
  return {
    getMessages: async () => [
      { id: 42, document: { id: 1, size: VIDEO.length, mimeType: 'video/mp4', dcId: 2, accessHash: 1n } },
    ],
    iterDownload: ({ offset, limit }) => {
      // Cópia própria: subarray compartilha o buffer e confundiria o teste.
      const start = Number(offset);
      const end = Math.min(VIDEO.length, start + Number(limit));
      const chunk = Buffer.from(VIDEO.subarray(start, end));
      return (async function* gen() {
        // entrega em 2 pedaços para exercitar o loop do handler
        const half = Math.ceil(chunk.length / 2);
        if (half > 0) yield chunk.subarray(0, half);
        if (chunk.length - half > 0) yield chunk.subarray(half);
      })();
    },
  };
}

function request(port, urlPath, { method = 'GET', headers = {} } = {}) {
  return new Promise((resolve, reject) => {
    const req = http.request(
      { host: '127.0.0.1', port, method, path: urlPath, headers: { Connection: 'close', ...headers }, agent: false },
      (res) => {
        const chunks = [];
        res.on('data', (c) => chunks.push(c));
        res.on('error', reject);
        res.on('end', () => resolve({ status: res.statusCode, headers: res.headers, body: Buffer.concat(chunks) }));
      },
    );
    req.setTimeout(5000, () => reject(new Error('timeout')));
    req.on('error', reject);
    req.end();
  });
}

const authHeader = (auth) => `Basic ${Buffer.from(`${auth.username}:${auth.password}`).toString('base64')}`;

test('extensões e MIME de vídeo', () => {
  assert.equal(extOf('/Filmes/Matrix.MP4'), 'mp4');
  assert.equal(mimeOf('/a/b.mkv'), 'video/x-matroska');
  assert.equal(mimeOf('/a/b.bin'), 'application/octet-stream');
  assert.equal(isVideoEntry({ path: '/v.webm', size: 10 }), true);
  assert.equal(isVideoEntry({ path: '/v.srt', size: 10 }), false);
  assert.equal(isVideoEntry({ path: '/v.mp4', size: 0 }), false);
});

test('parseRangeHeader: simples, aberto, sufixo, inválido e insatisfável', () => {
  assert.deepEqual(parseRangeHeader('bytes=0-4', 20), { start: 0, end: 4 });
  assert.deepEqual(parseRangeHeader('bytes=5-', 20), { start: 5, end: 19 });
  assert.deepEqual(parseRangeHeader('bytes=-3', 20), { start: 17, end: 19 });
  assert.deepEqual(parseRangeHeader('bytes=0-999', 20), { start: 0, end: 19 });
  assert.equal(parseRangeHeader(null, 20), null);
  assert.deepEqual(parseRangeHeader('bytes=abc', 20), { invalid: true });
  assert.deepEqual(parseRangeHeader('bytes=30-40', 20), { unsatisfiable: true });
  assert.deepEqual(parseRangeHeader('bytes=5-2', 20), { unsatisfiable: true });
});

test('listVideos filtra só vídeos do índice', () => {
  saveIndex({
    revision: 1,
    files: [
      { path: '/Filmes/a.mp4', size: 100, messageId: 1 },
      { path: '/Filmes/b.pdf', size: 50, messageId: 2 },
      { path: '/Cursos/c.mkv', size: 200, messageId: 3 },
      { path: '/Filmes/pasta', size: 0 },
    ],
  });
  const videos = listVideos();
  assert.deepEqual(videos.map((v) => v.title).sort(), ['a.mp4', 'c.mkv']);
  assert.equal(videos.find((v) => v.title === 'a.mp4').mime, 'video/mp4');
});

test('página do Cinema lista vídeos e não injeta HTML', () => {
  const html = renderCinemaPage([
    { path: '/x/<script>alert(1)</script>.mp4', title: '<script>alert(1)</script>.mp4', folder: '/x', size: 10 },
  ]);
  assert.match(html, /TeleDisco/);
  assert.match(html, /Cinema/);
  assert.ok(!html.includes('<script>alert(1)</script>'), 'título precisa ser escapado');
  assert.match(html, /&lt;script&gt;/);
});

test('Cinema serve 200/206/416/401 e lista JSON', async () => {
  saveIndex({
    revision: 2,
    files: [{ path: '/Filmes/Demo.mp4', size: VIDEO.length, messageId: 42 }],
  });
  const auth = newCinemaAuth();
  const server = createCinemaServer({ auth, client: fakeClient(), channel: { id: 1 } });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const { port } = server.address();
  try {
    const noAuth = await request(port, '/');
    assert.equal(noAuth.status, 401);
    assert.match(noAuth.headers['www-authenticate'], /TeleDisco Cinema/);
    const page = await request(port, '/', { headers: { Authorization: authHeader(auth) } });
    assert.equal(page.status, 200);
    assert.match(page.body.toString(), /<video/);
    const api = await request(port, '/api/videos', { headers: { Authorization: authHeader(auth) } });
    assert.equal(api.status, 200);
    const payload = JSON.parse(api.body.toString());
    assert.equal(payload.streaming, true);
    assert.equal(payload.videos.length, 1);
    assert.equal(payload.videos[0].title, 'Demo.mp4');
    const full = await request(port, '/stream/Filmes/Demo.mp4', {
      headers: { Authorization: authHeader(auth) },
    });
    assert.equal(full.status, 200);
    assert.equal(full.body.toString(), VIDEO.toString());
    assert.equal(full.headers['accept-ranges'], 'bytes');
    assert.equal(full.headers['content-length'], String(VIDEO.length));
    const partial = await request(port, '/stream/Filmes/Demo.mp4', {
      headers: { Authorization: authHeader(auth), Range: 'bytes=2-6' },
    });
    assert.equal(partial.status, 206);
    assert.equal(partial.body.toString(), VIDEO.subarray(2, 7).toString());
    assert.equal(partial.headers['content-range'], `bytes 2-6/${VIDEO.length}`);
    const suffix = await request(port, '/stream/Filmes/Demo.mp4', {
      headers: { Authorization: authHeader(auth), Range: 'bytes=-4' },
    });
    assert.equal(suffix.status, 206);
    assert.equal(suffix.body.toString(), 'ghij');
    const head = await request(port, '/stream/Filmes/Demo.mp4', {
      method: 'HEAD',
      headers: { Authorization: authHeader(auth) },
    });
    assert.equal(head.status, 200);
    assert.equal(head.body.length, 0);
    const bad = await request(port, '/stream/Filmes/Demo.mp4', {
      headers: { Authorization: authHeader(auth), Range: 'bytes=999-' },
    });
    assert.equal(bad.status, 416);
    assert.equal(bad.headers['content-range'], `bytes */${VIDEO.length}`);

    const missing = await request(port, '/stream/nada.mp4', {
      headers: { Authorization: authHeader(auth) },
    });
    assert.equal(missing.status, 404);

    const origin = await request(port, '/', {
      headers: { Authorization: authHeader(auth), Origin: 'https://evil.example' },
    });
    assert.equal(origin.status, 403);
  } finally {
    await new Promise((r) => server.close(r));
  }
});

test('Cinema sem client responde 501 no stream (modo offline)', async () => {
  saveIndex({ revision: 3, files: [{ path: '/x.mp4', size: 10, messageId: 9 }] });
  const auth = newCinemaAuth();
  const server = createCinemaServer({ auth, client: null, channel: null });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const { port } = server.address();
  try {
    const res = await request(port, '/stream/x.mp4', {
      headers: { Authorization: authHeader(auth) },
    });
    assert.equal(res.status, 501);
    const api = await request(port, '/api/videos', { headers: { Authorization: authHeader(auth) } });
    assert.equal(JSON.parse(api.body.toString()).streaming, false);
  } finally {
    await new Promise((r) => server.close(r));
  }
});

test('WebDAV /__cinema/ serve o player e o stream com Range na mesma origem', async () => {
  saveIndex({
    revision: 3,
    files: [{ path: '/Filmes/Demo.mp4', size: VIDEO.length, messageId: 42 }],
  });
  const auth = newCinemaAuth();
  const server = createWebDavServer({ auth, client: fakeClient(), channel: { id: 1 } });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const { port } = server.address();
  try {
    // Sem credenciais continua 401 (o Cinema herda a proteção do WebDAV).
    const denied = await request(port, '/__cinema/');
    assert.equal(denied.status, 401);

    // A página é servida pelo WebDAV e aponta o <video> para a MESMA origem.
    const page = await request(port, '/__cinema/', { headers: { Authorization: authHeader(auth) } });
    assert.equal(page.status, 200);
    const html = page.body.toString();
    assert.match(html, /<video/);
    assert.ok(html.includes('data-src="/__cinema/stream/Filmes/Demo.mp4"'), 'URL de stream relativa à mesma origem');

    // Lista JSON disponível também sob o WebDAV.
    const api = await request(port, '/__cinema/api/videos', { headers: { Authorization: authHeader(auth) } });
    assert.equal(api.status, 200);
    const payload = JSON.parse(api.body.toString());
    assert.equal(payload.streaming, true);

    // Range real servido pela mesma origem (sem redirecionar para outro host:porta).
    const partial = await request(port, '/__cinema/stream/Filmes/Demo.mp4', {
      headers: { Authorization: authHeader(auth), Range: 'bytes=2-6' },
    });
    assert.equal(partial.status, 206);
    assert.equal(partial.body.toString(), '23456');
    assert.equal(partial.headers['content-range'], `bytes 2-6/${VIDEO.length}`);

    const missing = await request(port, '/__cinema/stream/Nada.mp4', {
      headers: { Authorization: authHeader(auth) },
    });
    assert.equal(missing.status, 404);
  } finally {
    await new Promise((r) => server.close(r));
  }
});
