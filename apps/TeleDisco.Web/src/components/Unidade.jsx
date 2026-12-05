import { useState } from 'react';
import Logo from './Logo.jsx';
import { useDisco } from '../store.jsx';
import { formatBytes, formatNumber, DRIVE_LETTERS, ONE_PEBIBYTE } from '../lib/format.js';
import { actionLabel, progressPercent, progressSummary, TransferState } from '../domain/transferQueue.js';

export default function Unidade() {
  const {
    settings,
    changeDriveLetter,
    stats,
    mounted,
    mount,
    unmount,
    jobs,
    pauseQueue,
    resumeQueue,
    floodWait,
    setSection,
  } = useDisco();

  const usagePercent = (stats.totalBytes / ONE_PEBIBYTE) * 100;
  const hasJobs = jobs.length > 0;
  const driveTitle = `Armazenamento (${settings.driveLetter}:)`;

  return (
    <div>
      {/* Hero card */}
      <div className="card-hero">
        <Logo size={72} />
        <div />
        <div>
          <h2 className="hero-title">{driveTitle}</h2>
          <p className="hero-subtitle">
            {mounted ? 'Montado — abra pelo Explorador de Arquivos como um HD comum' : 'Capacidade virtual de 1 PB pronta para montar'}
          </p>
          <div className="progress-track">
            <div
              className="progress-fill"
              style={{ width: `${Math.min(100, Math.max(2, usagePercent))}%` }}
              role="progressbar"
              aria-valuenow={Number(usagePercent.toFixed(2))}
              aria-valuemin={0}
              aria-valuemax={100}
              aria-label="Uso da unidade virtual"
            />
          </div>
          <div className="hero-usage-caption">
            {formatBytes(stats.totalBytes)} usados · 1 PB disponível
          </div>
        </div>
        <div />
        <div className="hero-controls">
          <div className="letter-row">
            <label htmlFor="drive-letter">Letra</label>
            <select
              id="drive-letter"
              className="select"
              value={settings.driveLetter}
              onChange={(event) => changeDriveLetter(event.target.value)}
            >
              {DRIVE_LETTERS.map((letter) => (
                <option key={letter} value={letter}>
                  {letter}:
                </option>
              ))}
            </select>
          </div>
          {!mounted ? (
            <button type="button" className="btn btn-primary btn-block" onClick={mount}>
              Montar
            </button>
          ) : (
            <>
              <button
                type="button"
                className="btn btn-secondary btn-block"
                onClick={() => setSection('Sincronizar')}
              >
                Abrir no Explorador
              </button>
              <button type="button" className="btn btn-secondary btn-block" onClick={unmount}>
                Desmontar
              </button>
            </>
          )}
        </div>
      </div>

      {/* KPIs */}
      <div className="kpis">
        <div className="kpi">
          <div className="value">{formatNumber(stats.files)}</div>
          <div className="caption">arquivos</div>
        </div>
        <div className="kpi">
          <div className="value">{formatNumber(stats.folders)}</div>
          <div className="caption">pastas</div>
        </div>
        <div className="kpi">
          <div className="value">{formatBytes(stats.totalBytes)}</div>
          <div className="caption">no Telegram</div>
        </div>
        <div className="kpi">
          <div className="value">Portátil</div>
          <div className="caption">modo</div>
        </div>
      </div>

      {/* Transferências */}
      <div className="card">
        <div className="card-head tight">
          <h3 className="card-title">Transferências</h3>
          {hasJobs && (
            <div className="btn-row">
              <button type="button" className="btn btn-secondary btn-sm" onClick={pauseQueue} disabled={false}>
                Pausar
              </button>
              <button type="button" className="btn btn-secondary btn-sm" onClick={resumeQueue}>
                Retomar
              </button>
            </div>
          )}
        </div>

        {floodWait > 0 && (
          <div className="flood-banner">
            Limite temporário do Telegram (FLOOD_WAIT): retomando automaticamente em ~{floodWait}s...
          </div>
        )}

        {!hasJobs ? (
          <p className="list-empty">Nenhuma transferência em andamento.</p>
        ) : (
          jobs.map((job) => (
            <div className="transfer-row" key={job.id}>
              <div className="transfer-head">
                <span className="transfer-action">{actionLabel(job)}</span>
                <span className="transfer-file" title={job.path}>
                  {job.path.split('/').pop()}
                </span>
                <span className="transfer-summary">{progressSummary(job)}</span>
              </div>
              <div className="progress-track">
                <div
                  className="progress-fill"
                  style={{
                    width: `${Math.min(100, Math.max(1, progressPercent(job)))}%`,
                    opacity: job.state === TransferState.PAUSED ? 0.5 : 1,
                  }}
                />
              </div>
            </div>
          ))
        )}
      </div>
    </div>
  );
}
