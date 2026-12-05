// ============================================================
// Seed demo — reproduz os números das capturas do README:
// 1.482 arquivos · 28 pastas · 182,4 GB no Telegram.
// Geração determinística (LCG) para o índice virtual persistido.
// ============================================================

import { DEFAULT_CHUNK_SIZE } from '../lib/format.js';

export const TARGET_BYTES = Math.round(182.4 * 1024 ** 3);

export const DEMO_ACCOUNT = {
  firstName: 'Usuário',
  lastName: 'Demo',
  username: 'demo',
  isPremium: false,
  displayName: 'Usuário Demo',
};

export const DEMO_LOG = [
  { time: '09:12:03', source: 'App', message: 'Iniciando TeleDisco em Modo Portátil...' },
  { time: '09:12:04', source: 'Login', message: 'Sessão restaurada para usuário Usuário Demo.' },
  { time: '09:12:04', source: 'Backend', message: "Canal privado 'Armazenamento' localizado com sucesso." },
  { time: '09:12:05', source: 'Index', message: 'Índice carregado: 1.482 arquivos, 28 pastas (rev #142).' },
  { time: '09:12:06', source: 'WebDAV', message: 'Servidor WebDAV local ativo em 127.0.0.1 (Basic Auth 256-bit).' },
  { time: '09:12:06', source: 'Mount', message: 'Montando unidade T:\\ com rclone (--vfs-disk-space-total-size 1P).' },
  { time: '09:12:07', source: 'Mount', message: 'Unidade virtual Armazenamento (T:) montada com capacidade virtual de 1 PB.' },
];

/** Estrutura de pastas: 4 raízes + 24 subpastas = 28 pastas. */
const FOLDER_SPEC = [
  // 28 pastas = 4 raízes + 24 subpastas (contagem espelha o README)
  { path: '/Projetos', count: 6, kind: 'docs' },
  { path: '/Projetos/Cliente-A', count: 24, kind: 'docs' },
  { path: '/Projetos/Cliente-A/Artes', count: 18, kind: 'design' },
  { path: '/Projetos/Cliente-B', count: 30, kind: 'docs' },
  { path: '/Projetos/Cliente-B/Artes', count: 24, kind: 'design' },
  { path: '/Projetos/Site-2026', count: 22, kind: 'code' },
  { path: '/Projetos/Site-2026/Assets', count: 118, kind: 'images' },
  { path: '/Projetos/Cliente-C-3D', count: 26, kind: 'scene' },
  { path: '/Backup-Postgres', count: 4, kind: 'dump' },
  { path: '/Backup-Postgres/Diario', count: 48, kind: 'dump' },
  { path: '/Backup-Postgres/Mensal', count: 10, kind: 'dump' },
  { path: '/Backup-Postgres/Arquivo-2025', count: 6, kind: 'dump' },
  { path: '/Cursos-e-Vídeos', count: 5, kind: 'video' },
  { path: '/Cursos-e-Vídeos/JavaScript', count: 122, kind: 'video' },
  { path: '/Cursos-e-Vídeos/Design', count: 82, kind: 'video' },
  { path: '/Cursos-e-Vídeos/Inglês', count: 30, kind: 'video' },
  { path: '/Cursos-e-Vídeos/Marketing', count: 16, kind: 'video' },
  { path: '/Cursos-e-Vídeos/Python', count: 54, kind: 'video' },
  { path: '/Cursos-e-Vídeos/Excel', count: 20, kind: 'video' },
  { path: '/Documentos', count: 9, kind: 'docs' },
  { path: '/Documentos/Contratos', count: 36, kind: 'pdf' },
  { path: '/Documentos/Notas Fiscais', count: 288, kind: 'pdf' },
  { path: '/Documentos/Recibos', count: 284, kind: 'pdf' },
  { path: '/Documentos/Pessoal', count: 60, kind: 'docs' },
  { path: '/Documentos/Financeiro', count: 45, kind: 'sheet' },
  { path: '/Documentos/Manuais', count: 40, kind: 'pdf' },
  { path: '/Documentos/Academia', count: 30, kind: 'mixed' },
  { path: '/Documentos/Impostos', count: 25, kind: 'pdf' },
];

const KIND_EXTENSIONS = {
  dump: ['dump', 'backup', 'sql.gz'],
  video: ['mp4', 'mkv', 'webm'],
  images: ['jpg', 'png', 'heic', 'webp'],
  design: ['psd', 'ai', 'fig', 'pdf'],
  docs: ['docx', 'pdf', 'txt', 'zip'],
  pdf: ['pdf'],
  sheet: ['xlsx', 'csv'],
  code: ['zip', 'html', 'psd', 'json'],
  scene: ['blend', 'psd', 'fbx', 'mp4'],
  mixed: ['pdf', 'docx', 'jpg', 'zip'],
};

const SIZE_RANGES = {
  dump: [240e6, 2300e6],
  video: [320e6, 2450e6],
  images: [0.4e6, 6.5e6],
  design: [8e6, 420e6],
  docs: [0.06e6, 26e6],
  pdf: [0.15e6, 9e6],
  sheet: [0.05e6, 3.4e6],
  code: [0.8e6, 180e6],
  mixed: [0.2e6, 45e6],
  scene: [420e6, 3100e6],
};

function createRng(seed) {
  let state = seed >>> 0;
  return () => {
    state = (state * 1664525 + 1013904223) >>> 0;
    return state / 4294967296;
  };
}

function pick(rng, list) {
  return list[Math.floor(rng() * list.length) % list.length];
}

function between(rng, min, max) {
  return Math.round(min + rng() * (max - min));
}

function pad(value, width) {
  return String(value).padStart(width, '0');
}

function fileName(kind, index, rng) {
  const ext = pick(rng, KIND_EXTENSIONS[kind]);
  const day = between(rng, 1, 28);
  const month = between(rng, 1, 12);
  switch (kind) {
    case 'dump':
      return `backup-2026-${pad(month, 2)}-${pad(day, 2)}-${pad(between(rng, 0, 23), 2)}${pad(between(rng, 0, 59), 2)}.${ext}`;
    case 'video':
      return `Aula-${pad(index + 1, 2)}-Tema-${pad(between(rng, 1, 40), 2)}.${ext}`;
    case 'images':
      return `IMG_${2026}${pad(month, 2)}${pad(day, 2)}_${pad(index + 1, 4)}.${ext}`;
    case 'pdf':
      return `Documento-2026-${pad(index + 1, 4)}.${ext}`;
    case 'sheet':
      return `Planilha-${pad(month, 2)}-2026-${pad(index + 1, 3)}.${ext}`;
    case 'design':
      return `Entrega-${pad(index + 1, 3)}-v${between(rng, 1, 4)}.${ext}`;
    case 'code':
      return `asset-${pad(index + 1, 4)}.${ext}`;
    case 'scene':
      return `Cena-${pad(index + 1, 2)}-${pick(rng, ['Logo', 'Embalagem', 'Showroom', 'Hero'])}-v${between(rng, 1, 5)}.${ext}`;
    default:
      return `Arquivo-2026-${pad(index + 1, 4)}.${ext}`;
  }
}

function makeRootFolderEntry(path, pathIndex) {
  return {
    id: `seed-folder-${pathIndex}`,
    name: path,
    type: 'folder',
    size: 0,
    extension: null,
    chunks: 0,
    uploadedAt: Date.now() - pathIndex * 60000,
    root: path.split('/').filter(Boolean).length === 1,
  };
}

/**
 * Constrói o índice inicial: pastas explícitas, nomes únicos por pasta
 * e soma de bytes exatamente igual a 182,4 GB.
 */
export function buildSeedIndex() {
  const rng = createRng(20261116);
  const now = Date.now();
  const files = [];
  const folders = [];
  const usedNames = new Set();
  const spec = FOLDER_SPEC.slice();

  FOLDER_SPEC.forEach((spec, folderIndex) => {
    folders.push(makeRootFolderEntry(spec.path, folderIndex));
    const [min, max] = SIZE_RANGES[spec.kind] || SIZE_RANGES.docs;

    // count = total de arquivos da pasta; gera nomes únicos até bater a contagem.
    for (let i = 0; i < spec.count; i += 1) {
      let name = fileName(spec.kind, i, rng);
      let attempt = 2;
      while (usedNames.has(`${spec.path}/${name}`)) {
        const dot = name.lastIndexOf('.');
        const base = dot > 0 ? name.slice(0, dot) : name;
        const ext = dot > 0 ? name.slice(dot) : '';
        name = `${base} (${attempt})${ext}`;
        attempt += 1;
      }
      const path = `${spec.path}/${name}`;
      usedNames.add(path);
      const rootFolder = spec.path.split('/').filter(Boolean)[0] || null;
      files.push({
        id: `seed-file-${folderIndex}-${i}`,
        name: path,
        type: 'file',
        size: between(rng, min, max),
        extension: name.slice(name.lastIndexOf('.') + 1).toLowerCase(),
        chunks: 1,
        uploadedAt: now - between(rng, 1, 900) * 60000,
        root: false,
        rootFolder,
      });
    }
  });

  // Escala para atingir exatamente 182,4 GB e recalcula os chunks.
  const total = files.reduce((sum, file) => sum + file.size, 0);
  const scale = TARGET_BYTES / total;
  let scaledTotal = 0;
  for (const file of files) {
    file.size = Math.max(1024, Math.round(file.size * scale));
    scaledTotal += file.size;
    file.chunks = Math.max(1, Math.ceil(file.size / DEFAULT_CHUNK_SIZE));
  }

  // Corrige a diferença de arredondamento no maior arquivo (fica realista).
  let diff = TARGET_BYTES - scaledTotal;
  if (diff !== 0) {
    const largest = files.reduce((a, b) => (a.size >= b.size ? a : b));
    largest.size = Math.max(1024, largest.size + diff);
    largest.chunks = Math.max(1, Math.ceil(largest.size / DEFAULT_CHUNK_SIZE));
    diff = 0;
  }

  return {
    createdAt: now,
    revision: 142,
    files: [...folders, ...files],
    trash: [
      {
        id: 't-seed-1',
        originalPath: '/Antigos/Rascunho-Orcamento.pdf',
        size: Math.round(1.8 * 1024 ** 2),
        removedAt: now - 1000 * 60 * 60 * 26,
      },
      {
        id: 't-seed-2',
        originalPath: '/Vídeos/Teste-Gravacao.mp4',
        size: Math.round(412 * 1024 ** 2),
        removedAt: now - 1000 * 60 * 60 * 3,
      },
    ],
  };
}
