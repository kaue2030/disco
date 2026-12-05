import test from 'node:test';
import assert from 'node:assert/strict';
import { formatBytes, chunkCount, formatNumber, normalizeDriveLetter, ONE_PEBIBYTE, DEFAULT_CHUNK_SIZE } from '../src/lib/format.js';
import { sanitizeLog } from '../src/lib/logSanitizer.js';
import { buildSeedIndex } from '../src/lib/demoData.js';
import {
  computeStats,
  childrenOf,
  normalizePath,
  joinPath,
  parentPath,
  baseName,
  moveToTrash,
  restoreFromTrash,
  emptyTrash,
  renameEntry,
  moveEntry,
  makeFolder,
  makeFile,
} from '../src/domain/virtualIndex.js';
import { normalizeSettings, resolveEffectiveCacheDirectory, validateApiCredentials, maskHash } from '../src/domain/settings.js';
import { actionLabel, progressSummary, progressPercent } from '../src/domain/transferQueue.js';

test('formatBytes espelha FormatBytes do WPF (pt-BR, 1 casa)', () => {
  assert.equal(formatBytes(0), '0 B');
  assert.equal(formatBytes(1024), '1 KB');
  assert.equal(formatBytes(1536), '1,5 KB');
  assert.equal(formatBytes(Math.round(182.4 * 1024 ** 3)), '182,4 GB');
  assert.equal(formatBytes(ONE_PEBIBYTE), '1 PB');
});

test('formatNumber usa separador pt-BR', () => {
  assert.equal(formatNumber(1482), '1.482');
  assert.equal(formatNumber(28), '28');
});

test('chunkCount divide arquivos maiores que 1,9 GB', () => {
  assert.equal(chunkCount(1024), 1);
  assert.equal(chunkCount(DEFAULT_CHUNK_SIZE), 1);
  assert.equal(chunkCount(DEFAULT_CHUNK_SIZE + 1), 2);
  assert.equal(chunkCount(DEFAULT_CHUNK_SIZE * 3), 3);
});

test('normalizeDriveLetter bloqueia C: e normaliza', () => {
  assert.equal(normalizeDriveLetter('t'), 'T');
  assert.equal(normalizeDriveLetter('T:\\'), 'T');
  assert.equal(normalizeDriveLetter('C'), 'T');
  assert.equal(normalizeDriveLetter('1'), 'T');
  assert.equal(normalizeDriveLetter('z:'), 'Z');
});

test('sanitizeLog mascara Basic/Bearer, token tg:// e api_hash', () => {
  assert.equal(sanitizeLog('Basic abc123=='), 'Basic [REDACTED]');
  assert.equal(sanitizeLog('Bearer token.secreto'), 'Bearer [REDACTED]');
  assert.equal(sanitizeLog('tg://login?token=abcdef123'), 'tg://login?token=[REDACTED]');
  assert.equal(sanitizeLog('api_hash=0123456789abcdef0123456789abcdef'), 'api_hash=[REDACTED]');
  assert.equal(sanitizeLog('hash 0123456789abcdef0123456789abcdef'), 'hash [HASH_REDACTED]');

  // Mesma ordem de regras do LogSanitizer.cs: a regra "authorization" roda depois e
  // reescreve o prefixo. O segredo permanece mascarado (comportamento fiel ao C#).
  const header = sanitizeLog('Authorization: Basic abc123==');
  assert.ok(!header.includes('abc123=='));
  assert.ok(header.includes('[REDACTED]'));
});

test('sanitizeLog mascara telefones e e-mails', () => {
  assert.equal(sanitizeLog('+55 11 98765-4321'), '+55******4321');
  assert.equal(sanitizeLog('Contato: fulano@exemplo.com'), 'Contato: f***@exemplo.com');
});

test('seed bate exatamente 1.482 arquivos, 28 pastas e 182,4 GB', () => {
  const index = buildSeedIndex();
  const stats = computeStats(index);
  assert.equal(stats.files, 1482);
  assert.equal(stats.folders, 28);
  assert.equal(formatBytes(stats.totalBytes), '182,4 GB');
  assert.ok(new Set(index.files.map((f) => f.name)).size === index.files.length, 'caminhos únicos');
});

test('seed tem pastas raiz e arquivos distribuídos', () => {
  const index = buildSeedIndex();
  const roots = index.files.filter((f) => f.type === 'folder' && parentPath(f.name) === '/');
  assert.deepEqual(
    roots.map((f) => f.name).sort(),
    ['/Backup-Postgres', '/Cursos-e-Vídeos', '/Documentos', '/Projetos'],
  );
  const top = childrenOf(index, '/');
  assert.ok(top.length >= 4);
  const backup = childrenOf(index, '/Backup-Postgres');
  assert.ok(backup.some((child) => child.kind === 'folder' && child.name === 'Diario'));
});

test('normalizePath / joinPath / parentPath / baseName', () => {
  assert.equal(normalizePath(''), '/');
  assert.equal(normalizePath('//a//b//'), '/a/b');
  assert.equal(joinPath('/', 'Notas'), '/Notas');
  assert.equal(joinPath('/Documentos/', 'Notas.pdf'), '/Documentos/Notas.pdf');
  assert.equal(parentPath('/Documentos/Notas.pdf'), '/Documentos');
  assert.equal(parentPath('/Documentos'), '/');
  assert.equal(parentPath('/'), null);
  assert.equal(baseName('/Documentos/Notas.pdf'), 'Notas.pdf');
});

test('lixeira segura: mover, restaurar e esvaziar', () => {
  const index = buildSeedIndex();
  const target = index.files.find((f) => f.type === 'file');
  const before = computeStats(index);
  assert.ok(moveToTrash(index, target.id));
  assert.equal(computeStats(index).files, before.files - 1);
  assert.equal(index.trash.length, 3);
  assert.equal(index.revision, 143);

  const trashed = index.trash[index.trash.length - 1];
  assert.ok(restoreFromTrash(index, trashed.id));
  assert.equal(computeStats(index).files, before.files);
  assert.equal(index.trash.length, 2);

  assert.equal(emptyTrash(index), 2);
  assert.equal(index.trash.length, 0);
  assert.equal(emptyTrash(index), 0);
});

test('renameEntry renomeia arquivo e pasta com filhos', () => {
  const index = buildSeedIndex();
  renameEntry(index, '/Projetos', '/Projetos-2026');
  assert.ok(index.files.some((f) => f.name === '/Projetos-2026'));
  assert.ok(index.files.some((f) => f.name.startsWith('/Projetos-2026/Cliente-A')));
  assert.ok(!index.files.some((f) => f.name.startsWith('/Projetos/')));

  const file = index.files.find((f) => f.type === 'file');
  const to = `${parentPath(file.name)}/renomeado.bin`;
  renameEntry(index, file.name, to);
  assert.ok(index.files.some((f) => f.name === to));
});

test('moveEntry move arquivo entre pastas e recusa ciclos/duplicados', () => {
  const index = buildSeedIndex();
  const file = index.files.find((f) => f.type === 'file' && f.name.startsWith('/Documentos/'));
  const destination = '/Projetos';
  moveEntry(index, file.name, destination);
  assert.ok(index.files.some((f) => f.name === `${destination}/${file.name.split('/').pop()}`));

  // Mover pasta para dentro de si mesma não faz nada.
  const revision = index.revision;
  moveEntry(index, '/Projetos', '/Projetos/Cliente-A');
  assert.equal(index.revision, revision);

  // Destino ocupado não sobrescreve.
  const again = index.files.find((f) => f.type === 'file');
  const beforeRevision = index.revision;
  moveEntry(index, again.name, parentPath(again.name) === '/' ? '/Projetos' : parentPath(again.name));
  assert.equal(index.revision, beforeRevision);
});

test('makeFolder/makeFile calculam chunks e root', () => {
  const folder = makeFolder('/Projetos/Novo');
  assert.equal(folder.type, 'folder');
  assert.equal(folder.root, false);
  assert.equal(makeFolder('/Raiz').root, true);

  const big = makeFile({ path: '/Grande.iso', size: 5_000_000_000 });
  assert.equal(big.chunks, 3);
  assert.equal(big.extension, 'iso');

  const small = makeFile({ path: '/nota.txt', size: 10 });
  assert.equal(small.chunks, 1);
});

test('normalizeSettings limita faixas (cache 1..500, uploads 1..2, letra D-Z)', () => {
  const s = normalizeSettings({ driveLetter: 'c', cacheMaxSizeGb: 9999, maxConcurrentUploads: 9, chunkSizeBytes: -1 });
  assert.equal(s.driveLetter, 'T');
  assert.equal(s.cacheMaxSizeGb, 500);
  assert.equal(s.maxConcurrentUploads, 2);
  assert.equal(s.chunkSizeBytes, DEFAULT_CHUNK_SIZE);
  assert.equal(normalizeSettings({ driveLetter: 'd' }).driveLetter, 'D');
  assert.equal(normalizeSettings({ cacheMaxSizeGb: 0 }).cacheMaxSizeGb, 10);
});

test('resolveEffectiveCacheDirectory isola TeleDisco-Cache e bloqueia loop na unidade', () => {
  assert.equal(resolveEffectiveCacheDirectory('', 'C:\\cache', 'T'), 'C:\\cache');
  assert.equal(resolveEffectiveCacheDirectory('D:\\MeuCache', 'C:\\cache', 'T'), 'D:\\MeuCache\\TeleDisco-Cache');
  assert.equal(
    resolveEffectiveCacheDirectory('D:\\MeuCache\\TeleDisco-Cache', 'C:\\cache', 'T'),
    'D:\\MeuCache\\TeleDisco-Cache',
  );
  assert.throws(() => resolveEffectiveCacheDirectory('T:\\cache', 'C:\\cache', 'T'), /própria unidade virtual/);
  assert.throws(() => resolveEffectiveCacheDirectory('t:\\', 'C:\\cache', 'T'), /própria unidade virtual/);
});

test('validateApiCredentials repete as mensagens do LoginViewModel', () => {
  const errors = validateApiCredentials('abc', 'xyz');
  assert.match(errors.apiId, /my\.telegram\.org/);
  assert.match(errors.apiHash, /32 caracteres/);
  assert.deepEqual(validateApiCredentials('12345678', '0123456789abcdef0123456789abcdef'), {});
});

test('maskHash nunca mostra o hash completo', () => {
  const hash = '0123456789abcdef0123456789abcdef';
  const masked = maskHash(hash);
  assert.ok(masked.includes('0123'));
  assert.ok(!masked.includes(hash));
  assert.equal(maskHash(''), '');
});

test('transferQueue helpers (actionLabel/progress)', () => {
  const job = {
    id: 'x',
    direction: 'upload',
    state: 'running',
    totalBytes: 1000,
    uploadedBytes: 250,
    totalChunks: 2,
    processedChunks: 1,
  };
  assert.equal(actionLabel(job), 'enviando');
  assert.equal(actionLabel({ ...job, state: 'queued' }), 'na fila');
  assert.equal(actionLabel({ ...job, state: 'completed' }), 'concluído');
  assert.equal(actionLabel({ ...job, direction: 'download', state: 'running' }), 'baixando');
  assert.equal(progressPercent(job), 25);
  assert.match(progressSummary(job), /1 \/ 2 chunks · 25%/);
});
