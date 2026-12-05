// Smoke test de UI: monta o app real (React + store) em DOM jsdom,
// faz login por telefone simulado e verifica a unidade montada.
import test from 'node:test';
import assert from 'node:assert/strict';
import { JSDOM } from 'jsdom';

const dom = new JSDOM('<!doctype html><html><body><div id="root"></div></body></html>', {
  url: 'https://teledisco.local/',
  pretendToBeVisual: true,
});

globalThis.window = dom.window;
globalThis.document = dom.window.document;
Object.defineProperty(globalThis, 'navigator', { value: dom.window.navigator, configurable: true });
globalThis.HTMLElement = dom.window.HTMLElement;
globalThis.Event = dom.window.Event;
globalThis.MouseEvent = dom.window.MouseEvent;
globalThis.Node = dom.window.Node;
globalThis.getComputedStyle = dom.window.getComputedStyle;

const { createServer } = await import('vite');
const { createElement, act } = await import('react');
const { createRoot } = await import('react-dom/client');

// Vite transforma JSX/ESM em tempo de teste (mesmo pipeline do dev server).
const viteServer = await createServer({
  configFile: false,
  root: new URL('..', import.meta.url).pathname,
  server: { middlewareMode: true, hmr: false },
  appType: 'custom',
  logLevel: 'silent',
});
const { default: App } = await viteServer.ssrLoadModule('/src/App.jsx');
const { DiscoProvider } = await viteServer.ssrLoadModule('/src/store.jsx');

globalThis.IS_REACT_ACT_ENVIRONMENT = true;

function setNativeValue(element, value) {
  const descriptor = Object.getOwnPropertyDescriptor(element.constructor.prototype, 'value');
  descriptor?.set?.call(element, value);
  element.dispatchEvent(new dom.window.Event('input', { bubbles: true }));
}

function clickText(root, selector, text) {
  const candidate = [...root.querySelectorAll(selector)].find((el) => el.textContent.trim().includes(text));
  assert.ok(candidate, `Elemento ${selector} com texto '${text}' não encontrado`);
  candidate.dispatchEvent(new dom.window.MouseEvent('click', { bubbles: true }));
  return candidate;
}

const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

test('fluxo completo: credenciais → login por telefone → unidade montada', async () => {
  const container = document.getElementById('root');
  const root = createRoot(container);

  await act(async () => {
    root.render(createElement(DiscoProvider, null, createElement(App)));
  });

  // 1. Tela de login
  assert.match(container.textContent, /Entrar no/);
  assert.match(container.textContent, /Telegram/);

  // 2. Preencher credenciais e salvar
  const apiIdInput = container.querySelector('#api-id');
  const apiHashInput = container.querySelector('#api-hash');
  assert.ok(apiIdInput && apiHashInput, 'campos de credenciais presentes');
  await act(async () => {
    setNativeValue(apiIdInput, '12345678');
    setNativeValue(apiHashInput, '0123456789abcdef0123456789abcdef');
  });
  await act(async () => {
    clickText(container, 'button', 'Salvar');
  });
  const storedSettings = JSON.parse(dom.window.localStorage.getItem('teledisco.web.settings.v1'));
  assert.equal(storedSettings.apiId, '12345678');
  assert.equal(storedSettings.apiHash, '0123456789abcdef0123456789abcdef');

  // 3. Mudar para login por telefone
  await act(async () => {
    clickText(container, 'button', 'Telefone');
  });
  assert.match(container.textContent, /Seu número/);

  const phoneInput = container.querySelector('#phone');
  await act(async () => {
    setNativeValue(phoneInput, '+55 11 99999-9999');
  });
  await act(async () => {
    clickText(container, 'button', 'Enviar código');
  });
  assert.match(container.textContent, /Código de verificação recebido no Telegram/);

  const codeInput = container.querySelector('#code');
  await act(async () => {
    setNativeValue(codeInput, '12345');
  });
  await act(async () => {
    clickText(container, 'button', 'Confirmar código');
  });

  // Espera o login simulado concluir (setTimeout interno de 700ms + login).
  await act(async () => {
    await wait(1200);
  });

  // 4. Autenticado: sidebar com as 4 seções + conta + unidade montada automaticamente
  const text = container.textContent;
  for (const section of ['Unidade', 'Sincronizar', 'Opções', 'Registro']) {
    assert.match(text, new RegExp(section));
  }
  assert.match(text, /Conectado como/);
  assert.match(text, /Usuário Demo/);
  assert.match(text, /Armazenamento \(T:\)/);
  assert.match(text, /1\.482/);
  assert.match(text, /182,4 GB/);
  assert.match(text, /1 PB disponível/);

  // 5. Sessão persistida no localStorage
  const session = JSON.parse(dom.window.localStorage.getItem('teledisco.web.session.v1'));
  assert.equal(session.authenticated, true);
  assert.equal(session.account.displayName, 'Usuário Demo');

  // 6. Navegar para Sincronizar: pastas raiz + lixeira
  await act(async () => {
    clickText(container, '.nav-item', 'Sincronizar');
  });
  const syncText = container.textContent;
  assert.match(syncText, /Pastas na unidade/);
  assert.match(syncText, /Projetos/);
  assert.match(syncText, /Fora da unidade/);
  assert.match(syncText, /Trazer de volta/);
  assert.match(syncText, /2 arquivos fora da unidade/);

  // 7. Registro contém entradas sanitizadas (telefone mascarado)
  await act(async () => {
    clickText(container, '.nav-item', 'Registro');
  });
  const logText = container.textContent;
  assert.match(logText, /Registro/);
  assert.match(logText, /\*\*\*\*\*\*9999|\[REDACTED\]/);
  assert.ok(!logText.includes('0123456789abcdef0123456789abcdef'), 'api_hash nunca aparece no log');

  // 8. Opções: cache padrão e dependências
  await act(async () => {
    clickText(container, '.nav-item', 'Opções');
  });
  const optionsText = container.textContent;
  assert.match(optionsText, /Cache local máximo \(GB\)/);
  assert.match(optionsText, /WinFsp: /);
  assert.match(optionsText, /rclone: /);

  await act(async () => {
    root.unmount();
  });
  await viteServer.close();
});
