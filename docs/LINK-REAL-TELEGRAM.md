# Vincular sua conta real do Telegram ao TeleDisco

Este guia é para quem tem **`api_id` + `api_hash`** e quer o `Armazenamento (T:)` ligado **à sua conta de verdade**
(MTProto). Existem dois caminhos reais; um deles roda aqui no sandbox, o outro é o app Windows completo.

> ⚠️ **A demo web (`apps/TeleDisco.Web`) nunca vai vincular sua conta.** Ela não fala MTProto: o QR é fictício e o
> login é simulado. Para vincular de verdade use o **bridge** (Linux, abaixo) ou o **app WPF** (Windows).

> 🔐 **Nunca cole seu `api_hash`, código OTP ou senha 2FA no chat.** Eles são digitados apenas no terminal do bridge
> ou na janela do app — aqui no chat, não.

---

## Qual caminho escolher?

| | Bridge headless (Node + gramJS) | App WPF TeleDisco |
| --- | --- | --- |
| Onde roda | Linux/macOS/servidor (aqui no sandbox também) | Windows 10/11 x64 |
| Login real | Telefone + código + 2FA **ou** QR (com app oficial) | Telefone + código + 2FA **ou** QR |
| Disco `T:` no Explorer | ❌ mostra como **WebDAV/pasta** de rede (ou `rclone mount` no Linux) | ✅ unidade `T:` nativa (WinFsp + rclone) |
| Arquivos > 1,9 GB | enviados inteiros (limite real do Telegram) | fatiados em chunks e remontados |
| Índice/lixeira/UI | WebDAV + CLI | UI completa (já recriada na web em modo demo) |

Se você **está no Windows e quer o `T:` no Explorador**, o caminho é o app WPF (seção 3).
Se você quer **vincular a conta e ver os arquivos agora** (deste ambiente ou do seu PC/Mac), use o bridge.

---

## 1) Preparar as credenciais (my.telegram.org)

1. Abra <https://my.telegram.org> → **API development tools**.
2. Crie (ou abra) um app com plataforma **Desktop**.
3. Copie `api_id` (número) e `api_hash` (32 caracteres hex).
4. Tenha o telefone no formato internacional: `+55 11 99999-9999`.
5. Se sua conta tiver **2FA**, tenha a senha em mãos.

O bridge salva a sessão em `~/.config/teledisco-bridge/` (arquivo com permissão `600`) e as
credenciais em `credentials.json` com o mesmo cuidado. **Nada vai para o chat.**

---

## 2) Bridge headless (Linux/macOS/sandbox) — vincula a conta de verdade

O bridge usa [gramJS](https://github.com/gram-js/gramjs) (MTProto em Node) e expõe um **WebDAV** em `127.0.0.1`
com Basic Auth, igual ao `WebDavMiddleware` do C#.

```bash
cd tools/teledisco-bridge
npm install

# 1. grava api_id/api_hash (pede no terminal, sem echo)
node scripts/setup.mjs

# 2. login real: telefone + código + 2FA (ou --qr com o app oficial)
node scripts/login.mjs

# 3. cria/reaproveita o canal privado "Armazenamento" e publica o índice
node scripts/init-channel.mjs

# 4. sobe o WebDAV (Basic Auth aleatório, escuta só 127.0.0.1)
node scripts/serve.mjs
#   → imprime a URL e o usuário/senha desta execução

# 5. enviar/baixar arquivos
node scripts/put.mjs ./meu-backup.zip
node scripts/get.mjs "/Documentos/Contrato.pdf" ./saida/
node scripts/ls.mjs /
```

Montar como pasta/驱动器:

- **Linux:** `rclone mount teledisco: /mnt/t --vfs-cache-mode writes` (configure o remote WebDAV com a URL/credenciais
  impressas pelo `serve.mjs`), ou simplesmente `davfs2`/`gio mount dav://…`.
- **macOS:** Finder → **Ir → Conectar ao Servidor** → `http://127.0.0.1:<porta>`.
- **Windows:** **Este Computador → Mapear unidade de rede → `http://SEU_PC:<porta>`** (o Windows monta WebDAV
  nativamente; se pedir HTTP sem TLS, ative o serviço *WebClient*).

> O bridge **não** finge 1 PB: o WebDAV informa o espaço real usado. No app WPF a cota virtual de 1 PB é do rclone/WinFsp.

---

## 3) App WPF completo (Windows) — unidade `T:` nativa

```powershell
git clone https://github.com/kaue2030/disco
cd disco
dotnet build TeleDisco.sln -c Release          # .NET SDK 8/10/11 (ajuste o TargetFramework se precisar)
dotnet test  TeleDisco.sln -c Release          # 40 testes offline

# usar já compilado a partir da pasta do projeto:
dotnet run --project src/TeleDisco.App -c Release

# ou gerar o portátil autocontido (exe único + rclone embutido + zip):
powershell -ExecutionPolicy Bypass -File .\publish-portable.ps1
# → dist\TeleDisco-Portatil\TeleDisco.exe  e  dist\TeleDisco-Portatil.zip
```

Depois, no app: **Configurar API ID/Hash** → cole `api_id`/`api_hash` → **Salvar**.
- **QR Code** → o app pede ao Telegram um token de login real (`ExportLoginToken`) e renova a cada ~30 s.
  No celular: **Configurações → Dispositivos → Conectar Desktop** → escaneie → confirme 2FA se pedir.
- **Telefone** → número → código que chega no próprio Telegram → 2FA.

O QR do app WPF **é aceito pelo Telegram** porque vem do servidor com o seu `api_id`. Se o antivírus/rede
bloquear, permita o `TeleDisco.exe` (DC do Telegram: `149.154.167.51:443`, `149.154.167.91:443`, etc.).

O app **não detecta o QR automaticamente** (ao contrário do original): depois de escanear, conclua em
**Opções → Conta e dados** e a unidade monta. Se ficar "aguardando", cancele e use **Telefone**.

---

## Problemas comuns

| Sintoma | Causa | Solução |
| --- | --- | --- |
| `PHONE_NUMBER_INVALID` | número sem DDI | use `+55…` |
| `API_ID_INVALID` / `API_ID_PUBLISHED_FLOOD` | `api_id` errado ou "público" demais | crie um app em my.telegram.org só para você |
| `SESSION_PASSWORD_NEEDED` | conta tem 2FA | informe a senha 2FA quando pedir |
| QR "não reconhecido" no celular | QR da **demo web** (fictício) | use o app WPF ou o bridge com `--qr`/telefone |
| `FLOOD_WAIT_x` | limite do Telegram | espere `x` segundos (o app pausa sozinho) |
| WebDAV não abre no Windows | HTTP sem TLS / serviço WebClient parado | habilite *WebClient* ou use `https` |
| Rede sem acesso ao Telegram | firewall/proxy | libere `*.telegram.org` + DCs ou use WSS/MTProxy |

---

## O que **não** fazer

- ❌ Colar `api_hash`, código ou senha 2FA no chat/em sites.
- ❌ Postar o `api_hash` em repositório público (qualquer um assume sua conta).
- ❌ Usar o `api_id` de um app "compartilhado" da internet (`API_ID_PUBLISHED_FLOOD`).
