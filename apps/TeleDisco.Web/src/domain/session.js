// ============================================================
// Sessão simulada ("telegram.session.dpapi" no app WPF).
// No demo não há MTProto: o objeto apenas representa a conta logada.
// ============================================================

import { loadJSON, saveJSON, StorageKeys } from '../lib/storage.js';

export function loadSession() {
  const session = loadJSON(StorageKeys.SESSION, null);
  if (!session || !session.authenticated) return null;
  return session;
}

export function saveSession(account) {
  const session = {
    authenticated: true,
    account: { ...account },
    savedAt: Date.now(),
  };
  saveJSON(StorageKeys.SESSION, session);
  return session;
}

export function buildAccount({ firstName = 'Usuário', lastName = 'Demo', username = 'demo', isPremium = false } = {}) {
  const displayName = [firstName, lastName].filter(Boolean).join(' ').trim() || 'Conta Telegram';
  return { firstName, lastName, username, isPremium, displayName };
}

export function accountSummary(account) {
  if (!account) return 'Não conectado';
  const handle = account.username ? ` (@${account.username})` : '';
  const plan = account.isPremium ? 'Premium' : 'Padrão';
  return `${account.displayName}${handle} · ${plan}`;
}
