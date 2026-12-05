// ============================================================
// Canal privado "Armazenamento" + índice local
// Equivale a ITelegramBackend.EnsureStorageChannelAsync/ScanChannelHistory
// ============================================================

import { Api } from 'telegram';
import { paths, readJSON, writeJSON } from './paths.mjs';

export const DEFAULT_CHANNEL_TITLE = 'Armazenamento';

/**
 * Localiza um canal/megagroup privado do qual você é criador.
 * Cria um `broadcast` privado (sem username, sem convite) se não existir.
 */
export async function ensureStorageChannel(client, title = DEFAULT_CHANNEL_TITLE) {
  const stored = readJSON(paths().channel, null);
  if (stored?.channelId) {
    try {
      const entity = await client.getEntity(stored.channelId);
      if (entity) {
        await touchChannelMeta(stored);
        return { channelId: stored.channelId.toString(), entity, created: false };
      }
    } catch {
      /* segue para busca/criação */
    }
  }

  const dialogs = await client.getDialogs({ limit: 200 });
  const existing = dialogs.find(
    (dialog) => dialog.isChannel && dialog.entity?.title === title && dialog.entity?.creator,
  );
  if (existing) {
    const meta = { channelId: existing.entity.id.toString(), title, username: existing.entity.username || null, createdAt: Date.now() };
    writeJSON(paths().channel, meta);
    return { channelId: meta.channelId, entity: existing.entity, created: false };
  }

  const result = await client.invoke(
    new Api.channels.CreateChannel({
      title,
      about: 'Armazenamento privado do TeleDisco (não compartilhe).',
      megagroup: false,
      broadcast: true,
    }),
  );
  const channel = result.chats?.[0];
  if (!channel) throw new Error('Telegram não retornou o canal criado.');
  const meta = { channelId: channel.id.toString(), title, username: null, createdAt: Date.now() };
  writeJSON(paths().channel, meta);
  return { channelId: meta.channelId, entity: channel, created: true };
}

function touchChannelMeta(meta) {
  writeJSON(paths().channel, { ...meta, lastUsedAt: Date.now() });
}

export function loadChannelMeta() {
  return readJSON(paths().channel, null);
}

export function loadIndex() {
  return readJSON(paths().index, { revision: 0, files: [], updatedAt: 0 });
}

export function saveIndex(index) {
  writeJSON(paths().index, { ...index, updatedAt: Date.now() });
}

/** POST = texto simples; nome do arquivo na 1ª linha, depois tamanho/caption. */
export async function publishIndexSnapshot(client, channelEntity, index) {
  const payload = `${JSON.stringify(index)}\n`;
  await client.sendMessage(channelEntity, { message: `TELEDISCO-INDEX ${index.revision}\n${payload}` });
  return index.revision;
}

export function revisionOf(index) {
  return Number(index?.revision || 0);
}
