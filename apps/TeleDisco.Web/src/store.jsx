import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState } from 'react';
import {
  computeStats,
  loadIndex,
  saveIndex,
  addFileToRoot,
  moveToTrash as removeFileToTrash,
  restoreFromTrash,
  emptyTrash as clearTrash,
  rebuildIndex,
  makeFile,
  formatTrashStatus,
  moveEntry,
  renameEntry,
  makeFolder,
  normalize,
} from './domain/virtualIndex.js';
import {
  loadSettings,
  saveSettings,
  resolveEffectiveCacheDirectory,
  defaultCacheDirectory,
} from './domain/settings.js';
import { loadSession, saveSession, buildAccount, accountSummary } from './domain/session.js';
import { createTransferQueue, TransferState } from './domain/transferQueue.js';
import { loadJSON, saveJSON, clearKey, StorageKeys } from './lib/storage.js';
import { sanitizeLog } from './lib/logSanitizer.js';
import { formatBytes, uid, nowTime } from './lib/format.js';
import { DEMO_ACCOUNT, DEMO_LOG } from './lib/demoData.js';

const NAMESPACES = new Set(['App', 'Login', 'Backend', 'Index', 'WebDAV', 'Mount', 'Transfer', 'Trash', 'Queue', 'Cache']);
const MAX_LOG_ENTRIES = 400;

const DiscoContext = createContext(null);

function initialLog() {
  const stored = loadJSON(StorageKeys.LOG, null);
  if (Array.isArray(stored) && stored.length > 0) return stored;
  return DEMO_LOG.map((entry) => ({ ...entry, at: Date.now() }));
}

export function DiscoProvider({ children }) {
  const [settings, setSettingsState] = useState(() => loadSettings());
  const [session, setSession] = useState(() => loadSession());
  const [index, setIndex] = useState(() => loadIndex());
  const [section, setSection] = useState('Unidade');
  const [mounted, setMounted] = useState(false);
  const [busy, setBusy] = useState(false);
  const [statusMessage, setStatusMessage] = useState('Pronto.');
  const [logs, setLogs] = useState(initialLog);
  const [jobs, setJobs] = useState([]);
  const [queuePaused, setQueuePaused] = useState(false);
  const [floodWait, setFloodWait] = useState(0);

  const mountedRef = useRef(false);
  const mountedRefSetter = useRef(null);
  mountedRefSetter.current = setMounted;
  const queueRef = useRef(null);
  const statusTimerRef = useRef(null);
  const floodTimerRef = useRef(null);

  useEffect(() => {
    mountedRef.current = mounted;
  }, [mounted]);

  // ----------------------------------------------------------
  // Registro sanitizado (LogSanitizer)
  // ----------------------------------------------------------
  const addLog = useCallback((source, message) => {
    const safeSource = NAMESPACES.has(source) ? source : 'App';
    const entry = {
      time: nowTime(),
      source: safeSource,
      message: sanitizeLog(String(message ?? '')),
      at: Date.now(),
    };
    setLogs((prev) => {
      const next = [...prev, entry].slice(-MAX_LOG_ENTRIES);
      saveJSON(StorageKeys.LOG, next);
      return next;
    });
    return entry;
  }, []);

  const setStatus = useCallback((message) => {
    setStatusMessage(String(message ?? ''));
    if (statusTimerRef.current) window.clearTimeout(statusTimerRef.current);
    statusTimerRef.current = window.setTimeout(() => setStatusMessage('Pronto.'), 8000);
  }, []);

  // ----------------------------------------------------------
  // Índice virtual (persistência debounced)
  // ----------------------------------------------------------
  const persistIndex = useCallback((nextIndex) => {
    setIndex(nextIndex);
    saveIndex(nextIndex);
    return nextIndex;
  }, []);

  // ----------------------------------------------------------
  // Fila de transferências
  // ----------------------------------------------------------
  const handleJobDone = useCallback(
    (job) => {
      persistIndex(
        addFileToRoot(loadIndex(), makeFile({ path: job.path, size: job.totalBytes })),
      );
      const detail =
        job.totalChunks > 1
          ? `${job.totalChunks} chunks, ${formatBytes(job.totalBytes)}`
          : formatBytes(job.totalBytes);
      addLog('Transfer', `Upload concluído para o canal privado: ${job.path} (${detail}).`);
      setStatus(`Upload concluído: ${job.path} (${detail}).`);
      if (Math.random() < 0.3) {
        // FLOOD_WAIT ocasional, como no TransferQueue real (pausa automática).
        const seconds = 12 + Math.floor(Math.random() * 10);
        setFloodWait(seconds);
        addLog('Backend', `Telegram solicitou espera (FLOOD_WAIT) de ${seconds}s. Retomada automática.`);
      }
    },
    [addLog, persistIndex, setStatus],
  );

  if (!queueRef.current) {
    queueRef.current = createTransferQueue({ onJobDone: handleJobDone });
  }

  useEffect(() => {
    const queue = queueRef.current;
    const unsubscribe = queue.subscribe((snapshot) => {
      setJobs(snapshot);
      setQueuePaused(queue.isPaused());
    });
    queue.start();
    return () => {
      unsubscribe();
      queue.stop();
    };
  }, []);

  useEffect(() => {
    queueRef.current?.setOnJobDone(handleJobDone);
  }, [handleJobDone]);

  // Efeito colateral: FLOOD_WAIT com retomada automática.
  useEffect(() => {
    if (floodWait <= 0) return undefined;
    floodTimerRef.current = window.setInterval(() => {
      setFloodWait((prev) => {
        if (prev <= 1) {
          window.clearInterval(floodTimerRef.current);
          return 0;
        }
        return prev - 1;
      });
    }, 1000);
    return () => window.clearInterval(floodTimerRef.current);
  }, [floodWait > 0]); // eslint-disable-line react-hooks/exhaustive-deps

  // ----------------------------------------------------------
  // Derivados
  // ----------------------------------------------------------
  const stats = useMemo(() => computeStats(index), [index]);
  const account = session?.account ?? null;
  const isAuthenticated = Boolean(account);
  const effectiveCacheDirectory = useMemo(() => {
    try {
      return resolveEffectiveCacheDirectory(
        settings.customCacheDirectory,
        defaultCacheDirectory(),
        settings.driveLetter,
      );
    } catch {
      return defaultCacheDirectory();
    }
  }, [settings.customCacheDirectory, settings.driveLetter]);

  // ----------------------------------------------------------
  // Ações de login (simuladas)
  // ----------------------------------------------------------
  const completeLogin = useCallback(
    (accountData, logSource = 'Login') => {
      const newAccount = buildAccount(accountData);
      const newSession = saveSession(newAccount);
      setSession(newSession);
      setStatus(`Conectado ao Telegram como ${newAccount.displayName}.`);
      addLog(logSource, `Login concluído: ${accountSummary(newAccount)}.`);
      addLog('Backend', `Canal privado '${settings.storageChannelTitle}' localizado/criado com sucesso.`);

      if (settings.autoMountOnStartup) {
        setMounted(true);
        addLog('Mount', `Unidade virtual ${settings.driveLetter}: montada automaticamente (capacidade 1 PB).`);
        setStatus(`Unidade virtual 1 PB montada em ${settings.driveLetter}:\\ (automático).`);
      }
      return newAccount;
    },
    [addLog, settings.autoMountOnStartup, settings.driveLetter, settings.storageChannelTitle, setStatus],
  );

  const completeDemoLogin = useCallback(
    (channelTitle = 'Armazenamento') => {
      if (channelTitle !== settings.storageChannelTitle) {
        setSettingsState((prev) => saveSettings({ ...prev, storageChannelTitle: channelTitle }));
      }
      completeLogin(DEMO_ACCOUNT);
    },
    [completeLogin, settings.storageChannelTitle],
  );

  const logout = useCallback(() => {
    setMounted(false);
    clearKey(StorageKeys.SESSION);
    setSession(null);
    setStatus('Sessão encerrada com segurança.');
    addLog('Login', 'Sessão encerrada com segurança; unidade desmontada.');
  }, [addLog, setStatus]);

  // ----------------------------------------------------------
  // Ações da unidade
  // ----------------------------------------------------------
  const mount = useCallback(() => {
    if (!isAuthenticated) {
      setStatus('Conecte sua conta Telegram antes de montar a unidade.');
      return;
    }
    setMounted(true);
    setStatus(`Iniciando servidor WebDAV local e montando ${settings.driveLetter}:\\ (1 PB)...`);
    addLog('WebDAV', 'Servidor WebDAV local ativo em 127.0.0.1 (porta efêmera, Basic Auth 256-bit).');
    addLog(
      'Mount',
      `Montando unidade ${settings.driveLetter}:\\ com rclone (--vfs-disk-space-total-size 1P, cache ${effectiveCacheDirectory}).`,
    );
    window.setTimeout(() => {
      addLog('Mount', `Unidade virtual Armazenamento (${settings.driveLetter}:) montada com capacidade virtual de 1 PB.`);
      setStatus(`Unidade virtual 1 PB montada em ${settings.driveLetter}:\\.`);
    }, 650);
  }, [addLog, effectiveCacheDirectory, isAuthenticated, settings.driveLetter, setStatus]);

  const unmount = useCallback(() => {
    setMounted(false);
    addLog('Mount', `Unidade ${settings.driveLetter}: desmontada com segurança.`);
    setStatus('Unidade desmontada com segurança.');
  }, [addLog, settings.driveLetter, setStatus]);

  const changeDriveLetter = useCallback(
    (letter) => {
      setSettingsState((prev) => {
        const next = saveSettings({ ...prev, driveLetter: letter });
        addLog('App', `Letra da unidade alterada para ${next.driveLetter}:.`);
        return next;
      });
    },
    [addLog],
  );

  // ----------------------------------------------------------
  // Ações de índice / arquivos
  // ----------------------------------------------------------
  const uploadFiles = useCallback(
    (fileList) => {
      const list = Array.from(fileList || []);
      if (list.length === 0) return;
      if (!isAuthenticated) {
        setStatus('Conecte sua conta Telegram antes de enviar arquivos.');
        return;
      }
      for (const raw of list) {
        const path = normalize(`/${raw.name}`);
        const existing = index.files.find((f) => f.type === 'file' && f.name.toLowerCase() === path.toLowerCase());
        if (existing) {
          setStatus(`O arquivo '${path}' já existe na unidade.`);
          addLog('Index', `Upload ignorado (já existe): ${path}.`);
          continue;
        }
        addLog('Queue', `Upload enfileirado: ${path} (${formatBytes(raw.size)}).`);
        const job = queueRef.current.enqueue({ path, size: raw.size }, settings.chunkSizeBytes);
        addLog(
          'Queue',
          `Arquivo ${raw.size > settings.chunkSizeBytes ? 'dividido em chunks' : 'enviado inteiro'}: ${path} (${job.totalChunks} chunk${job.totalChunks > 1 ? 's' : ''}).`,
        );
      }
      setStatus(`Adicionando ${list.length} arquivo(s) à fila de transferências...`);
    },
    [addLog, index.files, isAuthenticated, settings.chunkSizeBytes, setStatus],
  );

  const createFolder = useCallback(
    (path) => {
      const target = normalize(path);
      if (target === '/') {
        setStatus('Informe um nome de pasta.');
        return false;
      }
      if (index.files.some((f) => f.name.toLowerCase() === target.toLowerCase())) {
        setStatus(`Já existe um item em '${target}'.`);
        return false;
      }
      const next = loadIndex();
      next.files.push(makeFolder(target));
      next.revision += 1;
      persistIndex(next);
      addLog('Index', `Pasta criada na unidade: ${target}.`);
      addLog('Backend', 'Nova pasta ainda não publicada no canal (snapshot pendente).');
      setStatus(`Pasta '${target}' criada.`);
      return true;
    },
    [addLog, index.files, persistIndex, setStatus],
  );

  const renamePath = useCallback(
    (fromPath, toPath) => {
      persistIndex(renameEntry(loadIndex(), fromPath, toPath));
      addLog('Index', `Renomeado: ${fromPath} → ${normalize(toPath)}.`);
      setStatus(`Renomeado para '${normalize(toPath)}'.`);
    },
    [addLog, persistIndex, setStatus],
  );

  const movePath = useCallback(
    (fromPath, toFolder) => {
      persistIndex(moveEntry(loadIndex(), fromPath, toFolder));
      addLog('Index', `Movido: ${fromPath} → ${normalize(toFolder)}/${fromPath.split('/').pop()}.`);
      setStatus(`Movido para '${normalize(toFolder)}'.`);
    },
    [addLog, persistIndex, setStatus],
  );

  const moveToTrash = useCallback(
    (fileId) => {
      const next = loadIndex();
      const file = next.files.find((f) => f.id === fileId);
      if (!removeFileToTrash(next, fileId)) return;
      persistIndex(next);
      addLog('Trash', `Movido para 'Fora da unidade': ${file?.name ?? fileId}. Mensagem original preservada no Telegram.`);
      setStatus(`'${file?.name ?? 'Arquivo'}' movido para Fora da unidade (lixeira segura).`);
    },
    [addLog, persistIndex, setStatus],
  );

  const restoreTrash = useCallback(
    (trashId) => {
      const next = loadIndex();
      const item = next.trash.find((t) => t.id === trashId);
      if (!restoreFromTrash(next, trashId)) return;
      persistIndex(next);
      addLog('Trash', `Restaurado da lixeira: ${item?.originalPath ?? trashId}.`);
      setStatus(`'${item?.originalPath ?? ''}' restaurado na unidade.`);
    },
    [addLog, persistIndex, setStatus],
  );

  const emptyTrash = useCallback(() => {
    const next = loadIndex();
    const removed = clearTrash(next);
    if (removed === 0) return;
    persistIndex(next);
    addLog('Trash', `Lixeira esvaziada: ${removed} arquivo(s) removido(s) do canal privado.`);
    addLog('Backend', `Mensagens apagadas do canal '${settings.storageChannelTitle}' (${removed}).`);
    setStatus(`Lixeira esvaziada (${removed} arquivo(s)).`);
  }, [addLog, persistIndex, settings.storageChannelTitle, setStatus]);

  const syncNow = useCallback(() => {
    addLog('Index', 'Buscando mudanças no canal e recarregando o snapshot do índice...');
    setStatus('Sincronizando alterações com o canal TeleDisco...');
    window.setTimeout(() => {
      const current = loadIndex();
      current.revision = (current.revision || 0) + 1;
      persistIndex(current);
      addLog('Index', `Snapshot atualizado (rev #${current.revision}) e fixado no canal privado.`);
      setStatus(`Sincronização concluída (rev #${current.revision}).`);
    }, 800);
  }, [addLog, persistIndex, setStatus]);

  const rebuildIndexAction = useCallback(() => {
    addLog('Index', 'Varrendo histórico do canal para reconstruir o índice...');
    setStatus('Varrendo histórico do canal para reconstruir o índice...');
    window.setTimeout(() => {
      const next = rebuildIndex(loadIndex());
      persistIndex(next);
      addLog('Index', `Reconstrução concluída: ${computeStats(next).files} arquivo(s) indexado(s) (rev #${next.revision}).`);
      setStatus(`Reconstrução concluída: ${computeStats(next).files} arquivo(s) indexado(s).`);
    }, 900);
  }, [addLog, persistIndex, setStatus]);

  // ----------------------------------------------------------
  // Ações de fila
  // ----------------------------------------------------------
  const pauseQueue = useCallback(() => {
    queueRef.current?.pause();
    addLog('Queue', 'Fila pausada pelo usuário.');
    setStatus('Fila de transferências pausada.');
  }, [addLog, setStatus]);

  const resumeQueue = useCallback(() => {
    queueRef.current?.resume();
    addLog('Queue', 'Fila retomada.');
    setStatus('Fila de transferências retomada.');
  }, [addLog, setStatus]);

  // ----------------------------------------------------------
  // Opções / dependências (estado simulado do host)
  // ----------------------------------------------------------
  const [dependencies, setDependencies] = useState(() => loadJSON('teledisco.web.deps.v1', null) || {
    winFsp: 'Instalado e pronto',
    rclone: 'Pronto (.\\bin\\rclone.exe)',
    webDav: 'Ativo em 127.0.0.1 (Basic Auth 256-bit)',
    dotnet: '.NET self-contained (win-x64)',
  });

  const setDependency = useCallback((key, value) => {
    setDependencies((prev) => {
      const next = { ...prev, [key]: value };
      saveJSON('teledisco.web.deps.v1', next);
      return next;
    });
  }, []);

  const updateSettings = useCallback(
    (patch, { log = true } = {}) => {
      setSettingsState((prev) => {
        const next = saveSettings({ ...prev, ...patch });
        if (log) addLog('App', 'Opções salvas (config persistida localmente).');
        return next;
      });
    },
    [addLog],
  );

  const clearCache = useCallback(() => {
    if (mounted) {
      setStatus('Desmonte a unidade antes de limpar o cache local.');
      return;
    }
    const freed = 2.4 * 1024 ** 3;
    addLog('Cache', `Cache local limpo (${formatBytes(freed)} liberados).`);
    setStatus(`Cache local limpo (${formatBytes(freed)} liberados).`);
  }, [addLog, mounted, setStatus]);

  const verifyDependencies = useCallback(() => {
    addLog('Mount', 'Verificando WinFsp, rclone e servidor WebDAV...');
    setStatus('Verificando dependências do sistema...');
    window.setTimeout(() => {
      addLog('Mount', `WinFsp: ${dependencies.winFsp}; rclone: ${dependencies.rclone}; WebDAV: ${dependencies.webDav}.`);
      setStatus('Verificação de dependências concluída.');
    }, 500);
  }, [addLog, dependencies, setStatus]);

  const clearLog = useCallback(() => {
    setLogs([]);
    saveJSON(StorageKeys.LOG, []);
    setStatus('Visualização do registro limpa.');
  }, [setStatus]);

  const resetDemo = useCallback(() => {
    for (const key of [StorageKeys.SETTINGS, StorageKeys.SESSION, StorageKeys.INDEX, StorageKeys.LOG, 'teledisco.web.deps.v1', `${StorageKeys.INDEX}::queue.v1`]) {
      clearKey(key);
    }
    window.location.reload();
  }, []);

  // ----------------------------------------------------------
  // Valor do contexto
  // ----------------------------------------------------------
  const value = useMemo(
    () => ({
      section,
      setSection,
      settings,
      updateSettings,
      session,
      account,
      isAuthenticated,
      completeLogin,
      completeDemoLogin,
      logout,
      index,
      stats,
      mounted,
      setMounted,
      mount,
      unmount,
      changeDriveLetter,
      effectiveCacheDirectory,
      uploadFiles,
      createFolder,
      renamePath,
      movePath,
      moveToTrash,
      restoreTrash,
      emptyTrash,
      syncNow,
      rebuildIndex: rebuildIndexAction,
      trashStatus: formatTrashStatus(index),
      statusMessage,
      setStatus,
      logs,
      addLog,
      clearLog,
      jobs,
      pauseQueue,
      resumeQueue,
      queuePaused,
      floodWait,
      dependencies,
      setDependency,
      verifyDependencies,
      clearCache,
      busy,
      setBusy,
      resetDemo,
      isDemoMode: true,
      demoUid: uid(),
    }),
    [
      section,
      settings,
      updateSettings,
      session,
      account,
      isAuthenticated,
      completeLogin,
      completeDemoLogin,
      logout,
      index,
      stats,
      mounted,
      mount,
      unmount,
      changeDriveLetter,
      effectiveCacheDirectory,
      uploadFiles,
      createFolder,
      renamePath,
      movePath,
      moveToTrash,
      restoreTrash,
      emptyTrash,
      syncNow,
      rebuildIndexAction,
      statusMessage,
      setStatus,
      logs,
      addLog,
      clearLog,
      jobs,
      pauseQueue,
      resumeQueue,
      queuePaused,
      floodWait,
      dependencies,
      setDependency,
      verifyDependencies,
      clearCache,
      busy,
      resetDemo,
    ],
  );

  return <DiscoContext.Provider value={value}>{children}</DiscoContext.Provider>;
}

export function useDisco() {
  const ctx = useContext(DiscoContext);
  if (!ctx) throw new Error('useDisco deve ser usado dentro de <DiscoProvider>');
  return ctx;
}

export { TransferState };
