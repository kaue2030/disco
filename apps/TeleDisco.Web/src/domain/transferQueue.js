// ============================================================
// TransferQueue — modelo simplificado de
// TeleDisco.Core/Storage/TransferQueue.cs
// Fila com concorrência limitada, pausa/retomada, staging e retomada
// automática após "queda" (estado fica no localStorage).
// ============================================================

import { DEFAULT_CHUNK_SIZE, uid } from '../lib/format.js';
import { loadJSON, saveJSON, StorageKeys } from '../lib/storage.js';

const QUEUE_KEY = `${StorageKeys.INDEX}::queue.v1`;

export const TransferState = Object.freeze({
  QUEUED: 'queued',
  RUNNING: 'running',
  PAUSED: 'paused',
  COMPLETED: 'completed',
  FAILED: 'failed',
});

export function createTransferQueue({ onJobDone } = {}) {
  let jobs = loadJSON(QUEUE_KEY, []);
  let paused = false;
  let timer = null;
  let started = false;
  let listeners = new Set();
  let onDone = onJobDone;

  // Jobs que estavam rodando quando o app fechou voltam para a fila (retomada de staging).
  jobs = jobs.map((job) =>
    job.state === TransferState.RUNNING || job.state === TransferState.QUEUED
      ? { ...job, state: TransferState.QUEUED }
      : job,
  );

  function persist() {
    saveJSON(QUEUE_KEY, jobs);
  }

  function notify() {
    const snapshot = jobs.map((job) => ({ ...job }));
    for (const listener of listeners) listener(snapshot);
  }

  function patch(id, changes) {
    jobs = jobs.map((job) => (job.id === id ? { ...job, ...changes } : job));
    persist();
    notify();
  }

  function complete(job) {
    patch(job.id, {
      state: TransferState.COMPLETED,
      uploadedBytes: job.totalBytes,
      finishedAt: Date.now(),
    });
    const finished = jobs.find((j) => j.id === job.id);
    if (onDone && finished) {
      try {
        onDone(finished);
      } catch (error) {
        console.error('onJobDone falhou', error);
      }
    }
  }

  function tick() {
    if (!started) {
      started = true;
      notify();
    }

    if (!paused) {
      const running = jobs.filter((job) => job.state === TransferState.RUNNING);
      const limit = Math.max(1, Math.min(2, window.__telediscoMaxUploads || 1));
      const free = limit - running.length;

      if (free > 0) {
        const next = jobs
          .filter((job) => job.state === TransferState.QUEUED)
          .sort((a, b) => a.createdAt - b.createdAt)
          .slice(0, free);
        for (const job of next) {
          patch(job.id, { state: TransferState.RUNNING, startedAt: Date.now() });
        }
      }

      for (const job of jobs.filter((j) => j.state === TransferState.RUNNING)) {
        const chunkSize = job.chunkSize || DEFAULT_CHUNK_SIZE;
        const increment = Math.min(job.totalBytes, Math.ceil(chunkSize * 0.05));
        const uploaded = Math.min(job.totalBytes, job.uploadedBytes + increment);
        if (uploaded >= job.totalBytes) {
          complete(job);
        } else {
          patch(job.id, {
            uploadedBytes: uploaded,
            processedChunks: Math.floor((uploaded / job.totalBytes) * job.totalChunks),
          });
        }
      }
    }

    // Renova os jobs concluídos mais antigos para não crescer sem limite.
    const completed = jobs.filter((job) => job.state === TransferState.COMPLETED);
    if (completed.length > 6) {
      const removeIds = new Set(completed.slice(0, completed.length - 6).map((j) => j.id));
      jobs = jobs.filter((job) => !removeIds.has(job.id));
      persist();
      notify();
    }
  }

  function start() {
    if (timer) return;
    timer = window.setInterval(tick, 900);
    tick();
  }

  function stop() {
    if (timer) {
      window.clearInterval(timer);
      timer = null;
    }
  }

  function enqueue(entry, chunkSize = DEFAULT_CHUNK_SIZE) {
    const totalBytes = Math.max(0, Math.round(entry.size || 0));
    const job = {
      id: uid(),
      path: entry.path,
      direction: 'upload',
      state: TransferState.QUEUED,
      totalBytes,
      uploadedBytes: 0,
      totalChunks: Math.max(1, Math.ceil(totalBytes / chunkSize)),
      processedChunks: 0,
      chunkSize,
      createdAt: Date.now(),
      finishedAt: null,
    };
    jobs = [...jobs, job];
    persist();
    notify();
    return job;
  }

  function pause() {
    paused = true;
    jobs = jobs.map((job) => (job.state === TransferState.RUNNING ? { ...job, state: TransferState.PAUSED } : job));
    persist();
    notify();
  }

  function resume() {
    paused = false;
    jobs = jobs.map((job) => (job.state === TransferState.PAUSED ? { ...job, state: TransferState.QUEUED } : job));
    persist();
    notify();
  }

  function subscribe(listener) {
    listeners.add(listener);
    listener(jobs.map((job) => ({ ...job })));
    return () => listeners.delete(listener);
  }

  return {
    start,
    stop,
    enqueue,
    pause,
    resume,
    subscribe,
    isPaused: () => paused,
    setOnJobDone(fn) {
      onDone = fn;
    },
  };
}

export function actionLabel(job) {
  if (job.state === TransferState.QUEUED) return 'na fila';
  if (job.state === TransferState.PAUSED) return 'pausado';
  if (job.state === TransferState.COMPLETED) return 'concluído';
  if (job.state === TransferState.FAILED) return 'falhou';
  return job.direction === 'upload' ? 'enviando' : 'baixando';
}

export function progressSummary(job) {
  const total = job.totalBytes || 0;
  return `${job.processedChunks || 0} / ${job.totalChunks || 1} chunks · ${(job.uploadedBytes / total * 100 || 0).toFixed(0)}%`;
}

export function progressPercent(job) {
  if (!job.totalBytes) return 0;
  return Math.min(100, Math.max(0, (job.uploadedBytes / job.totalBytes) * 100));
}
