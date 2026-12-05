#!/usr/bin/env node
// Envia arquivo(s) reais para o canal privado (caption = caminho virtual).
// Uso:
//   node scripts/put.mjs ./backup.zip                       → /backup.zip
//   node scripts/put.mjs ./backup.zip "/Backups/2026.zip"   → caminho explícito
import fs from 'node:fs';
import path from 'node:path';
import { ensureDirs, paths } from '../src/paths.mjs';
import { connectAuthenticated } from '../src/accounts.mjs';
import { ensureStorageChannel, loadIndex, saveIndex, publishIndexSnapshot } from '../src/storage.mjs';
import { exitWith } from '../src/prompt.mjs';

ensureDirs();
const [localArg, remoteArg] = process.argv.slice(2).filter((arg) => !arg.startsWith('--'));
if (!localArg) exitWith('Uso: node scripts/put.mjs <arquivo> [caminho/na/unidade]');

const local = path.resolve(localArg);
if (!fs.existsSync(local) || !fs.statSync(local).isFile()) exitWith(`Arquivo não encontrado: ${local}`);
const remote = remoteArg
  ? `/${String(remoteArg).replace(/^\/+/, '')}`
  : `/${path.basename(local)}`;
const size = fs.statSync(local).size;

let client;
try {
  client = await connectAuthenticated();
  const { entity } = await ensureStorageChannel(client);

  process.stdout.write(`Enviando ${local} (${(size / 1024 ** 2).toFixed(1)} MB) → ${remote}\n`);
  const message = await client.sendFile(entity, {
    file: local,
    caption: remote,
    forceDocument: true,
    workers: 4,
    progressCallback: (progress) => {
      process.stdout.write(`\r  ${(Number(progress) * 100).toFixed(0)}%   `);
    },
  });
  process.stdout.write('\n');

  const index = loadIndex();
  index.files = (index.files || []).filter((entry) => entry.path !== remote);
  index.files.push({ path: remote, size, messageId: message.id, uploadedAt: Date.now() });
  index.revision = Number(index.revision || 0) + 1;
  saveIndex(index);
  await publishIndexSnapshot(client, entity, index);

  process.stdout.write(`✔ Enviado como mensagem ${message.id}; índice rev #${index.revision} (${paths().index})\n`);
} catch (error) {
  exitWith(`Falha no upload: ${error.message}`);
} finally {
  await client?.disconnect().catch(() => {});
  process.exit(0);
}
