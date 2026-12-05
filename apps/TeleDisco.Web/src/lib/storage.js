// ============================================================
// Persistência local (sem backend) — separada do domínio.
// ============================================================

const SETTINGS_KEY = 'teledisco.web.settings.v1';
const SESSION_KEY = 'teledisco.web.session.v1';
const INDEX_KEY = 'teledisco.web.index.v1';
const LOG_KEY = 'teledisco.web.log.v1';

export function loadJSON(key, fallback) {
  try {
    const raw = window.localStorage.getItem(key);
    if (!raw) return fallback;
    return JSON.parse(raw);
  } catch {
    return fallback;
  }
}

export function saveJSON(key, value) {
  try {
    window.localStorage.setItem(key, JSON.stringify(value));
  } catch {
    /* quota cheia / modo privado: ignora */
  }
}

export function clearKey(key) {
  try {
    window.localStorage.removeItem(key);
  } catch {
    /* noop */
  }
}

export const StorageKeys = {
  SETTINGS: SETTINGS_KEY,
  SESSION: SESSION_KEY,
  INDEX: INDEX_KEY,
  LOG: LOG_KEY,
};
