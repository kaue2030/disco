#!/usr/bin/env node
// Grava api_id/api_hash em ~/.config/teledisco-bridge/credentials.json (modo 600).
// Uso: node scripts/setup.mjs            (pergunta no terminal, sem eco do hash)
//      TELEDISCO_API_ID=... TELEDISCO_API_HASH=... node scripts/setup.mjs
import { ensureDirs, paths } from '../src/paths.mjs';
import { saveCredentials, loadCredentials } from '../src/accounts.mjs';
import { ask, askSecret, mask, exitWith } from '../src/prompt.mjs';

const envId = process.env.TELEDISCO_API_ID;
const envHash = process.env.TELEDISCO_API_HASH;

let apiId = envId;
let apiHash = envHash;

if (!apiId) {
  process.stdout.write('TeleDisco Bridge — configuração da API do Telegram\n');
  process.stdout.write('Obtenha em https://my.telegram.org → API development tools\n\n');
  apiId = await ask('API ID (só números): ');
}
if (!apiHash) {
  apiHash = await askSecret('API Hash (32 hex, não aparece na tela): ');
}

apiId = Number(String(apiId).trim());
apiHash = String(apiHash || '').trim();

if (!Number.isInteger(apiId) || apiId <= 0) exitWith('API ID inválido: use apenas números (ex.: 12345678).');
if (!/^[0-9a-fA-F]{32}$/.test(apiHash)) exitWith('API Hash inválido: precisa ter exatamente 32 caracteres hexadecimais.');

const p = ensureDirs();
saveCredentials(apiId, apiHash);
const saved = loadCredentials();

process.stdout.write(`\n✔ Credenciais salvas em ${p.credentials} (modo 600)\n`);
process.stdout.write(`  API ID: ${saved.apiId}  ·  API Hash: ${mask(saved.apiHash)}\n`);
process.stdout.write('\nPróximo passo: node scripts/login.mjs\n');
