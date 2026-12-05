# TeleDisco Bridge — vincule sua conta real do Telegram

Bridge **MTProto real** (Node + [gramJS](https://github.com/gram-js/gramjs)) que:

1. autentica na **sua conta** com `api_id` + `api_hash` (telefone + código + 2FA, ou QR);
2. cria/reaproveita o canal privado **`Armazenamento`** (broadcast, sem username/invite);
3. publica um **índice** (`TELEDISCO-INDEX`) no canal;
4. expõe um **WebDAV em `127.0.0.1`** com Basic Auth aleatório por execução, como o
   `WebDavMiddleware` do app C#;
5. envia/baixa arquivos **reais** pelo Telegram (`put`/`get`).

> Isto é o caminho para **vincular sua conta de verdade** em Linux/macOS/servidor.
> No Windows com a unidade `T:` nativa, use o app WPF (`src/TeleDisco.App`).
> A demo web (`apps/TeleDisco.Web`) **não** vincula conta: é apenas a UI simulada.

> 🔐 **Nunca cole `api_hash`, código OTP ou senha 2FA no chat.** Digite-os só no terminal.

---

## Requisitos

- **Node.js ≥ 20**
- `api_id` + `api_hash` de <https://my.telegram.org> (API development tools, plataforma **Desktop**)
- Telefone no formato `+5511999999999`
- Saída TCP para os DCs do Telegram (`149.154.167.51:443`, `149.154.167.91:443`, …).
  Se sua rede bloqueia, use um MTProxy ou `TELEDISCO_WSS=1` (WebSocket).

## Instalação

```bash
cd tools/teledisco-bridge
npm install
```

## Passo a passo

```bash
# 1) credenciais (pergunta no terminal; o hash não aparece na tela)
node scripts/setup.mjs
#    ou sem interação:
TELEDISCO_API_ID=12345678 TELEDISCO_API_HASH=0123…cdef node scripts/setup.mjs

# 2) login REAL
node scripts/login.mjs           # telefone + código + 2FA (recomendado)
node scripts/login.mjs --qr      # QR Code (requer "qrcode-terminal"; escaneie com o app oficial)

# 3) canal privado "Armazenamento" + índice (varre até 2.000 mensagens)
node scripts/init-channel.mjs

# 4) WebDAV em 127.0.0.1 (imprime URL, usuário e senha desta execução)
node scripts/serve.mjs
#    para testar só o servidor, sem Telegram:
TELEDISCO_OFFLINE=1 node scripts/serve.mjs

# 5) arquivos reais
node scripts/put.mjs ./backup.zip "/Backups/2026-12-05.zip"
node scripts/ls.mjs /Backups
node scripts/get.mjs "/Backups/2026-12-05.zip" ./saida
```

Tudo fica em `~/.config/teledisco-bridge/` (ou `TELEDISCO_HOME`):

| Arquivo | Conteúdo | Modo |
| --- | --- | --- |
| `credentials.json` | `api_id` / `api_hash` | `600` |
| `telegram.session` | sessão MTProto (StringSession) | `600` |
| `channel.json` | id/título do canal privado | `600` |
| `webdav.json` | URL, porta e Basic Auth do WebDAV + `cinemaUrl`/`cinemaPort`/`cinemaAuth` | `600` |
| `index.json` | índice dos arquivos (`path`, `size`, `messageId`) | `600` |
| `staging/` | arquivos temporários de upload | `700` |

## Cinema — streaming da sua própria biblioteca

O `serve.mjs` sobe **dois** servidores: o WebDAV e o **Cinema** (streaming), e
grava as URLs em `webdav.json` (`url`, `cinemaUrl`). O Cinema é uma seção
separada da base, com player HTML5, e só lista vídeos **do seu índice**
(canal privado "Armazenamento") — nada de canais de terceiros.

```bash
node scripts/serve.mjs          # imprime também a URL do Cinema
```

Abra no navegador:

- `http://127.0.0.1:<porta>/__cinema/` → player servido pelo **WebDAV**
  (reaproveita o usuário/senha do WebDAV; `<video>` na mesma origem).
- `http://127.0.0.1:<cinemaPort>/` → player direto no servidor Cinema
  (usuário `cinema`, senha em `webdav.json` → `cinemaAuth`).

Rotas (ambas as portas):

| Rota | Resposta |
| --- | --- |
| `GET /` | player (lista de vídeos + `<video controls>`) |
| `GET /api/videos` | JSON `{videos, streaming}` |
| `GET /stream/<caminho>` | `200` completo · `206` parcial com `Content-Range` · `416` range inválido · `404` fora do índice · `501` sem Telegram |
| `HEAD /stream/<caminho>` | metadados (`Content-Length`, `Accept-Ranges: bytes`) |

O streaming é **real**: cada pedido vira um `client.iterDownload` do Telegram
com `offset`/`limit` (blocos de 1 MiB), então arrastar a barra do player pede
só o trecho necessário. Extensões aceitas: mp4, mkv, webm, mov, avi, m4v, wmv,
mpg/mpeg, ts.

Proteções: escuta só em `127.0.0.1`, Basic Auth aleatório por execução
(comparados com `timingSafeEqual`), `Origin` presente → `403`, índice
revalidado a cada pedido (só o que está na sua base é servido).

## Montar como pasta de rede

- **Linux:** `rclone config` → **WebDAV** → URL do `serve.mjs` → depois
  `rclone mount teledisco: /mnt/t --vfs-cache-mode writes`
  (ou `davfs2`/`gio mount dav://…`).
- **macOS:** Finder → **Ir → Conectar ao Servidor** → `http://127.0.0.1:<porta>`.
- **Windows:** **Este Computador → Mapear unidade de rede → `http://IP_DO_SERVIDOR:<porta>`**
  (ative o serviço *WebClient*; para expor fora do `127.0.0.1`, use um túnel SSH/VPN — **não** abra ao público).

## Segurança (igual ao app C#)

- WebDAV escuta **só `127.0.0.1`** por padrão; Basic Auth com senha aleatória de 32 bytes por execução,
  comparada em tempo constante.
- Requisições com header `Origin` são recusadas com **403** (CSRF/DNS rebinding).
- Nenhuma credencial é passada por linha de comando, log ou chat; arquivos ficam com modo `600`.
- O canal é privado (`broadcast: true`, sem `@username` e sem link de convite).

## Limitações

- **Sem cota virtual de 1 PB**: o Telegram limita por conta (≈4 GB grátis / 2 GB por arquivo não-Premium).
  Arquivos grandes são enviados inteiros (limite real do Telegram) — o chunking de 1,9 GB é do app WPF.
- Sem criptografia local DPAPI (use disco cifrado; os arquivos são `600`).
- `init-channel` varre até 2.000 mensagens; aumente `limit` em `scripts/init-channel.mjs` se necessário.
- O QR do `--qr` exige o app oficial para escanear; em servidor sem tela, prefira telefone.

## Problemas comuns

| Erro | Causa | Solução |
| --- | --- | --- |
| `API_ID_INVALID` / `API_ID_PUBLISHED_FLOOD` | `api_id` errado/público | crie um app próprio em my.telegram.org |
| `PHONE_NUMBER_INVALID` | falta DDI | use `+55…` |
| `PHONE_CODE_INVALID` | código errado/expirado | peça novo código |
| `SESSION_PASSWORD_NEEDED` | conta com 2FA | informe a senha 2FA |
| `FLOOD_WAIT_x` | limite do Telegram | aguarde `x` segundos |
| Timeout ao conectar | rede bloqueia DCs | MTProxy ou `TELEDISCO_WSS=1` |
| `Sessão inválida ou expirada` | sessão revogada | rode `node scripts/login.mjs` de novo |

## Testes

```bash
npm test   # 14 testes: paths/permissões, credenciais, WebDAV (auth, Origin,
           # PROPFIND, GET/Range, PUT/DELETE) e Cinema (Range, player, 416, 401, 501)
```
