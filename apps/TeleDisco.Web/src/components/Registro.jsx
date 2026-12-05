import { useMemo, useState } from 'react';
import { useDisco } from '../store.jsx';

export default function Registro() {
  const { logs, clearLog, setStatus, addLog } = useDisco();
  const [copied, setCopied] = useState(false);

  const text = useMemo(
    () => logs.map((entry) => `[${entry.time}] [${entry.source}] ${entry.message}`).join('\n'),
    [logs],
  );

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setStatus('Registro copiado para a área de transferência.');
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1800);
    } catch {
      setStatus('Não foi possível copiar (permissão do navegador negada).');
    }
  };

  const runSanitizeDemo = () => {
    addLog(
      'App',
      'Teste LogSanitizer: api_hash=0123456789abcdef0123456789abcdef password=segredo123 +55 11 98765-4321 contato@exemplo.com Authorization: Basic dXNlcjpwYXNz',
    );
    setStatus('Linha de teste adicionada ao Registro (valores mascarados).');
  };

  return (
    <div>
      <div className="card-head" style={{ marginBottom: 16 }}>
        <h2 className="page-title" style={{ margin: 0 }}>
          Registro
        </h2>
        <div className="btn-row">
          <button type="button" className="btn btn-secondary" onClick={runSanitizeDemo}>
            Testar sanitização
          </button>
          <button type="button" className="btn btn-secondary" onClick={copy}>
            {copied ? 'Copiado ✓' : 'Copiar'}
          </button>
          <button type="button" className="btn btn-secondary" onClick={clearLog}>
            Limpar
          </button>
        </div>
      </div>

      <div className="log-card">
        {logs.length === 0 ? (
          <span className="log-line" style={{ color: 'var(--text-secondary)' }}>
            Nenhuma entrada no registro.
          </span>
        ) : (
          logs.map((entry, i) => (
            <span className="log-line" key={`${entry.at}-${i}`}>
              [{entry.time}] [<span className="src">{entry.source}</span>] {entry.message}
            </span>
          ))
        )}
      </div>

      <p className="field-hint" style={{ marginTop: 12 }}>
        Todos os valores sensíveis (telefones, api_hash, OTPs, tokens, senhas, Authorization, e-mails) são mascarados
        pelo LogSanitizer antes de chegar aqui — igual ao app desktop.
      </p>
    </div>
  );
}
