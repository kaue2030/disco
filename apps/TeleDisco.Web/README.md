# TeleDisco Web — recreação funcional (demo)

Recriação **web** do app desktop **TeleDisco** (C# WPF, `src/TeleDisco.App`): o Telegram como HD virtual de **1 PB**.
O objetivo é reproduzir, no navegador, a **mesma interface** (*Obsidian Violet & Amber Gold*) e o **mesmo
comportamento observável** dos fluxos principais — sem backend e **sem conexão real com o Telegram**.

> ⚠️ **Isto é uma demo fiel, não o app de verdade.** Nada é enviado ao Telegram nem a nenhum servidor:
> login, canal privado, uploads e montagem de `T:` são simulados no navegador (estado em `localStorage`).
> Para o disco virtual real (WinFsp + rclone + MTProto) use o app desktop em `src/`.

---

## O que foi recriado 1:1

| Área | Origem no C# | O que a demo faz |
| --- | --- | --- |
| Paleta e layout | `App.xaml`, `MainWindow.xaml` | Sidebar fixa 210px, hero card, 4 KPIs, cards, pílulas, gradientes (violeta `#8B5CF6` → âmbar `#F59E0B`) |
| Logo vetorial | `TeleDiscoLogoTemplate` | Mesmo traçado SVG (infinito + aviãozinho) |
| Login | `LoginViewModel.cs` | Aba **QR Code** (QR real gerado com `qrcode`, token `tg://login?token=…`) e aba **Telefone** (envio de código + confirmação), credenciais `API ID`/`API Hash` com as mesmas validações |
| Unidade | `MainViewModel.cs` | `Armazenamento (T:)`, barra de uso, letra configurável `D:–Z:` (C: bloqueado), montar/desmontar, KPIs `1.482 arquivos · 28 pastas · 182,4 GB`, modo *Portátil* |
| Transferências | `TransferQueue.cs` | Fila com concorrência limitada, pausar/retomar, chunks de 1,9 GB, progresso, `FLOOD_WAIT` com retomada automática, retomada após "reabrir o app" |
| Sincronizar | `IndexRepository.cs`, captura 04 | Pastas sincronizadas, **explorador demo** (enviar/renomear/mover/criar pasta), lixeira segura **Fora da unidade** (trazer de volta / esvaziar), revisão do índice |
| Opções | `AppSettings.cs`, `DependencyManager.cs` | Montagem automática, iniciar com Windows, cache 1–500 GB, `TeleDisco-Cache` com bloqueio de loop na própria unidade, status WinFsp/rclone/WebDAV, conta e credenciais |
| Registro | `LogSanitizer.cs` | Log sanitizado: telefone, `api_hash`, OTPs, tokens, `Authorization`, e-mails e hex32 mascarados |
| Persistência | `AppPaths`, DPAPI | `localStorage` (índice, sessão, opções, fila e log sobrevivem ao F5) |

Formatadores e regras foram portados diretamente: `FormatBytes` (binário, `0.#` pt-BR → `182,4 GB`),
`NormalizeDriveLetter` (`^[D-Z]$`), `ChunkCount`, `ResolveEffectiveCacheDirectory`, `ValidateApiCredentials`, `LogSanitizer`.

O seed reproduz **exatamente** os números do README/capturas: **1.482 arquivos, 28 pastas, 182,4 GB**
(4.827 valores de bytes, deterministicamente semeados).

---

## Instalação (rodar aqui no sandbox/preview)

```bash
cd apps/TeleDisco.Web
npm install
npm run dev        # http://localhost:5173  (exposto em 0.0.0.0 para o preview)
```

Produção:

```bash
npm run build      # gera dist/
npm run preview    # serve o build em http://localhost:4173
```

### Requisitos

- **Node.js ≥ 20** (testado com Node 22 e npm 10).
- Sem variáveis de ambiente, sem serviços externos, sem chaves de API.

### Testes (100% offline)

```bash
npm test
```

- **20 testes** (`node:test`): 18 de domínio (`FormatBytes`, `LogSanitizer`, seed, índice, lixeira,
  renomear/mover, settings, credenciais, fila) + 2 smoke tests de UI com **jsdom** que montam o app real
  via Vite SSR e percorrem **login por telefone** e **login por QR (com 2FA)** até a unidade montada,
  navegando por todas as seções e verificando que segredos nunca aparecem no Registro.

---

## Como usar a demo

1. Abra o app: a tela **Entrar no Telegram** aparece.
2. **Configure API ID/Hash** com valores de teste (ex.: `12345678` / 32 hex) e clique **Salvar**.
   - `my.telegram.org` abre em nova aba, mas nenhuma credencial sai do navegador.
3. **QR Code** → **Gerar QR Code**. O QR é **de demonstração** (token `tg://login?token=…` fictício):
   o app do Telegram **não o reconhece** — a tela avisa isso e o login demo conclui sozinho em ~3 s
   (ou clique em **Entrar na conta demo** para entrar na hora).
   **Telefone** → número com DDD → **Enviar código** → qualquer código de 4+ dígitos → **Confirmar código**.
4. Com o login, o canal `Armazenamento` é "criado" e a unidade **`T:` de 1 PB** é montada automaticamente.
5. Em **Sincronizar** use o *explorador demo*: arraste arquivos, crie pasta, renomeie (✏️), mova (📂),
   apague (🗑️ → *Fora da unidade*) e **Trazer de volta**. **Buscar mudanças agora** sobe a revisão.
6. Em **Opções** teste o cache em outra unidade (`T:\` é recusado), limite 1–500 GB e *Limpar cache local*
   (bloqueado com a unidade montada, como no app). Alterne a letra em **Unidade → Letra**.
7. Em **Registro** clique **Testar sanitização**: senhas, telefones, `api_hash` e `Authorization`
   aparecem como `[REDACTED]` / `+55******4321`.
8. **Redefinir demo** (Opções) restaura o estado inicial.

Estado persistido (chaves `teledisco.web.*`): `settings`, `session`, `index`, `log`, `index::queue`,
`deps`. Nada é enviado pela rede.

---

## Limitações (o que a demo deliberadamente NÃO faz)

- Não fala MTProto: sem conta real, sem canal privado real, sem upload/download reais.
- Não monta disco: `T:` existe apenas como conceito visual (WPF + WinFsp + rclone são exclusivos do Windows).
- Não criptografa com DPAPI (no navegador as credenciais ficam em `localStorage`).
- Não há leitura/streaming de arquivos, nem `Range` HTTP real do WebDAV embutido.

## Estrutura

```
apps/TeleDisco.Web/
├── index.html                 # shell + meta tags
├── public/favicon.svg         # logo TeleDisco
├── vite.config.js             # host 0.0.0.0, allowedHosts p/ preview
├── src/
│   ├── main.jsx / App.jsx     # bootstrap + roteamento por seção
│   ├── store.jsx              # estado global (login, unidade, fila, índice, log)
│   ├── styles.css             # paleta e componentes (extraídos do App.xaml)
│   ├── components/            # Sidebar, Logo, LoginScreen, Unidade, Sincronizar, Opcoes, Registro
│   ├── domain/                # virtualIndex, settings, session, transferQueue (portes do C#)
│   └── lib/                   # format, logSanitizer, demoData (seed 1.482/28/182,4 GB), storage
└── test/                      # node:test — 18 de domínio + 2 smoke de UI (jsdom+Vite SSR)
```

## Próximos passos naturais

- Ligar o WebDAV real: um serviço Node/Kestrel que fale `PROPFIND`/`GET` com `Range` (o middleware
  existe em `src/TeleDisco.Core/WebDav/WebDavMiddleware.cs`) e montar via rclone em Linux (`rclone mount`).
- Substituir o `WTelegramBackend` simulado por um adaptador real (MTProto) mantendo a interface `ITelegramBackend`.
- CI: `npm ci && npm test && npm run build`.
