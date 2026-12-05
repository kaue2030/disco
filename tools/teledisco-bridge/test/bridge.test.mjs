import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';

// Isola o bridge num HOME temporário antes de importar os módulos.
const tmpHome = fs.mkdtempSync(path.join(os.tmpdir(), `teledisco-bridge-${process.pid}-`));
process.env.TELEDISCO_HOME = tmpHome;

const { paths, writeJSON, readJSON, ensureDirs } = await import('../src/paths.mjs');
const { loadCredentials, saveCredentials, displayName } = await import('../src/accounts.mjs');
const { escapeXml, newAuth, createWebDavServer, childrenOf } = await import('../src/webdav.mjs');
const { loadIndex, saveIndex } = await import('../src/storage.mjs');

function httpRequest(port, method, urlPath, { headers = {}, body = null } = {}) {
  return new Promise((resolve, reject) => {
    const req = http.request({ host: '127.0.0.1', port, method, path: urlPath, headers }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => resolve({ status: res.statusCode, headers: res.headers, body: Buffer.concat(chunks).toString('utf8') }));
    });
    req.on('error', reject);
    if (body) req.write(body);
    req.end();
  });
}

function basic(user, pass) {
  return `Basic ${Buffer.from(`${user}:${pass}`).toString('base64')}`;
}

test('paths isolam tudo em TELEDISCO_HOME', () => {
  const p = ensureDirs();
  assert.equal(p.dir, tmpHome);
  assert.ok(fs.existsSync(p.dir));
  assert.ok(fs.existsSync(p.staging));
  const mode = fs.statSync(p.dir).mode & 0o777;
  assert.equal(mode, 0o700);
});

test('credentials: valida api_id/api_hash e grava com modo 600', () => {
  assert.equal(loadCredentials(), null);
  saveCredentials(12345678, '0123456789abcdef0123456789abcdef');
  const creds = loadCredentials();
  assert.equal(creds.apiId, 12345678);
  assert.equal(creds.apiHash, '0123456789abcdef0123456789abcdef');
  assert.equal(fs.statSync(paths().credentials).mode & 0o777, 0o600);
});

test('displayName monta nome + @username', () => {
  assert.equal(displayName({ firstName: 'Usuário', lastName: 'Demo', username: 'demo' }), 'Usuário Demo (@demo)');
  assert.equal(displayName({ firstName: 'Ana' }), 'Ana');
  assert.equal(displayName(null), 'Conta Telegram');
});

test('escapeXml e childrenOf', () => {
  assert.equal(escapeXml('<a & b>'), '&lt;a &amp; b&gt;');
  const index = {
    files: [
      { path: '/Projetos', size: 0 },
      { path: '/Projetos/a.txt', size: 10 },
      { path: '/Projetos/Sub/b.pdf', size: 20 },
      { path: '/raiz.txt', size: 5 },
    ],
  };
  const root = childrenOf(index, '/');
  assert.deepEqual(root.map((x) => x.name), ['Projetos', 'raiz.txt']);
  assert.equal(root[0].isFolder, true);
  assert.equal(root[1].isFolder, false);
  const proj = childrenOf(index, '/Projetos');
  assert.deepEqual(proj.map((x) => [x.name, x.isFolder]), [['Sub', true], ['a.txt', false]]);
});

test('WebDAV: exige Basic Auth, rejeita Origin e responde PROPFIND/GET/Range', async () => {
  ensureDirs();
  const index = {
    revision: 7,
    updatedAt: Date.now(),
    files: [
      { path: '/Documentos', size: 0 },
      { path: '/Documentos/nota.txt', size: 11, uploadedAt: Date.now() },
    ],
  };
  saveIndex(index);

  const auth = newAuth();
  assert.ok(auth.password.length >= 32);

  // Cliente fake que simula downloadMedia do gramJS.
  const fakeClient = {
    downloadMedia: async () => Buffer.from('hello world'),
    deleteMessages: async () => {},
    sendFile: async () => ({ id: 999 }),
  };
  const server = createWebDavServer({ auth, client: fakeClient, channel: { id: 1 } });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();

  try {
    const noAuth = await httpRequest(port, 'PROPFIND', '/', { headers: { Depth: '1' } });
    assert.equal(noAuth.status, 401);
    assert.match(noAuth.headers['www-authenticate'], /Basic realm="TeleDisco"/);

    const badAuth = await httpRequest(port, 'PROPFIND', '/', {
      headers: { Depth: '1', Authorization: basic('teledisco', 'errada') },
    });
    assert.equal(badAuth.status, 401);

    const withOrigin = await httpRequest(port, 'PROPFIND', '/', {
      headers: { Depth: '1', Authorization: basic(auth.username, auth.password), Origin: 'https://evil.example' },
    });
    assert.equal(withOrigin.status, 403);

    const propfind = await httpRequest(port, 'PROPFIND', '/', {
      headers: { Depth: '1', Authorization: basic(auth.username, auth.password) },
    });
    assert.equal(propfind.status, 207);
    assert.match(propfind.body, /<D:multistatus/);
    assert.match(propfind.body, /Documentos/);

    const folder = await httpRequest(port, 'PROPFIND', '/Documentos', {
      headers: { Depth: '1', Authorization: basic(auth.username, auth.password) },
    });
    assert.equal(folder.status, 207);
    assert.match(folder.body, /nota\.txt/);
    assert.match(folder.body, /getcontentlength>11</);

    const missing = await httpRequest(port, 'PROPFIND', '/nao-existe', {
      headers: { Depth: '1', Authorization: basic(auth.username, auth.password) },
    });
    assert.equal(missing.status, 404);

    const get = await httpRequest(port, 'GET', '/Documentos/nota.txt', {
      headers: { Authorization: basic(auth.username, auth.password) },
    });
    assert.equal(get.status, 200);
    assert.equal(get.body, 'hello world');
    assert.equal(get.headers['accept-ranges'], 'bytes');

    const range = await httpRequest(port, 'GET', '/Documentos/nota.txt', {
      headers: { Authorization: basic(auth.username, auth.password), Range: 'bytes=6-10' },
    });
    assert.equal(range.status, 206);
    assert.equal(range.body, 'world');
    assert.match(range.headers['content-range'], /^bytes 6-10\/11$/);

    const put = await httpRequest(port, 'PUT', '/novo.bin', {
      headers: { Authorization: basic(auth.username, auth.password) },
      body: Buffer.from('abc'),
    });
    assert.equal(put.status, 201);
    const afterPut = loadIndex();
    assert.ok(afterPut.files.some((f) => f.path === '/novo.bin'));

    const del = await httpRequest(port, 'DELETE', '/novo.bin', {
      headers: { Authorization: basic(auth.username, auth.password) },
    });
    assert.equal(del.status, 204);
    assert.ok(!loadIndex().files.some((f) => f.path === '/novo.bin'));

    const options = await httpRequest(port, 'OPTIONS', '/', {
      headers: { Authorization: basic(auth.username, auth.password) },
    });
    assert.equal(options.status, 200);
    assert.match(options.headers.dav, /1, 2/);
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
});

test('WebDAV sem client: GET/PUT respondem 501 explicando o modo headless', async () => {
  const auth = newAuth();
  const server = createWebDavServer({ auth, client: null, channel: null });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();
  try {
    saveIndex({ revision: 1, files: [{ path: '/x.txt', size: 3 }] });
    const get = await httpRequest(port, 'GET', '/x.txt', {
      headers: { Authorization: basic(auth.username, auth.password) },
    });
    assert.equal(get.status, 501);
    assert.match(get.body, /serve\.mjs/);

    const put = await httpRequest(port, 'PUT', '/y.txt', {
      headers: { Authorization: basic(auth.username, auth.password) },
      body: 'y',
    });
    assert.equal(put.status, 501);
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
});

test('writeJSON/readJSON persistem com fallback seguro', () => {
  writeJSON(path.join(tmpHome, 'x.json'), { a: 1 });
  assert.deepEqual(readJSON(path.join(tmpHome, 'x.json')), { a: 1 });
  assert.equal(readJSON(path.join(tmpHome, 'nao-existe.json'), 'fallback'), 'fallback');
  fs.writeFileSync(path.join(tmpHome, 'corrompido.json'), '{invalido');
  assert.equal(readJSON(path.join(tmpHome, 'corrompido.json'), 'ok'), 'ok');
});
