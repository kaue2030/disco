// ============================================================
// Números e formatação — espelha MainViewModel.FormatBytes/ToN0
// ============================================================

export const ONE_PEBIBYTE = 1125899906842624; // 1 PiB (1024^5) — AppSettings.OnePebibyteBytes
export const DEFAULT_CHUNK_SIZE = 1992294400; // 1900 MiB (AppSettings.DefaultChunkSizeBytes)
export const TELEGRAM_SINGLE_FILE_LIMIT = 1992294400;

const ptBR = new Intl.NumberFormat('pt-BR');

export function formatNumber(value) {
  return ptBR.format(Math.max(0, Math.round(value || 0)));
}

/**
 * Porte 1:1 de MainViewModel.FormatBytes: unidades binárias (B..PB) com
 * uma casa decimal e vírgula decimal pt-BR ("182,4 GB").
 */
export function formatBytes(bytes) {
  const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
  let value = Math.max(0, Number(bytes) || 0);
  let idx = 0;
  while (value >= 1024 && idx < units.length - 1) {
    value /= 1024;
    idx += 1;
  }
  const rounded = Math.round(value * 10) / 10;
  const text = Number.isInteger(rounded)
    ? String(rounded)
    : rounded.toFixed(1).replace('.', ',');
  return `${text} ${units[idx]}`;
}

/** Contagem de chunks de um arquivo (≤ 1,9 GB = 1 chunk inteiro). */
export function chunkCount(sizeBytes, chunkSize = DEFAULT_CHUNK_SIZE) {
  if (sizeBytes <= 0) return 1;
  return Math.max(1, Math.ceil(sizeBytes / chunkSize));
}

export function uid() {
  return `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 9)}`;
}

export function nowTime() {
  return new Date().toLocaleTimeString('pt-BR', {
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
    hour12: false,
  });
}

export function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

/** Drive letter validation — AppSettings.DriveLetterRegex: ^[D-Z]$ (C: é bloqueado). */
export const DRIVE_LETTERS = ['D', 'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M', 'N', 'O', 'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z'];

export function normalizeDriveLetter(letter) {
  const clean = String(letter || '').trim().replace(/[:\\]/g, '').toUpperCase();
  return /^[D-Z]$/.test(clean) ? clean : 'T';
}
