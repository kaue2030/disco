import { useRef, useState } from 'react';
import { useDisco } from '../store.jsx';
import { formatBytes, formatNumber } from '../lib/format.js';
import { childrenOf, isRootPath, joinPath, normalize, parentPath } from '../domain/virtualIndex.js';

const ICONS = {
  folder: '📁',
  pdf: '📄',
  zip: '🗜️',
  dump: '🗄️',
  sql: '🗄️',
  gz: '🗄️',
  backup: '🗄️',
  mp4: '🎬',
  mkv: '🎬',
  webm: '🎬',
  mp3: '🎵',
  jpg: '🖼️',
  jpeg: '🖼️',
  png: '🖼️',
  heic: '🖼️',
  webp: '🖼️',
  psd: '🎨',
  ai: '🎨',
  fig: '🎨',
  blend: '🧊',
  fbx: '🧊',
  docx: '📝',
  txt: '📝',
  xlsx: '📊',
  csv: '📊',
  json: '⚙️',
  html: '🌐',
  sqlite: '🗄️',
};

function iconFor(entry) {
  if (entry.kind === 'folder') return ICONS.folder;
  return ICONS[entry.extension] || ICONS[String(entry.name).split('.').pop()?.toLowerCase()] || '📄';
}

export default function Sincronizar() {
  const {
    index,
    stats,
    syncNow,
    rebuildIndex,
    trashStatus,
    restoreTrash,
    emptyTrash,
    uploadFiles,
    createFolder,
    renamePath,
    movePath,
    moveToTrash,
  } = useDisco();

  const [path, setPath] = useState('/');
  const [renaming, setRenaming] = useState(null);
  const [renameValue, setRenameValue] = useState('');
  const [moving, setMoving] = useState(null);
  const [moveValue, setMoveValue] = useState('/');
  const [newFolder, setNewFolder] = useState('');
  const [dragOver, setDragOver] = useState(false);
  const fileInputRef = useRef(null);

  const rootFolders = index.files
    .filter((entry) => entry.type === 'folder' && isRootPath(parentPath(entry.name) ?? '/'))
    .map((folder) => {
      const children = childrenOf(index, folder.name);
      const directFiles = children.filter((child) => child.kind !== 'folder');
      const fileCount = directFiles.length;
      const bytes = directFiles.reduce((sum, child) => sum + (child.size || 0), 0);
      return {
        ...folder,
        summary: `${formatNumber(fileCount)} arquivo(s) · ${formatBytes(bytes)} · sincronizada`,
      };
    });

  const entries = childrenOf(index, path);

  const handleFiles = (fileList) => {
    uploadFiles(fileList);
  };

  const startRename = (entry) => {
    setRenaming(entry.name);
    setRenameValue(entry.name.split('/').pop());
    setMoving(null);
  };

  const confirmRename = () => {
    if (!renameValue.trim()) {
      setRenaming(null);
      return;
    }
    renamePath(renaming, joinPath(parentPath(renaming) ?? '/', renameValue));
    setRenaming(null);
  };

  const startMove = (entry) => {
    setMoving(entry.name);
    setMoveValue('/');
    setRenaming(null);
  };

  const confirmMove = () => {
    if (!moving) return;
    const target = normalize(moveValue);
    if (target === moving) {
      setMoving(null);
      return;
    }
    if (moving.startsWith(`${target}/`)) {
      setMoving(null);
      return;
    }
    movePath(moving, target);
    setMoving(null);
  };

  const createNewFolder = () => {
    if (!newFolder.trim()) return;
    const ok = createFolder(joinPath(path, newFolder));
    if (ok) setNewFolder('');
  };

  const folderOptions = index.files
    .filter((entry) => entry.type === 'folder')
    .map((entry) => entry.name)
    .sort((a, b) => a.localeCompare(b, 'pt-BR'));

  const crumbs = normalize(path)
    .split('/')
    .filter(Boolean)
    .map((part, i, arr) => ({
      label: part,
      to: `/${arr.slice(0, i + 1).join('/')}`,
    }));

  return (
    <div>
      <h2 className="page-title">Sincronizar</h2>

      {/* Pastas na unidade */}
      <div className="card">
        <div className="card-head">
          <h3 className="card-title">Pastas na unidade</h3>
          <div className="btn-row">
            <button type="button" className="btn btn-secondary" onClick={syncNow}>
              Buscar mudanças agora
            </button>
            <button type="button" className="btn btn-secondary" onClick={rebuildIndex}>
              Reconstruir índice
            </button>
          </div>
        </div>

        {rootFolders.length === 0 ? (
          <p className="list-empty">
            Nenhuma pasta criada ainda. Crie pastas normalmente dentro da unidade no Explorador.
          </p>
        ) : (
          rootFolders.map((folder) => (
            <div className="row-item" key={folder.id}>
              <button
                type="button"
                className="btn-link"
                style={{ fontSize: 13.5, fontWeight: 600, color: 'var(--text-primary)', padding: 0 }}
                onClick={() => setPath(folder.name)}
                title={`Abrir ${folder.name}`}
              >
                {folder.name.split('/').pop()}
              </button>
              <div className="row-item-right" style={{ display: 'flex', alignItems: 'center', gap: 12 }}>
                <span className="meta">{folder.summary}</span>
                <button
                  type="button"
                  className="icon-btn"
                  title={`Renomear ${folder.name}`}
                  onClick={() => startRename(folder)}
                >
                  ✏️
                </button>
                {folder.virtual ? (
                  <button
                    type="button"
                    className="icon-btn"
                    title="Mover a subpasta para Fora da unidade"
                    onClick={() => setPath(folder.name)}
                  >
                    ↪
                  </button>
                ) : (
                  <button
                    type="button"
                    className="icon-btn danger"
                    title={`Mover ${folder.name} para Fora da unidade`}
                    onClick={() => moveToTrash(folder.id)}
                  >
                    🗑️
                  </button>
                )}
              </div>
            </div>
          ))
        )}
      </div>

      {/* Explorador de arquivos (demo) */}
      <div className="card">
        <div className="card-head">
          <div>
            <h3 className="card-title">Arquivos na unidade</h3>
            <p className="field-hint" style={{ marginTop: 2 }}>
              Simulador do Explorador de Arquivos: envie arquivos para o canal privado, renomeie, mova e apague.
            </p>
          </div>
          <span className="demo-chip">Explorador demo</span>
        </div>

        <div
          className={`dropzone${dragOver ? ' dragover' : ''}`}
          onClick={() => fileInputRef.current?.click()}
          onDragOver={(event) => {
            event.preventDefault();
            setDragOver(true);
          }}
          onDragLeave={() => setDragOver(false)}
          onDrop={(event) => {
            event.preventDefault();
            setDragOver(false);
            handleFiles(event.dataTransfer.files);
          }}
          role="button"
          tabIndex={0}
          onKeyDown={(event) => event.key === 'Enter' && fileInputRef.current?.click()}
        >
          Arraste e solte arquivos aqui, ou <strong>clique para escolher</strong>
          <br />
          <span style={{ fontSize: 12 }}>
            Arquivos até 1,9 GB sobem inteiros; maiores são divididos em chunks automaticamente.
          </span>
        </div>
        <input
          ref={fileInputRef}
          type="file"
          multiple
          style={{ display: 'none' }}
          onChange={(event) => {
            handleFiles(event.target.files);
            event.target.value = '';
          }}
        />

        <div className="btn-row" style={{ marginTop: 12 }}>
          <span className="meta" style={{ fontSize: 12 }}>
            {normalize(path) === '/' ? 'Raiz da unidade' : normalize(path)}
          </span>
          <div style={{ flex: 1 }} />
          {normalize(path) !== '/' && (
            <button type="button" className="btn btn-secondary btn-sm" onClick={() => setPath(parentPath(path) ?? '/')}>
              ⬆ Acima
            </button>
          )}
        </div>

        <div className="tree">
          {crumbs.length > 0 && (
            <div className="tree-row" style={{ color: 'var(--text-secondary)', fontSize: 12 }}>
              <span>
                <button type="button" className="btn-link" style={{ fontSize: 12 }} onClick={() => setPath('/')}>
                  Unidade ({index ? 'root' : '/'})
                </button>
                {crumbs.map((crumb) => (
                  <span key={crumb.to}>
                    {' / '}
                    <button type="button" className="btn-link" style={{ fontSize: 12 }} onClick={() => setPath(crumb.to)}>
                      {crumb.label}
                    </button>
                  </span>
                ))}
              </span>
            </div>
          )}

          {entries.length === 0 && <p className="tree-empty">Pasta vazia.</p>}

          {entries.map((entry) => {
            const key = entry.kind === 'folder' ? `dir:${joinPath(path, entry.name)}` : entry.id;
            const isRenaming = renaming && entry.name === renaming;
            return (
              <div className="tree-row" key={key}>
                <span className="icon">{iconFor(entry)}</span>
                {isRenaming ? (
                  <input
                    className="input"
                    style={{ padding: '4px 8px', fontSize: 12.5, height: 28 }}
                    value={renameValue}
                    autoFocus
                    onChange={(event) => setRenameValue(event.target.value)}
                    onKeyDown={(event) => {
                      if (event.key === 'Enter') confirmRename();
                      if (event.key === 'Escape') setRenaming(null);
                    }}
                    onBlur={confirmRename}
                  />
                ) : entry.kind === 'folder' ? (
                  <button
                    type="button"
                    className="btn-link fname"
                    style={{
                      fontSize: 13,
                      fontWeight: 600,
                      color: 'var(--text-primary)',
                      textAlign: 'left',
                      padding: 0,
                      overflow: 'hidden',
                      textOverflow: 'ellipsis',
                    }}
                    onClick={() => setPath(joinPath(path, entry.name))}
                  >
                    {entry.name}/
                  </button>
                ) : (
                  <span className="fname" title={entry.name}>
                    {entry.name}
                  </span>
                )}

                <span className="fsize">
                  {entry.kind === 'folder' ? 'pasta' : formatBytes(entry.size)}
                </span>

                <div className="actions">
                  <button type="button" className="icon-btn" title="Renomear" onClick={() => startRename(entry)}>
                    ✏️
                  </button>
                  <button type="button" className="icon-btn" title="Mover" onClick={() => startMove(entry)}>
                    📂
                  </button>
                  {entry.kind === 'file' || !entry.virtual ? (
                    <button
                      type="button"
                      className="icon-btn danger"
                      title="Mover para Fora da unidade"
                      onClick={() => moveToTrash(entry.id)}
                    >
                      🗑️
                    </button>
                  ) : null}
                </div>

                {moving === entry.name && (
                  <div className="inline-action" style={{ flex: 1, marginLeft: 8 }}>
                    <select
                      className="select"
                      value={moveValue}
                      onChange={(event) => setMoveValue(event.target.value)}
                      aria-label="Pasta de destino"
                    >
                      <option value="/">/ (raiz)</option>
                      {folderOptions.map((folder) => (
                        <option key={folder} value={folder}>
                          {folder}
                        </option>
                      ))}
                    </select>
                    <button type="button" className="btn btn-primary btn-sm" onClick={confirmMove}>
                      Mover
                    </button>
                    <button type="button" className="btn btn-secondary btn-sm" onClick={() => setMoving(null)}>
                      ✕
                    </button>
                  </div>
                )}
              </div>
            );
          })}
        </div>

        <div className="inline-action" style={{ marginTop: 12 }}>
          <input
            className="input"
            placeholder="Nome da nova pasta (ex.: Novo-Projeto)"
            value={newFolder}
            onChange={(event) => setNewFolder(event.target.value)}
            onKeyDown={(event) => event.key === 'Enter' && createNewFolder()}
          />
          <button type="button" className="btn btn-secondary" onClick={createNewFolder}>
            Criar pasta
          </button>
        </div>
      </div>

      {/* Fora da unidade */}
      <div className="card">
        <div className="card-head">
          <div>
            <h3 className="card-title">Fora da unidade</h3>
            <p className="field-hint" style={{ marginTop: 2 }}>
              {trashStatus}
            </p>
          </div>
          <button
            type="button"
            className="btn btn-secondary"
            onClick={emptyTrash}
            disabled={stats.trashCount === 0}
          >
            Esvaziar lixeira
          </button>
        </div>

        {index.trash.length === 0 ? (
          <p className="list-empty">Nenhum arquivo fora da unidade.</p>
        ) : (
          index.trash.map((item) => (
            <div className="row-item" key={item.id}>
              <span className="name" title={item.originalPath}>
                {item.originalPath}
              </span>
              <div className="meta-right">
                <span className="meta">fora da unidade</span>
                <button type="button" className="btn btn-secondary btn-sm" onClick={() => restoreTrash(item.id)}>
                  Trazer de volta
                </button>
              </div>
            </div>
          ))
        )}
      </div>

      {/* Outros computadores */}
      <div className="card">
        <div className="card-head tight">
          <h3 className="card-title">Outros computadores</h3>
          <span className="rev-badge">revisão #{formatNumber(index.revision)}</span>
        </div>
        <p className="info-note">
          Para acessar seus arquivos em outro computador, copie a pasta portátil do TeleDisco e entre com a mesma
          conta do Telegram. O índice mais recente salvo no canal privado é baixado automaticamente — e você pode
          clicar em &apos;Buscar mudanças agora&apos; sempre que quiser atualizar.
        </p>
      </div>
    </div>
  );
}
