// ============================================================
// VirtualIndex (localStorage) — modelo simplificado de
// TeleDisco.Core/Models/VirtualIndex.cs + IndexRepository.cs
// Raiz "/", arquivos planos com path, lixeira segura separada.
// ============================================================

import { chunkCount, uid } from '../lib/format.js';
import { loadJSON, saveJSON, StorageKeys } from '../lib/storage.js';
import { buildSeedIndex } from '../lib/demoData.js';

function seed() {
  return buildSeedIndex();
}

export function loadIndex() {
  const stored = loadJSON(StorageKeys.INDEX, null);
  if (!stored || !Array.isArray(stored.files)) return seed();
  return stored;
}

export function saveIndex(index) {
  saveJSON(StorageKeys.INDEX, index);
}

export function normalizePath(path) {
  const raw = String(path || '').trim();
  if (!raw) return '/';
  const withSlash = raw.startsWith('/') ? raw : `/${raw}`;
  return withSlash.replace(/\/+/g, '/').replace(/\/+$/, '') || '/';
}

export function parentPath(path) {
  const normalized = normalizePath(path);
  if (normalized === '/') return null;
  const idx = normalized.lastIndexOf('/');
  return idx <= 0 ? '/' : normalized.slice(0, idx);
}

export function baseName(path) {
  const normalized = normalizePath(path);
  if (normalized === '/') return '/';
  return normalized.slice(normalized.lastIndexOf('/') + 1);
}

export function joinPath(folderPath, name) {
  const cleanName = String(name || '').trim();
  if (!cleanName) return normalizePath(folderPath);
  if (cleanName.startsWith('/')) return normalizePath(cleanName);
  return normalizePath(`${folderPath}/${cleanName}`);
}

export function isRootPath(path) {
  return normalizePath(path) === '/';
}

export function deriveExtension(name) {
  const base = baseName(name);
  const dot = base.lastIndexOf('.');
  return dot > 0 ? base.slice(dot + 1).toLowerCase() : 'bin';
}

export function makeFile({ path, name, size }) {
  const fileName = name ?? baseName(path);
  return {
    id: uid(),
    name: normalizePath(path),
    type: 'file',
    size: Math.max(0, Math.round(size || 0)),
    extension: deriveExtension(fileName),
    chunks: chunkCount(size || 0),
    uploadedAt: Date.now(),
    root: false,
  };
}

export function makeFolder(path) {
  const normalized = normalizePath(path);
  return {
    id: uid(),
    name: normalized,
    type: 'folder',
    size: 0,
    extension: null,
    chunks: 0,
    uploadedAt: Date.now(),
    root: isRootPath(parentPath(normalized) ?? '/'),
  };
}

/** Renomeia pasta ou arquivo (mantém o caminho completo e sobe a revisão). */
export function renameEntry(index, fromPath, toPath) {
  const source = normalizePath(fromPath);
  const target = normalizePath(toPath);
  if (source === '/' || source === target) return index;
  if (index.files.some((f) => f.name.toLowerCase() === target.toLowerCase())) return index;

  const prefix = `${source}/`;
  index.files = index.files.map((entry) => {
    if (entry.name === source) return { ...entry, name: target };
    if (entry.name.startsWith(prefix)) return { ...entry, name: target + entry.name.slice(source.length) };
    return entry;
  });
  index.revision += 1;
  return index;
}

/** Move pasta ou arquivo para outra pasta (mantém o nome base). */
export function moveEntry(index, fromPath, toFolder) {
  const source = normalizePath(fromPath);
  const folder = normalizePath(toFolder);
  if (source === '/') return index;
  const destination = joinPath(folder, baseName(source));
  if (destination === source) return index;
  if (folder === source || folder.startsWith(`${source}/`)) return index;
  if (index.files.some((f) => f.name.toLowerCase() === destination.toLowerCase())) return index;
  return renameEntry(index, source, destination);
}

/** Todos os arquivos abaixo de uma pasta (prefixo de caminho). */
export function filesUnder(index, folderPath) {
  const prefix = normalizePath(folderPath) === '/' ? '/' : `${normalizePath(folderPath)}/`;
  return index.files.filter((f) => f.type === 'file' && f.name.startsWith(prefix));
}

export function bytesUnder(index, folderPath) {
  return filesUnder(index, folderPath).reduce((sum, f) => sum + f.size, 0);
}

/** Itens diretos de uma pasta: subpastas + arquivos (nomes exibidos, caminho completo). */
export function childrenOf(index, folderPath) {
  const parent = normalizePath(folderPath);
  const prefix = parent === '/' ? '/' : `${parent}/`;
  const byName = new Map();

  for (const entry of index.files) {
    if (!entry.name.startsWith(prefix)) continue;
    const rest = entry.name.slice(prefix.length);
    if (!rest) continue;
    const slash = rest.indexOf('/');

    if (slash === -1) {
      const isFolder = entry.type === 'folder';
      byName.set(rest, {
        id: entry.id,
        key: entry.name,
        name: rest,
        fullPath: entry.name,
        kind: isFolder ? 'folder' : 'file',
        size: entry.size || 0,
        extension: entry.extension || null,
        chunks: entry.chunks || 0,
        virtual: false,
      });
    } else {
      const folderName = rest.slice(0, slash);
      if (!byName.has(folderName)) {
        byName.set(folderName, {
          id: null,
          key: `${prefix}${folderName}`,
          name: folderName,
          fullPath: `${prefix}${folderName}`,
          kind: 'folder',
          size: 0,
          extension: null,
          chunks: 0,
          virtual: true,
        });
      }
    }
  }

  return [...byName.values()].sort((a, b) => {
    if (a.kind !== b.kind) return a.kind === 'folder' ? -1 : 1;
    return a.name.localeCompare(b.name, 'pt-BR');
  });
}

/** Estatísticas exatamente como IndexRepository.GetStatsAsync. */
export function computeStats(index) {
  const files = index.files.filter((f) => f.type === 'file').length;
  const folders = index.files.filter((f) => f.type === 'folder').length;
  const totalBytes = index.files.reduce((sum, f) => (f.type === 'file' ? sum + f.size : sum), 0);
  return { files, folders, totalBytes, trashCount: index.trash.length };
}

export function addFileToRoot(index, file) {
  index.files.push(file);
  index.revision += 1;
  return index;
}

export function moveToTrash(index, entryId) {
  const file = index.files.find((f) => f.id === entryId);
  if (!file) return false;
  const base = file.name;
  const prefix = `${base}/`;
  // Removendo uma pasta: todos os descendentes também saem do índice.
  const removed = index.files.filter((f) => f.id === entryId || f.name.startsWith(prefix));
  const totalBytes = removed.reduce((sum, f) => (f.type === 'file' ? sum + f.size : sum), 0);
  index.trash.push({
    id: `t-${uid()}`,
    originalPath: base,
    size: totalBytes,
    removedAt: Date.now(),
    kind: file.type,
    items: removed.filter((f) => f.type === 'file').length,
  });
  index.files = index.files.filter((f) => f.id !== entryId && !f.name.startsWith(prefix));
  index.revision += 1;
  return true;
}

export function restoreFromTrash(index, trashId) {
  const item = index.trash.find((t) => t.id === trashId);
  if (!item) return false;
  index.files.push({
    id: uid(),
    name: normalizePath(item.originalPath),
    type: 'file',
    size: item.size || 0,
    extension: deriveExtension(item.originalPath),
    chunks: chunkCount(item.size || 0),
    uploadedAt: Date.now(),
    root: false,
  });
  index.trash = index.trash.filter((t) => t.id !== trashId);
  index.revision += 1;
  return true;
}

export function emptyTrash(index) {
  const removed = index.trash.length;
  index.trash = [];
  if (removed > 0) index.revision += 1;
  return removed;
}

export function rebuildIndex(index) {
  // Simula a varredura do histórico do canal e a normalização do índice.
  for (const entry of index.files) {
    if (entry.type === 'file') {
      entry.chunks = chunkCount(entry.size);
      entry.name = normalizePath(entry.name);
    }
  }
  index.revision += 1;
  return index;
}

export function formatTrashStatus(index) {
  const n = index.trash.length;
  const suffix = n === 1 ? 'arquivo fora da unidade' : 'arquivos fora da unidade';
  return `${n} ${suffix} (as mensagens originais continuam no Telegram).`;
}

export { normalizePath as normalize, baseName as nameOf, parentPath as parentOf };
