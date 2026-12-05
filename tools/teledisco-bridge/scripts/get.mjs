#!/usr/bin/env node
// Baixa um arquivo do canal privado usando o índice local.
// Uso: node scripts/get.mjs "/Documentos/Contrato.pdf" [pasta-destino]
import fs from 'node:fs';
import path from 'node:path';
import { connectAuthenticated } from '../src/accounts.mjs';
import { ensureStorageChannel, loadIndex } from '../src/storage.mjs';
import { Api } from 'telegram';
import { exitWith } from '../src/prompt.mjs';

const remoteRaw = process.argv[2];
const outDir = path.resolve(process.argv[3] || '.');
if (!remoteRaw) exitWith('Uso: node scripts/get.mjs "/caminho/na/unidade" [pasta-destino]');
const remote = `/${String(remoteRaw).replace(/^\/+/, '')}`;

let client;
try {
  const index = loadIndex();
  const entry = (index.files || []).find((file) => file.path === remote);
  if (!entry) exitWith(`Arquivo não encontrado no índice: ${remote}\nUse node scripts/ls.mjs para ver os caminhos.`);

  client = await connectAuthenticated();
  const { entity } = await ensureStorageChannel(client);
  fs.mkdirSync(outDir, { recursive: true });
  const out = path.join(outDir, path.basename(remote));

  process.stdout.write(`Baixando ${remote} (${(Number(entry.size) / 1024 ** 2).toFixed(1)} MB) → ${out}\n`);
  const buffer = await client.downloadMedia(entity, {
    message: entry.messageId ? { id: entry.messageId } : undefined,
    progressCallback: (progress) => process.stdout.write(`\r  ${(Number(progress) * 100).toFixed(0)}%   `),
  });
  if (!buffer) exitWith('Download vazio: a mensagem pode ter sido apagada ou o media expirou.');
  fs.writeFileSync(out, buffer);
  process.stdout.write(`\n✔ Salvo em ${out} (${fs.statSync(out).size} bytes)\n`);
} catch (error) {
  exitWith(`Falha no download: ${error.message}`);
} finally {
  await client?.disconnect().catch(() => {});
  process.exit(0);
}
