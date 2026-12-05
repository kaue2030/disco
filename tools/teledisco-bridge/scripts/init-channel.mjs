#!/usr/bin/env node
// Cria/reaproveita o canal privado "Armazenamento", escaneia o histórico e
// monta o índice local (equivale a EnsureStorageChannel + ScanChannelHistory + RebuildIndex).
import { ensureDirs, paths } from '../src/paths.mjs';
import { connectAuthenticated } from '../src/accounts.mjs';
import { ensureStorageChannel, loadIndex, saveIndex, publishIndexSnapshot } from '../src/storage.mjs';
import { Api } from 'telegram';
import { exitWith } from '../src/prompt.mjs';

ensureDirs();
const title = process.env.TELEDISCO_CHANNEL_TITLE || 'Armazenamento';

let client;
try {
  client = await connectAuthenticated();
  process.stdout.write(`Conectado. Localizando canal privado "${title}"...\n`);

  const { channelId, entity, created } = await ensureStorageChannel(client, title);
  process.stdout.write(`${created ? '✔ Canal criado' : '✔ Canal localizado'}: ${entity.title || title} (id ${channelId})\n`);

  const index = loadIndex();
  const seen = new Set((index.files || []).map((file) => `${file.messageId}:${file.path}`));
  let added = 0;
  let scanned = 0;

  // Varre o histórico buscando arquivos com caption = caminho virtual.
  for await (const message of client.iterMessages(entity, { limit: 2000 })) {
    scanned += 1;
    const file = message.document || message.photo || message.video || message.audio;
    if (!file) continue;
    const caption = String(message.message || '').split('\n')[0].trim();
    if (!caption.startsWith('/')) continue; // não é um arquivo do TeleDisco
    const key = `${message.id}:${caption}`;
    if (seen.has(key)) continue;
    seen.add(key);
    const size = Number(file.size || message.document?.size || message.photo?.sizes?.at(-1)?.size || 0);
    index.files = (index.files || []).filter((entry) => entry.path !== caption);
    index.files.push({ path: caption, size, messageId: message.id, uploadedAt: Number(message.date || 0) * 1000 });
    added += 1;
  }

  index.revision = Number(index.revision || 0) + (added > 0 ? 1 : 0);
  saveIndex(index);
  if (added > 0) {
    await publishIndexSnapshot(client, entity, index);
  }

  process.stdout.write(`✔ Índice reconstruído: ${index.files.length} arquivo(s) (${scanned} mensagens varridas, ${added} nova(s))\n`);
  process.stdout.write(`  Índice: ${paths().index}\n`);
  process.stdout.write('\nPróximo passo: node scripts/serve.mjs\n');
} catch (error) {
  exitWith(`Falha ao preparar o canal: ${error.message}`);
} finally {
  await client?.disconnect().catch(() => {});
  process.exit(0);
}
