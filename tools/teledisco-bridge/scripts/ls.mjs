#!/usr/bin/env node
// Lista o índice local (ou varre o canal com --scan).
// Uso: node scripts/ls.mjs [pasta] [--scan]
import { connectAuthenticated } from '../src/accounts.mjs';
import { ensureStorageChannel, loadIndex, saveIndex } from '../src/storage.mjs';
import { exitWith } from '../src/prompt.mjs';

const args = process.argv.slice(2);
const scan = args.includes('--scan');
const folder = (args.find((arg) => !arg.startsWith('--')) || '/').replace(/\/+$/, '') || '/';

let client;
try {
  const index = loadIndex();
  if (scan) {
    client = await connectAuthenticated();
    const { entity } = await ensureStorageChannel(client);
    let added = 0;
    let scanned = 0;
    const seen = new Set((index.files || []).map((f) => `${f.messageId}:${f.path}`));
    for await (const message of client.iterMessages(entity, { limit: 2000 })) {
      scanned += 1;
      const file = message.document || message.video || message.photo || message.audio;
      if (!file) continue;
      const caption = String(message.message || '').split('\n')[0].trim();
      if (!caption.startsWith('/')) continue;
      const key = `${message.id}:${caption}`;
      if (seen.has(key)) continue;
      seen.add(key);
      index.files.push({ path: caption, size: Number(file.size || 0), messageId: message.id, uploadedAt: Number(message.date || 0) * 1000 });
      added += 1;
    }
    if (added > 0) {
      index.revision = Number(index.revision || 0) + 1;
      saveIndex(index);
    }
    process.stdout.write(`Varredura: ${scanned} mensagens, ${added} arquivo(s) novo(s).\n`);
  }

  const prefix = folder === '/' ? '/' : `${folder}/`;
  const rows = new Map();
  for (const entry of index.files || []) {
    if (!entry.path.startsWith(prefix)) continue;
    const rest = entry.path.slice(prefix.length);
    if (!rest) continue;
    const slash = rest.indexOf('/');
    if (slash === -1) rows.set(rest, { name: rest, size: Number(entry.size) || 0, folder: false });
    else if (!rows.has(rest.slice(0, slash))) rows.set(rest.slice(0, slash), { name: rest.slice(0, slash), size: 0, folder: true });
  }

  const list = [...rows.values()].sort((a, b) => (a.folder === b.folder ? a.name.localeCompare(b.name) : a.folder ? -1 : 1));
  process.stdout.write(`${folder} (${list.length} item(ns), revisão #${index.revision || 0})\n`);
  for (const item of list) {
    const size = item.folder ? '<dir>' : `${(item.size / 1024).toFixed(1)} KB`;
    process.stdout.write(`  ${size.padStart(12)}  ${item.name}${item.folder ? '/' : ''}\n`);
  }
} catch (error) {
  exitWith(`Falha ao listar: ${error.message}`);
} finally {
  await client?.disconnect().catch(() => {});
  process.exit(0);
}
