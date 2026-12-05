// ============================================================
// Credenciais + sessão MTProto (gramJS)
// ============================================================

import { TelegramClient } from 'telegram';
import { StringSession } from 'telegram/sessions/index.js';
import { paths, readJSON, writeJSON, readSecretFile, writeSecretFile } from './paths.mjs';

export function loadCredentials() {
  const p = paths();
  const stored = readJSON(p.credentials, null);
  const apiId = Number(stored?.apiId || process.env.TELEDISCO_API_ID || 0);
  const apiHash = String(stored?.apiHash || process.env.TELEDISCO_API_HASH || '').trim();
  if (!Number.isInteger(apiId) || apiId <= 0 || !/^[0-9a-fA-F]{32}$/.test(apiHash)) {
    return null;
  }
  return { apiId, apiHash };
}

export function saveCredentials(apiId, apiHash) {
  const p = paths();
  writeJSON(p.credentials, { apiId: Number(apiId), apiHash: String(apiHash).trim() });
}

export function loadSessionString() {
  return readSecretFile(paths().session);
}

export function saveSessionString(sessionString) {
  writeSecretFile(paths().session, sessionString);
}

/**
 * Cria o client gramJS. Sem sessionString = nova sessão (login);
 * com sessionString = sessão salva (restaura sem pedir código).
 */
export function createClient({ sessionString = '', retries = 3 } = {}) {
  const creds = loadCredentials();
  if (!creds) {
    throw new Error('Credenciais ausentes. Rode: node scripts/setup.mjs');
  }
  const client = new TelegramClient(new StringSession(sessionString), creds.apiId, creds.apiHash, {
    connectionRetries: retries,
    timeout: 30,
    autoReconnect: true,
    useWSS: process.env.TELEDISCO_WSS === '1',
  });
  return client;
}

/** Conecta e confirma que a sessão está autenticada (getMe). */
export async function connectAuthenticated({ retries = 3 } = {}) {
  const sessionString = loadSessionString();
  if (!sessionString) {
    throw new Error('Nenhuma sessão salva. Rode: node scripts/login.mjs');
  }
  const client = createClient({ sessionString, retries });
  await client.connect();
  try {
    await client.getMe();
  } catch (error) {
    await client.disconnect().catch(() => {});
    const hint = String(error?.message || error);
    throw new Error(
      `Sessão inválida ou expirada (${hint}). Rode novamente: node scripts/login.mjs`,
    );
  }
  return client;
}

export async function saveCurrentSession(client) {
  const sessionString = client.session.save();
  saveSessionString(sessionString);
  return sessionString;
}

export function displayName(entity) {
  if (!entity) return 'Conta Telegram';
  const first = entity.firstName || entity.first_name || '';
  const last = entity.lastName || entity.last_name || '';
  const name = [first, last].filter(Boolean).join(' ').trim();
  const username = entity.username ? ` (@${entity.username})` : '';
  return `${name || 'Conta Telegram'}${username}`;
}
