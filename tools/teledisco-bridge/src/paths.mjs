// ============================================================
// Caminhos e persistência segura (equivale a AppPaths/DpapiSecretStore)
// Dados ficam em ~/.config/teledisco-bridge (ou TELEDISCO_HOME).
// ============================================================

import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';

export function configDir() {
  if (process.env.TELEDISCO_HOME) return path.resolve(process.env.TELEDISCO_HOME);
  const xdg = process.env.XDG_CONFIG_HOME || path.join(os.homedir(), '.config');
  return path.join(xdg, 'teledisco-bridge');
}

export function paths() {
  const dir = configDir();
  return {
    dir,
    credentials: path.join(dir, 'credentials.json'),
    session: path.join(dir, 'telegram.session'),
    channel: path.join(dir, 'channel.json'),
    webdav: path.join(dir, 'webdav.json'),
    index: path.join(dir, 'index.json'),
    staging: path.join(dir, 'staging'),
  };
}

export function ensureDirs() {
  const p = paths();
  for (const d of [p.dir, p.staging]) fs.mkdirSync(d, { recursive: true, mode: 0o700 });
  try {
    fs.chmodSync(p.dir, 0o700);
  } catch {
    /* noop */
  }
  return p;
}

/** Lê JSON ou devolve fallback (nunca lança). */
export function readJSON(file, fallback = null) {
  try {
    if (!fs.existsSync(file)) return fallback;
    return JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch {
    return fallback;
  }
}

/** Grava JSON de forma atômica com permissão 600. */
export function writeJSON(file, value) {
  const tmp = `${file}.tmp`;
  fs.mkdirSync(path.dirname(file), { recursive: true, mode: 0o700 });
  fs.writeFileSync(tmp, `${JSON.stringify(value, null, 2)}\n`, { mode: 0o600 });
  fs.renameSync(tmp, file);
  try {
    fs.chmodSync(file, 0o600);
  } catch {
    /* noop */
  }
}

export function readSecretFile(file) {
  try {
    if (!fs.existsSync(file)) return '';
    return fs.readFileSync(file, 'utf8').trim();
  } catch {
    return '';
  }
}

export function writeSecretFile(file, content) {
  fs.mkdirSync(path.dirname(file), { recursive: true, mode: 0o700 });
  fs.writeFileSync(file, content, { mode: 0o600 });
  try {
    fs.chmodSync(file, 0o600);
  } catch {
    /* noop */
  }
}
