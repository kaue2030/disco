// ============================================================
// AppSettings — porte do defaults/normalize de
// TeleDisco.Core/Config/AppSettings.cs
// ============================================================

import { DEFAULT_CHUNK_SIZE, normalizeDriveLetter } from '../lib/format.js';
import { loadJSON, saveJSON, StorageKeys } from '../lib/storage.js';

export const ISOLATED_CACHE_FOLDER = 'TeleDisco-Cache';
export const DEFAULT_CHANNEL_TITLE = 'Armazenamento';
export const DEFAULT_VIRTUAL_DISK = '1P';

export function defaultSettings() {
  return {
    driveLetter: 'T',
    maxConcurrentUploads: 1,
    chunkSizeBytes: DEFAULT_CHUNK_SIZE,
    encryptionEnabled: false,
    autoMountOnStartup: true,
    startWithWindows: false,
    cacheMaxSizeGb: 10,
    customCacheDirectory: '',
    virtualDiskTotalSize: DEFAULT_VIRTUAL_DISK,
    storageChannelTitle: DEFAULT_CHANNEL_TITLE,
    apiId: '',
    apiHash: '',
    rememberSession: true,
  };
}

export function normalizeSettings(raw) {
  const base = defaultSettings();
  const settings = { ...base, ...(raw || {}) };
  settings.driveLetter = normalizeDriveLetter(settings.driveLetter);
  settings.maxConcurrentUploads = Math.min(2, Math.max(1, Number(settings.maxConcurrentUploads) || 1));
  if (!(settings.chunkSizeBytes > 0) || settings.chunkSizeBytes > DEFAULT_CHUNK_SIZE) {
    settings.chunkSizeBytes = DEFAULT_CHUNK_SIZE;
  }
  settings.cacheMaxSizeGb = Math.min(500, Math.max(1, Math.round(Number(settings.cacheMaxSizeGb) || base.cacheMaxSizeGb)));
  settings.customCacheDirectory = String(settings.customCacheDirectory || '').trim();
  settings.apiId = String(settings.apiId || '').trim();
  settings.apiHash = String(settings.apiHash || '').trim();
  if (!String(settings.storageChannelTitle || '').trim()) settings.storageChannelTitle = DEFAULT_CHANNEL_TITLE;
  settings.storageChannelTitle = settings.storageChannelTitle.trim();
  return settings;
}

export function loadSettings() {
  return normalizeSettings(loadJSON(StorageKeys.SETTINGS, null));
}

export function saveSettings(settings) {
  const normalized = normalizeSettings(settings);
  saveJSON(StorageKeys.SETTINGS, normalized);
  return normalized;
}

/**
 * Porte de AppSettings.ResolveEffectiveCacheDirectory:
 * isola dentro de "TeleDisco-Cache" e bloqueia loop na própria unidade virtual.
 */
export function resolveEffectiveCacheDirectory(customCacheDirectory, defaultCacheDirectory, driveLetter) {
  const custom = String(customCacheDirectory || '').trim();
  if (!custom) return defaultCacheDirectory;

  const full = custom.replace(/[\\/]+$/, '');
  const letter = normalizeDriveLetter(driveLetter);
  const mountedPrefix = `${letter}:`;
  if (full.toUpperCase().startsWith(`${mountedPrefix}\\`) || full.toUpperCase() === mountedPrefix) {
    throw new Error(
      `A pasta de cache não pode ficar dentro da própria unidade virtual (${mountedPrefix}\\). Escolha outra unidade física.`,
    );
  }

  const leaf = full.split(/[\\/]/).pop() || '';
  if (leaf.toLowerCase() === ISOLATED_CACHE_FOLDER.toLowerCase()) return full;
  return `${full}\\${ISOLATED_CACHE_FOLDER}`;
}

export function defaultCacheDirectory() {
  // Análogo web ao %LocalAppData%\TeleDisco\cache (no Windows: C:\Users\<usuário>\...).
  return 'C:\\Users\\<usuario>\\AppData\\Local\\TeleDisco\\cache';
}

export function validateApiCredentials(apiId, apiHash) {
  const errors = {};
  const trimmedId = String(apiId || '').trim();
  const trimmedHash = String(apiHash || '').trim();
  if (!/^\d{3,12}$/.test(trimmedId)) {
    errors.apiId = 'Informe um API ID numérico válido obtido em https://my.telegram.org.';
  }
  if (!/^[0-9a-fA-F]{32}$/.test(trimmedHash)) {
    errors.apiHash = 'Informe o API Hash de 32 caracteres obtido em https://my.telegram.org.';
  }
  return errors;
}

/** Máscara de exibição do hash salvo (nunca mostramos o valor completo). */
export function maskHash(hash) {
  const value = String(hash || '');
  if (value.length < 10) return value ? '••••••••' : '';
  return `${value.slice(0, 4)}…${value.slice(-4)}`;
}
