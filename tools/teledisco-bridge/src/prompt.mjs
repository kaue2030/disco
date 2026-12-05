// Perguntas no terminal sem eco (credenciais/OTP/2FA).
import readline from 'node:readline';

export function ask(question) {
  const rl = readline.createInterface({ input: process.stdin, output: process.stdout });
  return new Promise((resolve) => {
    rl.question(question, (answer) => {
      rl.close();
      resolve(answer.trim());
    });
  });
}

/** Lê uma linha sem eco (mascarada) — para senhas, OTP e api_hash. */
export function askSecret(question) {
  return new Promise((resolve) => {
    if (!process.stdin.isTTY) {
      resolve('');
      return;
    }
    const rl = readline.createInterface({ input: process.stdin, output: process.stdout, terminal: true });
    const stdout = process.stdout;
    rl.question(question, (answer) => {
      rl.close();
      stdout.write('\n');
      resolve(answer.trim());
    });
    // Sobrescreve a saída para não ecoar caracteres.
    rl._writeToOutput = (str) => {
      if (str.includes('\n')) stdout.write('\n');
    };
  });
}

export function mask(value, keep = 4) {
  const text = String(value || '');
  if (text.length <= keep) return '*'.repeat(text.length);
  return `${text.slice(0, 2)}${'*'.repeat(Math.max(4, text.length - keep - 2))}${text.slice(-2)}`;
}

export function exitWith(message, code = 1) {
  process.stderr.write(`\n${message}\n`);
  process.exit(code);
}
