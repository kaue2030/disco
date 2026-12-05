import { useEffect, useState } from 'react';
import { useDisco } from '../store.jsx';
import { validateApiCredentials, maskHash, ISOLATED_CACHE_FOLDER } from '../domain/settings.js';
import { formatBytes } from '../lib/format.js';

export default function Opcoes() {
  const {
    settings,
    updateSettings,
    account,
    effectiveCacheDirectory,
    dependencies,
    verifyDependencies,
    clearCache,
    mounted,
    setStatus,
    addLog,
    logout,
    resetDemo,
  } = useDisco();

  const [autoMount, setAutoMount] = useState(settings.autoMountOnStartup);
  const [startWithWindows, setStartWithWindows] = useState(settings.startWithWindows);
  const [channelTitle, setChannelTitle] = useState(settings.storageChannelTitle);
  const [cacheGb, setCacheGb] = useState(String(settings.cacheMaxSizeGb));
  const [customCache, setCustomCache] = useState(settings.customCacheDirectory || '');
  const [apiId, setApiId] = useState(settings.apiId || '');
  const [apiHash, setApiHash] = useState(settings.apiHash || '');
  const [errors, setErrors] = useState({});
  const [savedMessage, setSavedMessage] = useState('');

  // Mantém o formulário em dia quando as Opções mudam por fora (ex.: login salvou credenciais).
  useEffect(() => {
    setAutoMount(settings.autoMountOnStartup);
    setStartWithWindows(settings.startWithWindows);
    setChannelTitle(settings.storageChannelTitle);
    setCacheGb(String(settings.cacheMaxSizeGb));
    setCustomCache(settings.customCacheDirectory || '');
    setApiId(settings.apiId || '');
    setApiHash(settings.apiHash || '');
  }, [settings]);

  const saveAll = () => {
    const parsedGb = Number.parseInt(cacheGb, 10);
    if (!Number.isFinite(parsedGb) || parsedGb < 1 || parsedGb > 500) {
      setStatus('Informe um limite de cache entre 1 e 500 GB.');
      return;
    }

    const credentialErrors = {};
    if (apiId.trim() && !/^\d{3,12}$/.test(apiId.trim())) {
      credentialErrors.apiId = 'API ID numérico inválido (obtido em my.telegram.org).';
    }
    if (apiHash.trim() && !/^[0-9a-fA-F]{32}$/.test(apiHash.trim())) {
      credentialErrors.apiHash = 'O API Hash deve ter 32 caracteres hexadecimais.';
    }
    setErrors(credentialErrors);
    if (Object.keys(credentialErrors).length > 0) {
      setStatus('Corrija as credenciais da API antes de salvar.');
      return;
    }

    try {
      updateSettings({
        autoMountOnStartup: autoMount,
        startWithWindows,
        cacheMaxSizeGb: parsedGb,
        customCacheDirectory: String(customCache || '').trim(),
        storageChannelTitle: channelTitle.trim() || 'Armazenamento',
        apiId: apiId.trim(),
        apiHash: apiHash.trim(),
      });
      setSavedMessage('Opções salvas com sucesso.');
      setStatus('Opções salvas.');
    } catch (error) {
      setStatus(`Erro ao salvar opções: ${error.message}`);
    }
  };

  const resetCache = () => {
    setCustomCache('');
    addLog('Cache', `Local do cache redefinido para o padrão (${effectiveCacheDirectory}).`);
    setStatus('Local do cache redefinido para o padrão.');
  };

  const pickFolder = () => {
    const example = 'D:\\TeleDisco-Cache';
    setCustomCache(example);
    addLog('Cache', `Pasta de cache definida como ${example} (seletor do Windows simulado).`);
  };

  const openMyTelegram = () => {
    window.open('https://my.telegram.org', '_blank', 'noopener,noreferrer');
  };

  return (
    <div>
      <h2 className="page-title">Opções</h2>

      <div className="card">
        <label className="checkbox-row">
          <input type="checkbox" checked={autoMount} onChange={(event) => setAutoMount(event.target.checked)} />
          Montar a unidade automaticamente ao abrir
        </label>
        <label className="checkbox-row" style={{ marginBottom: 18 }}>
          <input
            type="checkbox"
            checked={startWithWindows}
            onChange={(event) => setStartWithWindows(event.target.checked)}
          />
          Iniciar com o Windows (minimizado na bandeja)
        </label>

        <div style={{ marginBottom: 16 }}>
          <label className="field-label strong" htmlFor="cache-gb">
            Cache local máximo (GB)
          </label>
          <div style={{ display: 'flex', alignItems: 'center', gap: 12, flexWrap: 'wrap' }}>
            <input
              id="cache-gb"
              className="input input-narrow"
              inputMode="numeric"
              value={cacheGb}
              onChange={(event) => setCacheGb(event.target.value)}
            />
            <span className="field-hint">
              Arquivos recentes ficam em cache local para abrir mais rápido (entre 1 e 500 GB).
            </span>
          </div>
        </div>

        <div style={{ marginBottom: 18 }}>
          <label className="field-label strong" htmlFor="cache-dir">
            Local do cache (opcional — outra unidade)
          </label>
          <div className="btn-row" style={{ flexWrap: 'nowrap' }}>
            <input
              id="cache-dir"
              className="input"
              placeholder="C:\\Users\\<usuario>\\AppData\\Local\\TeleDisco\\cache"
              style={{ flex: 1 }}
              value={customCache}
              onChange={(event) => setCustomCache(event.target.value)}
            />
            <button type="button" className="btn btn-secondary" onClick={pickFolder}>
              Escolher pasta...
            </button>
            <button type="button" className="btn btn-secondary" onClick={resetCache}>
              Padrão
            </button>
          </div>
          <p className="field-hint violet" style={{ marginTop: 6, marginBottom: 2 }} title={effectiveCacheDirectory}>
            Pasta usada pelo cache: {effectiveCacheDirectory}
          </p>
          <p className="field-hint">
            Escolha outra unidade (ex.: D:\) para não ocupar espaço no disco C:. A mudança passa a valer na próxima
            montagem. O TeleDisco isola tudo em uma subpasta <strong>{ISOLATED_CACHE_FOLDER}</strong> e bloqueia cache
            dentro da própria unidade virtual.
          </p>
        </div>

        <div className="sidebar-divider" />

        <h3 className="card-title" style={{ fontSize: 14.5, margin: '4px 0 10px' }}>
          Dependências do sistema
        </h3>

        <div className="row-item" style={{ background: 'transparent', border: 0, padding: '4px 0' }}>
          <span>
            <strong>WinFsp: </strong>
            <span className="field-hint">{dependencies.winFsp}</span>
          </span>
          <span className="demo-chip">Driver de montagem</span>
        </div>

        <div className="row-item" style={{ background: 'transparent', border: 0, padding: '4px 0' }}>
          <span>
            <strong>rclone: </strong>
            <span className="field-hint">{dependencies.rclone}</span>
          </span>
          <span className="demo-chip">Embutido no portátil</span>
        </div>

        <div className="row-item" style={{ background: 'transparent', border: 0, padding: '4px 0' }}>
          <span>
            <strong>WebDAV: </strong>
            <span className="field-hint">{dependencies.webDav}</span>
          </span>
          <span className="demo-chip">127.0.0.1</span>
        </div>

        <div className="row-item" style={{ background: 'transparent', border: 0, padding: '4px 0 10px' }}>
          <span>
            <strong>Runtime: </strong>
            <span className="field-hint">{dependencies.dotnet}</span>
          </span>
          <span className="demo-chip">win-x64</span>
        </div>

        <div className="btn-row" style={{ marginTop: 6 }}>
          <button type="button" className="btn btn-primary" onClick={saveAll}>
            Salvar
          </button>
          <button type="button" className="btn btn-secondary" onClick={clearCache} disabled={mounted}>
            Limpar cache local
          </button>
          <button type="button" className="btn btn-secondary" onClick={verifyDependencies}>
            Verificar dependências
          </button>
          {savedMessage && <span className="field-hint" style={{ color: 'var(--amber)' }}>{savedMessage}</span>}
        </div>
      </div>

      {/* Conta e dados */}
      <div className="card">
        <div className="card-head tight">
          <h3 className="card-title">Conta e dados</h3>
          <button type="button" className="btn-link" onClick={openMyTelegram}>
            my.telegram.org ↗
          </button>
        </div>

        <div className="row-item" style={{ marginBottom: 14 }}>
          <div>
            <div className="field-hint">Conectado como</div>
            <div style={{ fontWeight: 700, color: 'var(--amber)', fontSize: 13.5 }}>
              {account ? account.displayName : 'Não conectado'}
            </div>
          </div>
          <div className="meta-right">
            <button type="button" className="btn btn-danger btn-sm" onClick={logout}>
              Sair da conta
            </button>
          </div>
        </div>

        <div className="form-grid-credentials" style={{ marginBottom: 10 }}>
          <div>
            <label className="field-label" htmlFor="opt-api-id">
              API ID
            </label>
            <input
              id="opt-api-id"
              className="input"
              inputMode="numeric"
              placeholder="Ex.: 12345678"
              value={apiId}
              onChange={(event) => setApiId(event.target.value)}
            />
            {errors.apiId && <div className="field-hint" style={{ color: 'var(--danger)' }}>{errors.apiId}</div>}
          </div>
          <div />
          <div>
            <label className="field-label" htmlFor="opt-api-hash">
              API Hash (cifrado com DPAPI)
            </label>
            <input
              id="opt-api-hash"
              className="input mono"
              placeholder="32 caracteres hexadecimais"
              value={apiHash}
              onChange={(event) => setApiHash(event.target.value)}
              spellCheck={false}
            />
            {apiHash && !errors.apiHash && (
              <div className="field-hint violet" style={{ marginTop: 4 }}>
                Valor salvo: {maskHash(apiHash)}
              </div>
            )}
            {errors.apiHash && <div className="field-hint" style={{ color: 'var(--danger)' }}>{errors.apiHash}</div>}
          </div>
          <div />
          <button type="button" className="btn btn-primary" onClick={saveAll}>
            Salvar
          </button>
        </div>

        <div className="row-item" style={{ marginTop: 14 }}>
          <div>
            <div className="field-hint">Canal privado do armazenamento</div>
            <div style={{ fontWeight: 600, fontSize: 13.5 }}>{settings.storageChannelTitle}</div>
          </div>
          <span className="demo-chip">Privado · sem @username</span>
        </div>

        <p className="field-hint" style={{ marginTop: 12 }}>
          O TeleDisco mantém suas credenciais cifradas com o Windows DPAPI na versão desktop. Nesta demo web nada é
          enviado a nenhum servidor: tudo fica apenas no seu navegador (localStorage).
        </p>
      </div>

      {/* Zona de risco / demo */}
      <div className="card">
        <div className="card-head tight">
          <h3 className="card-title">Demonstração</h3>
          <span className="demo-chip">Recreação web</span>
        </div>
        <div className="row-item">
          <div>
            <div style={{ fontWeight: 600, fontSize: 13.5 }}>Redefinir tudo para o estado inicial</div>
            <div className="field-hint">Apaga índice, sessão, fila, opções e registro deste navegador.</div>
          </div>
          <button type="button" className="btn btn-danger btn-sm" onClick={resetDemo}>
            Redefinir demo
          </button>
        </div>
        <p className="field-hint" style={{ marginTop: 10 }}>
          Cache local: {settings.cacheMaxSizeGb} GB · {formatBytes(settings.cacheMaxSizeGb * 1024 ** 3)} máx · status:{' '}
          {mounted ? 'em uso (desmonte para limpar)' : 'livre para limpar'}
        </p>
      </div>
    </div>
  );
}
