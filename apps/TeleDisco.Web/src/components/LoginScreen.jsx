import { useEffect, useRef, useState } from 'react';
import QRCode from 'qrcode';
import { useDisco } from '../store.jsx';
import { validateApiCredentials, maskHash } from '../domain/settings.js';
import { sanitizeLog } from '../lib/logSanitizer.js';

const CHANNEL_TITLE = 'Armazenamento';

export default function LoginScreen() {
  const { settings, updateSettings, completeDemoLogin, addLog, setStatus } = useDisco();

  const [mode, setMode] = useState('qr');
  const [credentialsOpen, setCredentialsOpen] = useState(!settings.apiId && !settings.apiHash);
  const [apiId, setApiId] = useState(settings.apiId || '');
  const [apiHash, setApiHash] = useState(settings.apiHash || '');
  const [fieldErrors, setFieldErrors] = useState({});
  const [formMessage, setFormMessage] = useState('');

  const [qrDataUrl, setQrDataUrl] = useState('');
  const [qrHint, setQrHint] = useState('Escaneie com a câmera do Telegram no celular.');
  const [qrStep, setQrStep] = useState('idle');
  const [twoFactor, setTwoFactor] = useState('');
  const [show2fa, setShow2fa] = useState(false);

  const [phone, setPhone] = useState('');
  const [code, setCode] = useState('');
  const [phoneStep, setPhoneStep] = useState('idle');

  const timersRef = useRef([]);
  const credentialsSaved = Boolean(settings.apiId && settings.apiHash);

  useEffect(
    () => () => {
      timersRef.current.forEach((t) => window.clearTimeout(t));
    },
    [],
  );

  const schedule = (fn, ms) => {
    const id = window.setTimeout(fn, ms);
    timersRef.current.push(id);
    return id;
  };

  // -------------------------------------------------------------
  // Credenciais API
  // -------------------------------------------------------------
  const saveCredentials = () => {
    const errors = validateApiCredentials(apiId, apiHash);
    setFieldErrors(errors);
    if (Object.keys(errors).length > 0) {
      setFormMessage('Corrija os campos destacados para salvar as credenciais.');
      return;
    }
    updateSettings({ apiId: apiId.trim(), apiHash: apiHash.trim() }, { log: false });
    addLog('Login', 'Credenciais API salvas com segurança no navegador (simulação DPAPI).');
    addLog('Login', `api_hash=${apiHash.trim().slice(0, 4)}... (valor mascarado no Registro pelo LogSanitizer)`);
    setFormMessage(`Credenciais salvas: API ID ${apiId.trim()} · hash ${maskHash(apiHash)}.`);
    setStatus('Credenciais da API Telegram salvas.');
  };

  // -------------------------------------------------------------
  // Login por QR Code (simulado)
  // -------------------------------------------------------------
  const generateQr = async () => {
    if (!credentialsSaved) {
      setCredentialsOpen(true);
      setFormMessage('Configure seu api_id e api_hash do Telegram para começar.');
      setStatus('Configure seu api_id e api_hash do Telegram para começar.');
      return;
    }
    setQrStep('generating');
    setFormMessage('Gerando QR Code de autenticação...');
    setStatus('Gerando QR Code de autenticação...');
    const token = `teledisco-demo-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;
    const payload = `tg://login?token=${token}`;
    try {
      const dataUrl = await QRCode.toDataURL(payload, {
        width: 440,
        margin: 1,
        errorCorrectionLevel: 'M',
        color: { dark: '#0A0A10', light: '#FFFFFF' },
      });
      setQrDataUrl(dataUrl);
    } catch (error) {
      setFormMessage(`Erro ao gerar QR: ${sanitizeLog(error.message)}`);
      return;
    }
    addLog('Login', 'QR Code de autenticação gerado para a conta demo.');
    addLog('Login', `tg://login?token=... (token sanitizado: ${sanitizeLog(payload).slice(-24)})`);
    const expires = new Date(Date.now() + 12000);
    setQrHint(`Válido até ${expires.toLocaleTimeString('pt-BR', { hour12: false })} — renovado automaticamente.`);
    setFormMessage('Aguardando leitura do QR Code no celular...');
    setStatus('Aguardando leitura do QR Code no celular...');

    const demoNeeds2fa = Boolean(settings.apiId);
    setQrStep(demoNeeds2fa ? 'waiting-2fa' : 'waiting-scan');
    if (demoNeeds2fa) {
      setShow2fa(true);
      setFormMessage('Sua conta exige senha de Verificação em Duas Etapas (2FA). Informe abaixo e confirme.');
    } else {
      schedule(() => {
        setQrStep('scanned');
        setFormMessage('QR Code lido pelo celular! Concluindo login com a conta demo...');
        schedule(() => {
          addLog('Login', 'Autenticação MTProto simulada com sucesso (WTelegramClient - demo).');
          completeDemoLogin(CHANNEL_TITLE);
        }, 900);
      }, 2400);
    }
  };

  const confirmQr = () => {
    addLog('Login', 'Leitura do QR Code confirmada manualmente (QR simulado — demo).');
    addLog('Login', 'Autenticação MTProto simulada com sucesso (WTelegramClient - demo).');
    completeDemoLogin(CHANNEL_TITLE);
  };

  const submit2fa = () => {
    if (twoFactor.trim().length < 3) {
      setFormMessage('Digite sua senha de Verificação em Duas Etapas (2FA).');
      return;
    }
    addLog('Login', `password=${twoFactor.trim()} (mascarado pelo LogSanitizer)`);
    setShow2fa(false);
    setQrStep('done');
    setFormMessage('Senha 2FA validada. Conectando à conta demo...');
    schedule(() => completeDemoLogin(CHANNEL_TITLE), 600);
  };

  // -------------------------------------------------------------
  // Login por telefone (simulado)
  // -------------------------------------------------------------
  const sendCode = () => {
    if (!credentialsSaved) {
      setCredentialsOpen(true);
      setFormMessage('Configure seu api_id e api_hash do Telegram para começar.');
      return;
    }
    const digits = phone.replace(/\D/g, '');
    if (digits.length < 10) {
      setFormMessage('Informe seu telefone com código do país e DDD (ex.: +55 11 99999-9999).');
      return;
    }
    setPhoneStep('code');
    setFormMessage('Solicitando código de verificação ao Telegram...');
    addLog('Login', `Solicitando login por telefone para ${phone.trim()} (número mascarado no Registro).`);
    schedule(() => {
      setFormMessage('Código enviado! Digite o código recebido no seu Telegram.');
      addLog('Login', 'Solicitando código de verificação: código enviado (demo: use 12345).');
    }, 700);
  };

  const confirmCode = () => {
    const digits = code.replace(/\D/g, '');
    if (digits.length < 4) {
      setFormMessage('Digite o código recebido no Telegram.');
      return;
    }
    addLog('Login', `code=${digits} (mascarado pelo LogSanitizer)`);
    setPhoneStep('done');
    setFormMessage('Código validado. Conectando à conta demo...');
    schedule(() => completeDemoLogin(CHANNEL_TITLE), 700);
  };

  const openMyTelegram = () => {
    window.open('https://my.telegram.org', '_blank', 'noopener,noreferrer');
    addLog('App', 'Abrindo my.telegram.org em nova aba.');
  };

  const qrBusy = qrStep === 'generating' || qrStep === 'waiting-scan' || qrStep === 'scanned';
  const qrCanConfirm = qrStep === 'waiting-scan';

  return (
    <div className="login-screen" style={{ maxWidth: 720 }}>
      <h1 className="login-title">
        Entrar no <span className="violet">Telegram</span>
      </h1>
      <p className="login-subtitle">
        Depois do login é tudo automático: o canal privado Armazenamento é criado na sua conta e a unidade de 1 PB é
        montada.
      </p>

      <div className="pill-bar">
        <div className="pill-track" role="tablist" aria-label="Modo de login">
          <button
            type="button"
            role="tab"
            aria-selected={mode === 'qr'}
            className={`pill${mode === 'qr' ? ' active' : ''}`}
            onClick={() => setMode('qr')}
          >
            QR Code
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={mode === 'phone'}
            className={`pill${mode === 'phone' ? ' active' : ''}`}
            onClick={() => setMode('phone')}
          >
            Telefone
          </button>
        </div>
        <button type="button" className="btn-link" onClick={() => setCredentialsOpen((v) => !v)}>
          Configurar API ID/Hash
        </button>
      </div>

      {credentialsOpen && (
        <div className="card">
          <div className="card-head tight" style={{ marginBottom: 12 }}>
            <h2 className="card-title" style={{ fontSize: 15 }}>
              Credenciais da API Telegram
            </h2>
            <button type="button" className="btn-link" onClick={openMyTelegram}>
              Obter grátis em my.telegram.org ↗
            </button>
          </div>

          <div className="form-grid-credentials">
            <div>
              <label className="field-label" htmlFor="api-id">
                API ID
              </label>
              <input
                id="api-id"
                className="input"
                inputMode="numeric"
                placeholder="Ex.: 12345678"
                value={apiId}
                onChange={(event) => setApiId(event.target.value)}
              />
              {fieldErrors.apiId && <div className="field-hint" style={{ color: 'var(--danger)' }}>{fieldErrors.apiId}</div>}
            </div>
            <div />
            <div>
              <label className="field-label" htmlFor="api-hash">
                API Hash (cifrado com DPAPI)
              </label>
              <input
                id="api-hash"
                className="input mono"
                placeholder="32 caracteres hexadecimais"
                value={apiHash}
                onChange={(event) => setApiHash(event.target.value)}
                spellCheck={false}
              />
              {fieldErrors.apiHash && (
                <div className="field-hint" style={{ color: 'var(--danger)' }}>
                  {fieldErrors.apiHash}
                </div>
              )}
            </div>
            <div />
            <button type="button" className="btn btn-primary" onClick={saveCredentials}>
              Salvar
            </button>
          </div>

          {credentialsSaved && (
            <p className="field-hint" style={{ marginTop: 10 }}>
              Credenciais salvas localmente: API ID {settings.apiId} · hash {maskHash(settings.apiHash)}.
            </p>
          )}
        </div>
      )}

      {mode === 'qr' && (
        <div className="card">
          <div className="qr-layout">
            <div className="qr-column">
              <div className="qr-box">
                {qrDataUrl ? (
                  <img src={qrDataUrl} alt="QR Code de login do Telegram (simulado)" />
                ) : (
                  <div className="qr-placeholder">
                    Clique em
                    <br />
                    Gerar QR Code
                  </div>
                )}
              </div>
              <button type="button" className="btn btn-primary btn-block" onClick={generateQr} disabled={qrBusy}>
                {qrBusy ? 'Gerando...' : 'Gerar QR Code'}
              </button>
              {qrStep === 'waiting-scan' && (
                <button type="button" className="btn btn-secondary btn-block" onClick={confirmQr}>
                  Simular leitura (demo)
                </button>
              )}
            </div>
            <div />
            <div className="qr-steps">
              <h3>Escaneie com o celular</h3>
              <div className="qr-step">
                <span className="num">1.</span>
                <span>Abra o Telegram no seu celular.</span>
              </div>
              <div className="qr-step">
                <span className="num">2.</span>
                <span>Vá em Configurações → Dispositivos → Conectar Desktop.</span>
              </div>
              <div className="qr-step">
                <span className="num">3.</span>
                <span>Aponte a câmera para o QR Code ao lado.</span>
              </div>
              <p className="qr-hint">{qrHint}</p>

              {show2fa && (
                <div className="qr-2fa">
                  <label className="field-label amber" htmlFor="qr-2fa">
                    Senha da Verificação em Duas Etapas (2FA)
                  </label>
                  <div className="inline-action">
                    <input
                      id="qr-2fa"
                      className="input"
                      type="password"
                      placeholder="Sua senha 2FA"
                      value={twoFactor}
                      onChange={(event) => setTwoFactor(event.target.value)}
                      onKeyDown={(event) => event.key === 'Enter' && submit2fa()}
                    />
                    <button type="button" className="btn btn-primary" onClick={submit2fa}>
                      Confirmar 2FA
                    </button>
                  </div>
                </div>
              )}
            </div>
          </div>
        </div>
      )}

      {mode === 'phone' && (
        <div className="card">
          <h2 className="card-title" style={{ fontSize: 16, marginBottom: 12 }}>
            Seu número
          </h2>

          <label className="field-label" htmlFor="phone">
            Seu número do Telegram (com DDD)
          </label>
          <div className="inline-action" style={{ marginBottom: 14 }}>
            <input
              id="phone"
              className="input"
              placeholder="+55 00 00000-0000"
              value={phone}
              onChange={(event) => setPhone(event.target.value)}
              onKeyDown={(event) => event.key === 'Enter' && sendCode()}
            />
            <button type="button" className="btn btn-primary" onClick={sendCode}>
              Enviar código
            </button>
          </div>

          {phoneStep !== 'idle' && (
            <div style={{ marginBottom: 14 }}>
              <label className="field-label" htmlFor="code">
                Código de verificação recebido no Telegram
              </label>
              <div className="inline-action">
                <input
                  id="code"
                  className="input"
                  inputMode="numeric"
                  placeholder="Digite os dígitos recebidos"
                  value={code}
                  onChange={(event) => setCode(event.target.value)}
                  onKeyDown={(event) => event.key === 'Enter' && confirmCode()}
                />
                <button type="button" className="btn btn-primary" onClick={confirmCode}>
                  Confirmar código
                </button>
              </div>
              <p className="field-hint" style={{ marginTop: 6 }}>
                Demo sem servidor Telegram: qualquer código com 4+ dígitos funciona.
              </p>
            </div>
          )}

          {phoneStep === 'done' && (
            <p className="field-hint" style={{ color: 'var(--violet)' }}>
              Tudo certo! Criando o canal privado e montando a unidade...
            </p>
          )}
        </div>
      )}

      <p className="form-status">{formMessage || 'Configure seu api_id e api_hash do Telegram para começar.'}</p>
      <p className="field-hint" style={{ marginTop: 14, color: '#6f6a8d' }}>
        Recreação web do TeleDisco (demo 100% no navegador) · nenhuma conexão real com o Telegram é feita.
      </p>
    </div>
  );
}
