# TeleDisco — Telegram como HD Virtual no Windows (1 PB)

![Unidade Virtual Armazenamento (T:)](docs/screenshots/01-unidade.png)

O **TeleDisco** é um aplicativo desktop open-source para Windows 10/11 (64-bit) que transforma um **canal privado da sua própria conta do Telegram** em uma unidade de disco local legível no Explorador de Arquivos (ex.: **`Armazenamento (T:)`** com capacidade virtual de **1 PB**), sem servidores intermediários e 100% auditável.

> **Versão portátil pronta para usar:** baixe `TeleDisco-Portatil.zip` na aba [**Releases**](https://github.com/phelipedel/teledisco/releases) — não precisa instalar `.NET` nem configurar `rclone`.

---

## Principais Funcionalidades

* **Unidade virtual legível no Windows Explorer (`Armazenamento (T:)`):** arraste e solte arquivos/pastas, renomeie, mova e abra fotos, PDFs ou vídeos sob demanda (streaming via `HTTP Range`) em qualquer programa do Windows.
* **Capacidade virtual de 1 Petabyte (`1 PB` / `1 PiB`):** configurada tanto no `rclone` (`--vfs-disk-space-total-size 1P`) quanto nos headers WebDAV (`DAV:quota-used-bytes` / `DAV:quota-available-bytes`).
* **Conexão direta com o Telegram (MTProto via `WTelegramClient`):** sem servidor de terceiros. Cada usuário conecta na própria conta (QR Code ou Telefone + Código + 2FA) e guarda seus dados no próprio canal privado **`Armazenamento`**.
* **Arquivos sem limite de tamanho:**
  * Arquivos **≤ 1,9 GB** sobem inteiros com nome original (continuam legíveis e baixáveis diretamente no app do Telegram no celular/PC).
  * Arquivos **> 1,9 GB** são divididos automaticamente em partes (chunks) e remontados de forma transparente na leitura com suporte a `Range` cruzando múltiplos chunks.
* **100% Portátil (`win-x64` self-contained):** executável único com `rclone.exe` oficial (SHA-256 verificado) embutido e pasta `dados\` ao lado do `.exe`. Funciona em qualquer PC Windows 10/11 64-bit sem instalar runtime `.NET`.
* **Local do cache configurável em outra unidade:** escolha outra unidade física (ex.: `D:\` ou HD externo) em **Opções** para não ocupar espaço no disco `C:`. O app isola automaticamente dentro de `TeleDisco-Cache` e bloqueia loops na unidade virtual.
* **Leve em segundo plano (~33 MB de RAM):** minimizar (`_`) ou fechar (`X`) recolhe o app para a bandeja do sistema (1 clique com o botão esquerdo traz de volta), compactando o heap e liberando páginas ociosas de memória ao Windows.
* **Inicialização com o Windows & Auto-Montagem:** opção nativa para iniciar minimizado na bandeja (`--minimized`) via `HKCU\...\Run` e montar a unidade `T:\` automaticamente assim que conectar.
* **Proteção contra bloqueio e perda de dados:**
  * Staging local seguro até confirmação no Telegram (se o PC desligar no meio, retoma sozinho ao reabrir).
  * Fila com concorrência limitada (1–2 uploads simultâneos), pausa automática em `FLOOD_WAIT` e cooldown no pin do índice.
  * **Lixeira Segura (`Fora da unidade`):** apagar um arquivo no Explorer move apenas no índice, preservando a mensagem original no Telegram até você esvaziar (com botão **Trazer de volta**).
  * **Reconstruir Índice:** varre o histórico do canal privado para recuperar a árvore de arquivos em caso de emergência ou troca de PC.

---

## Telas do Aplicativo

### 1. Login por QR Code ou Telefone
| Login via QR Code | Login via Telefone + 2FA |
| :---: | :---: |
| ![Login QR Code](docs/screenshots/02-login-qr.png) | ![Login Telefone](docs/screenshots/03-login-telefone.png) |

### 2. Unidade Virtual e Transferências
![Tela Unidade](docs/screenshots/01-unidade.png)

### 3. Sincronização, Pastas e Lixeira Segura (`Fora da unidade`)
![Tela Sincronizar](docs/screenshots/04-sincronizar.png)

### 4. Opções (Cache em outra unidade, Inicialização e Dependências)
![Tela Opções](docs/screenshots/05-opcoes.png)

### 5. Registro de Atividades (Logs Sanitizados)
![Tela Registro](docs/screenshots/06-registro.png)

---

## Como Funciona por Dentro (Arquitetura)

```mermaid
flowchart LR
    Explorer["Windows Explorer (T:\)"] --> WinFsp["WinFsp + rclone mount\n(1 PB virtual, cache configurável)"]
    WinFsp -->|HTTP WebDAV 127.0.0.1\nBasic Auth 256-bit| Kestrel["TeleDisco WebDAV Server\n(Staging + HTTP Range 206)"]
    Kestrel --> Core["TeleDisco.Core\n(IndexRepository + ChunkedStream + TransferQueue)"]
    Core -->|MTProto Direto\nWTelegramClient| Telegram["Canal Privado no Telegram\n(Armazenamento)"]
```

### Estrutura do Repositório

```text
teledisco/
├── TeleDisco.sln
├── publish-portable.ps1              # Gera TeleDisco.exe portátil + rclone SHA-256 + ZIP
├── docs/screenshots/                 # Prints das telas
├── src/
│   ├── TeleDisco.Core/               # Engine MTProto, Índice, Chunking, Fila, WebDAV Kestrel, Mount
│   │   ├── Config/                   # AppPaths (portátil), AppSettings, DPAPI, LogSanitizer LGPD
│   │   ├── Models/                   # VirtualIndex, VirtualFile, FileChunkRef, TrashEntry, Jobs
│   │   ├── Storage/                  # ITelegramBackend, WTelegramBackend, IndexRepository, ChunkedStreamService, TransferQueue
│   │   ├── WebDav/                   # WebDavServer (127.0.0.1), WebDavMiddleware, WebDavXmlBuilder
│   │   └── Mount/                    # DependencyManager, RcloneObscure (AES-256-CTR), RcloneMountManager
│   └── TeleDisco.App/                # Interface WPF (Obsidian Violet & Amber Gold) + Bandeja (NotifyIcon)
│       ├── Assets/TeleDisco.ico      # Ícone multi-resolução (16px–256px)
│       ├── Services/TrayService.cs
│       └── ViewModels/               # MainViewModel, LoginViewModel, TransfersViewModel
└── tests/
    └── TeleDisco.Tests/              # 40 testes xUnit (100% offline com FakeTelegramBackend e TestServer)
```

---

## Recreação Web (demo funcional)

Além do app desktop, o repositório inclui uma **recreação web funcional** da interface e dos fluxos do TeleDisco
em [`apps/TeleDisco.Web`](apps/TeleDisco.Web/README.md): React + Vite, tema *Obsidian Violet & Amber Gold* idêntico,
login QR/Telefone, unidade `T:` de 1 PB, fila de transferências com `FLOOD_WAIT`, lixeira segura, opções e registro
sanitizado e a seção **Cinema** (streaming da própria biblioteca) — 100% no navegador (demo, **sem conexão
real com o Telegram**), com 22 testes automatizados.

```bash
cd apps/TeleDisco.Web
npm install
npm run dev      # preview em http://localhost:5173
npm test         # 22 testes (domínio + smoke tests de UI, incl. Cinema)
```

> ⚠️ A demo web **não vincula sua conta**: o QR é fictício e o login é simulado. Veja
> [Vincular sua conta real](#vincular-sua-conta-real-do-telegram).
>
> 🎬 A seção **Cinema** da demo reproduz vídeos soltos no navegador. Para streaming **real** do seu canal
> (HTTP Range sobre o Telegram, sem baixar o arquivo inteiro), use o bridge:
> [`tools/teledisco-bridge`](tools/teledisco-bridge/README.md#cinema--streaming-da-sua-própria-biblioteca).

---

## Vincular sua conta real do Telegram

A demo web **não** conecta no Telegram. Para vincular **sua conta de verdade** (`api_id` + `api_hash`):

* **Linux/macOS/servidor:** use o **bridge MTProto real** em [`tools/teledisco-bridge`](tools/teledisco-bridge/README.md)
  (`npm install` → `setup` → `login` → `init-channel` → `serve`), que cria o canal privado e expõe WebDAV em `127.0.0.1`.
* **Windows com unidade `T:` nativa:** compile o app WPF (veja abaixo) e use **Configurar API ID/Hash → QR/Telefone**.

Guia completo (passo a passo, segurança e solução de erros): [`docs/LINK-REAL-TELEGRAM.md`](docs/LINK-REAL-TELEGRAM.md).

---

## Como Usar (Versão Portátil)

1. Baixe e extraia **`TeleDisco-Portatil.zip`** em qualquer pasta com permissão de escrita (ex.: `C:\TeleDisco` ou pendrive).
2. Execute **`TeleDisco.exe`**.
   * Se o computador ainda não tiver o driver **WinFsp**, abra **Opções** → **Instalar WinFsp** (ou baixe em [winfsp.dev](https://winfsp.dev)). O `rclone.exe` já vem embutido em `bin\rclone.exe`.
3. Obtenha gratuitamente seu **`API ID`** e **`API Hash`** no portal oficial do Telegram:
   * Acesse [https://my.telegram.org](https://my.telegram.org) e entre com seu número (`+55...` — o código chega dentro do próprio app do Telegram).
   * Vá em **API development tools**, crie um app com plataforma **Desktop** e copie `api_id` e `api_hash`.
4. Cole no TeleDisco, clique em **Salvar** e faça login escaneando o **QR Code** (ou por **Telefone + 2FA**).
5. Pronto! O canal privado **`Armazenamento`** é criado na sua conta e a unidade **`Armazenamento (T:)`** de **1 PB** é montada automaticamente.

---

## Segurança, Privacidade & LGPD

* **Sem servidor intermediário:** tráfego direto do seu PC para os servidores oficiais do Telegram (MTProto).
* **Canal 100% privado:** criado via `Channels_CreateChannel(broadcast: true)` sem `@username` e sem links de convite — apenas você tem acesso.
* **Credenciais e sessão cifradas (Windows DPAPI):** `credentials.dpapi` e `telegram.session.dpapi` usam `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)`. Se a pasta portátil for copiada para outro computador, a sessão não pode ser decifrada.
* **WebDAV blindado em loopback:** Kestrel escuta exclusivamente em `127.0.0.1` (porta livre efêmera), exige `Authorization: Basic` com token aleatório de 256 bits por execução comparado em tempo constante (`CryptographicOperations.FixedTimeEquals`), valida header `Host` e rejeita qualquer requisição contendo `Origin` (`403 Forbidden`, bloqueando CSRF/DNS rebinding).
* **Zero segredos em linha de comando ou logs:** a senha do `rclone` é obscurecida via AES-256-CTR em memória e passada exclusivamente por variável de ambiente (`RCLONE_WEBDAV_PASS`); `LogSanitizer` mascara telefones, `api_hash`, OTPs, tokens e senhas antes de gravar logs.

---

## Boas Práticas e Limitações

* **Ideal para:** backups compactados (`.zip`, `.rar`, `.backup` de `pg_dump`), fotos, vídeos, documentos, cursos e instaladores.
* **Não indicado para:** pasta ativa de bancos de dados (`PGDATA` do PostgreSQL, SQLite em escrita intensa) ou jogos instalados — use armazenamento local para escrita aleatória e envie backups compactados para `T:\`.
* **Pastas com milhares de arquivos minúsculos:** como o Telegram aplica limite por quantidade de mensagens (`FLOOD_WAIT`), compacte pastas de código/bibliotecas (ex.: `node_modules`, `site-packages`) em um único `.zip` antes de enviar.
* **Regra de ouro de backup:** nunca mantenha sua única cópia de arquivos insubstituíveis apenas no Telegram. Ative a verificação em duas etapas (2FA) e aumente o prazo de auto-exclusão por inatividade da sua conta.

---

## Compilar, Testar e Gerar o Portátil

Requisitos: **.NET SDK** (`.NET 11 preview` ou ajuste o `TargetFramework` para `net8.0-windows` / `net10.0-windows` se preferir LTS).

```powershell
# Compilar solução em Release
dotnet build TeleDisco.sln -c Release

# Rodar todos os 40 testes automatizados (100% offline, sem conta Telegram)
dotnet test TeleDisco.sln -c Release

# Gerar pacote portátil autocontido (dist/TeleDisco-Portatil + dist/TeleDisco-Portatil.zip)
powershell -ExecutionPolicy Bypass -File .\publish-portable.ps1
```

---

## Análise e ideias de evolução

Análise técnica do motor (estado real, lacunas verificadas no código) e propostas priorizadas — incluindo o
que seria **único** frente a outros "Telegram como drive" (Time Machine por revisões, cifrado E2E real,
verificação Merkle/anti-bit-rot, relay P2P em LAN): [`docs/IDEAS.md`](docs/IDEAS.md).

---

## Licença

Distribuído sob a licença **MIT**. Veja [LICENSE](LICENSE) para mais detalhes.
