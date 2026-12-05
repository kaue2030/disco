import { useMemo, useRef, useState } from 'react';
import { useDisco } from '../store.jsx';
import { formatBytes, formatNumber } from '../lib/format.js';

const VIDEO_EXT = new Set(['mp4', 'mkv', 'webm', 'mov', 'avi', 'm4v', 'wmv', 'mpg', 'mpeg', 'mp2t', 'ts']);

function extOf(name) {
  const dot = String(name).lastIndexOf('.');
  return dot > 0 ? String(name).slice(dot + 1).toLowerCase() : '';
}

function isVideo(entry) {
  return entry?.type === 'file' && VIDEO_EXT.has(extOf(entry.name)) && entry.size > 0;
}

export default function Cinema() {
  const { index, uploadFiles, stats } = useDisco();
  const [selected, setSelected] = useState(null);
  const [source, setSource] = useState(null); // { url, label, size, kind }
  const [dragover, setDragover] = useState(false);
  const inputRef = useRef(null);
  const objectUrlsRef = useRef([]);

  const videos = useMemo(
    () =>
      index.files
        .filter(isVideo)
        .map((entry) => ({
          ...entry,
          title: entry.name.split('/').pop(),
          folder: entry.name.slice(0, entry.name.lastIndexOf('/')) || '/',
        }))
        .sort((a, b) => a.title.localeCompare(b.title, 'pt-BR')),
    [index.files],
  );

  const play = (video) => {
    setSelected(video);
    // Demo: o "stream" usa um blob local porque o navegador não fala MTProto.
    // No bridge real (`tools/teledisco-bridge`), o player usa HTTP Range do Telegram.
    if (source?.url) URL.revokeObjectURL(source.url);
    if (video.demoBlob) {
      const url = URL.createObjectURL(video.demoBlob);
      objectUrlsRef.current.push(url);
      setSource({ url, label: 'blob local (demo)', size: video.size, kind: 'local' });
    } else {
      setSource({
        url: null,
        label: 'conteúdo no Telegram (demo sem MTProto)',
        size: video.size,
        kind: 'telegram',
      });
    }
  };

  const handleFiles = (fileList) => {
    const files = Array.from(fileList || []).filter((file) => file.size > 0);
    const videosOnly = files.filter((file) => VIDEO_EXT.has(extOf(file.name)));
    const others = files.length - videosOnly.length;

    for (const file of videosOnly) {
      const entry = {
        id: `local:${file.name}:${file.size}`,
        name: `/${file.name}`,
        title: file.name,
        folder: '/Local',
        size: file.size,
        chunks: 1,
        demoBlob: file,
        type: 'file',
      };
      // Mantém o player funcionando imediatamente (sem depender do upload simulado).
      setSelected(entry);
      if (source?.url) URL.revokeObjectURL(source.url);
      const url = URL.createObjectURL(file);
      objectUrlsRef.current.push(url);
      setSource({ url, label: 'arquivo local (reprodução imediata)', size: file.size, kind: 'local' });
    }

    // O upload simulado continua alimentando o índice/transferências como antes.
    if (files.length) uploadFiles(files);
    if (others > 0) {
      // Não é bloqueante: apenas informa que só vídeos são reproduzidos aqui.
      console.warn(`${others} arquivo(s) não-vídeo ignorados pelo Cinema.`);
    }
  };

  return (
    <div>
      <div className="card-head">
        <div>
          <h2 className="page-title" style={{ marginBottom: 4 }}>
            Cinema
          </h2>
          <p className="field-hint" style={{ margin: 0 }}>
            Parte separada do disco: reproduz os vídeos da <strong>sua</strong> biblioteca com streaming por{' '}
            <em>HTTP Range</em>. Só conteúdo que você tem direito de assistir.
          </p>
        </div>
        <span className="demo-chip">SÓ A SUA BIBLIOTECA</span>
      </div>

      <div
        className={`dropzone${dragover ? ' dragover' : ''}`}
        style={{ marginBottom: 16 }}
        onClick={() => inputRef.current?.click()}
        onDragOver={(event) => {
          event.preventDefault();
          setDragover(true);
        }}
        onDragLeave={() => setDragover(false)}
        onDrop={(event) => {
          event.preventDefault();
          setDragover(false);
          handleFiles(event.dataTransfer.files);
        }}
        role="button"
        tabIndex={0}
        onKeyDown={(event) => event.key === 'Enter' && inputRef.current?.click()}
      >
        Arraste um vídeo aqui para assistir agora, ou <strong>clique para escolher</strong>
        <br />
        <span style={{ fontSize: 12 }}>
          No app real, este player lê direto do canal privado por ranges (sem baixar o arquivo inteiro).
        </span>
      </div>
      <input
        ref={inputRef}
        type="file"
        accept="video/*,.mkv,.mp4,.webm,.mov,.avi,.m4v"
        multiple
        style={{ display: 'none' }}
        onChange={(event) => {
          handleFiles(event.target.files);
          event.target.value = '';
        }}
      />

      <div className="cinema-layout">
        <div className="card" style={{ marginBottom: 0 }}>
          {source?.url ? (
            <video className="cinema-video" src={source.url} controls playsInline preload="metadata" />
          ) : (
            <div className="cinema-placeholder">
              <div className="cinema-placeholder-icon">🎬</div>
              <strong>{source ? selected?.title || 'Vídeo no Telegram' : 'Nenhum vídeo selecionado'}</strong>
              <p className="field-hint" style={{ maxWidth: 420 }}>
                {source
                  ? 'Este arquivo está indexado, mas a demo web não fala MTProto. Use o bridge (tools/teledisco-bridge) para streaming real, ou solte o arquivo local para reproduzir agora.'
                  : 'Escolha um vídeo da lista à direita ou arraste um arquivo acima. Tudo fica no seu navegador.'}
              </p>
            </div>
          )}
          <div className="cinema-now">
            <div>
              <div className="cinema-now-title">{selected ? selected.title : '—'}</div>
              <div className="field-hint">
                {selected ? `${selected.folder} · ${formatBytes(selected.size)}` : 'Selecione um vídeo'}
                {source ? ` · ${source.label}` : ''}
              </div>
            </div>
            {source?.kind === 'telegram' ? (
              <span className="demo-chip">RANGE SIMULADO</span>
            ) : (
              <span className="demo-chip">DEMO LOCAL</span>
            )}
          </div>
        </div>

        <div className="card cinema-list-card" style={{ marginBottom: 0 }}>
          <div className="card-head tight">
            <h3 className="card-title" style={{ fontSize: 14 }}>
              Vídeos na sua biblioteca
            </h3>
            <span className="field-hint">{formatNumber(videos.length)}</span>
          </div>

          {videos.length === 0 ? (
            <p className="list-empty">Nenhum vídeo no índice ainda.</p>
          ) : (
            <ul className="cinema-list">
              {videos.map((video) => (
                <li key={video.id}>
                  <button
                    type="button"
                    className={`cinema-item${selected?.id === video.id ? ' active' : ''}`}
                    onClick={() => play(video)}
                  >
                    <span className="cinema-item-title">{video.title}</span>
                    <span className="cinema-item-meta">
                      {video.folder} · {formatBytes(video.size)} · {video.chunks > 1 ? `${video.chunks} chunks` : '1 chunk'}
                    </span>
                  </button>
                </li>
              ))}
            </ul>
          )}

          <p className="field-hint" style={{ marginTop: 12 }}>
            {formatNumber(stats.files)} arquivos no índice · {formatBytes(stats.totalBytes)} no Telegram
          </p>
        </div>
      </div>
    </div>
  );
}
