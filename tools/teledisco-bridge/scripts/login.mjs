#!/usr/bin/env node
// Login real no Telegram via MTProto (gramJS). Salva a sessão localmente.
// Uso:
//   node scripts/login.mjs            → telefone + código + 2FA (recomendado no sandbox/servidor)
//   node scripts/login.mjs --qr       → QR Code (precisa do app oficial para escanear)
import { ensureDirs, paths } from '../src/paths.mjs';
import { loadCredentials, createClient, saveCurrentSession, displayName } from '../src/accounts.mjs';
import { ask, askSecret, exitWith } from '../src/prompt.mjs';

const useQr = process.argv.includes('--qr');
ensureDirs();

const creds = loadCredentials();
if (!creds) exitWith('Credenciais ausentes. Rode primeiro: node scripts/setup.mjs');

const client = createClient({ retries: 2 });

function redact(text) {
  return String(text || '')
    .replace(/\+?\d[\d\s().-]{7,}\d/g, '+** ***** ****')
    .replace(/\b[0-9a-f]{32}\b/gi, '[HASH]');
}

process.stdout.write(`TeleDisco Bridge — login real (${useQr ? 'QR Code' : 'telefone'})\n`);
process.stdout.write(`Sessão será salva em ${paths().session} (modo 600). Nada sai deste computador.\n\n`);

try {
  await client.connect();

  if (useQr) {
    process.stdout.write('Gerando QR Code no terminal... No celular: Configurações → Dispositivos → Conectar Desktop.\n');
    process.stdout.write('(Se o terminal não desenhar o QR, use o login por telefone sem --qr.)\n\n');
    await client.signInUserWithQrCode(
      { apiId: creds.apiId, apiHash: creds.apiHash },
      {
        qrCode: async ({ token, expires }) => {
          const url = `tg://login?token=${token.toString('base64url')}`;
          const qrcodeTerminal = await import('qrcode-terminal').catch(() => null);
          if (qrcodeTerminal) {
            qrcodeTerminal.default.generate(url, { small: true });
          } else {
            process.stdout.write(`URL de login (expira ${new Date(expires).toISOString()}): ${url}\n`);
          }
          process.stdout.write(`Aguardando leitura... (renova a cada ${Math.max(1, Math.round((expires - Date.now()) / 1000))}s)\n`);
        },
        password: async () => askSecret('Senha 2FA: '),
        onError: (error) => process.stderr.write(`  aviso: ${redact(error.message)}\n`),
      },
    );
  } else {
    const phone = await ask('Telefone no formato internacional (+55 11 99999-9999): ');
    if (!/^\+?\d{10,15}$/.test(phone.replace(/[\s()-]/g, ''))) {
      exitWith('Telefone inválido. Use o formato +5511999999999.');
    }
    await client.start({
      phoneNumber: async () => phone,
      password: async () => askSecret('Senha 2FA (se a conta tiver): '),
      phoneCode: async () => askSecret('Código recebido no Telegram: '),
      onError: (error) => process.stderr.write(`  aviso: ${redact(error.message)}\n`),
    });
  }

  const me = await client.getMe();
  await saveCurrentSession(client);
  process.stdout.write(`\n✔ Conectado como ${displayName(me)}\n`);
  process.stdout.write(`  Sessão salva em ${paths().session}\n`);
  process.stdout.write('\nPróximo passo: node scripts/init-channel.mjs\n');
} catch (error) {
  exitWith(
    `Falha no login: ${redact(error.message)}\n` +
      'Se aparecer FLOOD_WAIT_x, aguarde x segundos. Se aparecer PHONE_NUMBER_INVALID, use o formato +55…',
  );
} finally {
  await client.disconnect().catch(() => {});
  process.exit(0);
}
