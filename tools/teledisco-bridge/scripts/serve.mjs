#!/usr/bin/env node
// Sobe o WebDAV real em 127.0.0.1 (Basic Auth aleatório por execução).
// Uso: node scripts/serve.mjs [--port 8080]
import { ensureDirs, paths } from '../src/paths.mjs';
import { connectAuthenticated, displayName } from '../src/accounts.mjs';
import { ensureStorageChannel, loadIndex } from '../src/storage.mjs';
import { startWebDav, newAuth } from '../src/webdav.mjs';
import { exitWith } from '../src/prompt.mjs';

ensureDirs();

const portArgIndex = process.argv.indexOf('--port');
const port = portArgIndex > -1 ? Number(process.argv[portArgIndex + 1]) : 0;
const offline = process.env.TELEDISCO_OFFLINE === '1';

let client = null;
let me = null;
let entity = { title: 'Armazenamento (modo offline)' };

if (offline) {
  process.stdout.write('MODO OFFLINE (TELEDISCO_OFFLINE=1): WebDAV servindo apenas o índice local, sem Telegram.\n');
} else {
  try {
    client = await connectAuthenticated();
    me = await client.getMe();
    ({ entity } = await ensureStorageChannel(client));
  } catch (error) {
    exitWith(
      `Não foi possível conectar ao Telegram: ${error.message}\n\n` +
        'Rode primeiro, em ordem:\n  1) node scripts/setup.mjs\n  2) node scripts/login.mjs\n  3) node scripts/init-channel.mjs\n\n' +
        'Para testar só o WebDAV/local: TELEDISCO_OFFLINE=1 node scripts/serve.mjs',
    );
  }
}
const index = loadIndex();

const auth = newAuth();
const log = (message) => process.stdout.write(`[webdav] ${message}\n`);
const { url, cinemaUrl, cinemaAuth } = await startWebDav({ auth, client, channel: client ? entity : null, port, log });

process.stdout.write(`
TeleDisco Bridge — WebDAV ativo
  Conta     : ${me ? displayName(me) : '— (offline)'}
  Canal     : ${entity.title || 'Armazenamento'}
  Arquivos  : ${(index.files || []).length}
  URL       : ${url}/
  Usuário   : ${auth.username}
  Senha     : ${auth.password}
  Cinema    : ${url}/__cinema/  (mesmas credenciais)
  Cinema alt: ${cinemaUrl}/  (usuário ${cinemaAuth.username})
  Senha alt : ${cinemaAuth.password}
  PID       : ${process.pid}

Conectar:
  • Linux : rclone config → WebDAV → URL ${url} (vendor other)  →  rclone mount teledisco: /mnt/t --vfs-cache-mode writes
  • macOS : Finder → Ir → Conectar ao Servidor → ${url}
  • Windows: Este Computador → Mapear unidade de rede → ${url}  (ative o serviço "WebClient")

Credenciais desta execução ficam em ${paths().webdav} (modo 600).
Player do Cinema: ${url}/__cinema/  ·  Streaming real por HTTP Range (Telegram).
Ctrl+C encerra e desconecta a sessão.
`);

const shutdown = async () => {
  process.stdout.write('\nEncerrando...\n');
  await client?.disconnect().catch(() => {});
  process.exit(0);
};
process.on('SIGINT', shutdown);
process.on('SIGTERM', shutdown);
