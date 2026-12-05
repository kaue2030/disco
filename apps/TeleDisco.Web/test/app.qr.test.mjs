// Smoke test do fluxo QR: sem credenciais configuradas, o login demo
// completa automaticamente após gerar o QR Code (sem 2FA).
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
const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function clickText(root, selector, text) {
  const candidate = [...root.querySelectorAll(selector)].find((el) => el.textContent.trim().includes(text));
  assert.ok(candidate, `Elemento ${selector} com texto '${text}' não encontrado`);
  candidate.dispatchEvent(new dom.window.MouseEvent('click', { bubbles: true }));
  return candidate;
}

test('fluxo QR: gerar QR Code → login demo → unidade + navegação completa', async () => {
  const container = document.getElementById('root');
  const root = createRoot(container);

  await act(async () => {
    root.render(createElement(DiscoProvider, null, createElement(App)));
  });

  // Sem credenciais: o card de credenciais já vem aberto (como no app).
  assert.match(container.textContent, /Credenciais da API Telegram/);

  // Clicar em "Gerar QR Code" sem credenciais abre o card e avisa.
  await act(async () => {
    clickText(container, 'button', 'Gerar QR Code');
  });
  assert.match(container.textContent, /Configure seu api_id e api_hash/);

  // Preencher credenciais e salvar.
  const apiIdInput = container.querySelector('#api-id');
  const apiHashInput = container.querySelector('#api-hash');
  const { act: act2 } = await import('react');
  await act2(async () => {
    const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
    setter.call(apiIdInput, '12345678');
    apiIdInput.dispatchEvent(new dom.window.Event('input', { bubbles: true }));
    setter.call(apiHashInput, '0123456789abcdef0123456789abcdef');
    apiHashInput.dispatchEvent(new dom.window.Event('input', { bubbles: true }));
  });
  await act2(async () => {
    clickText(container, 'button', 'Salvar');
  });

  // Agora gerar o QR de verdade (qrcode.toDataURL precisa do canvas? não: usa PNG encoder puro).
  await act2(async () => {
    clickText(container, 'button', 'Gerar QR Code');
  });
  await act2(async () => {
    await wait(400);
  });

  const qrImage = container.querySelector('.qr-box img');
  assert.ok(qrImage, 'QR Code renderizado como <img>');
  assert.match(qrImage.src, /^data:image\/png;base64,/);

  // Demo com credenciais salvas pede 2FA; preencher e confirmar.
  const twoFactorInput = container.querySelector('#qr-2fa');
  assert.ok(twoFactorInput, 'campo 2FA visível');
  await act2(async () => {
    const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
    setter.call(twoFactorInput, 'senha-demo');
    twoFactorInput.dispatchEvent(new dom.window.Event('input', { bubbles: true }));
  });
  await act2(async () => {
    clickText(container, 'button', 'Confirmar 2FA');
  });
  await act2(async () => {
    await wait(1200);
  });

  const text = container.textContent;
  assert.match(text, /Armazenamento \(T:\)/);
  assert.match(text, /Usuário Demo/);
  assert.match(text, /1 PB disponível/);

  // Navegar por todas as seções sem erros de render.
  for (const section of ['Sincronizar', 'Opções', 'Registro', 'Unidade']) {
    await act2(async () => {
      clickText(container, '.nav-item', section);
    });
  }
  assert.match(container.textContent, /Transferências/);

  // Registro com a linha de teste de sanitização.
  await act2(async () => {
    clickText(container, '.nav-item', 'Registro');
  });
  await act2(async () => {
    clickText(container, 'button', 'Testar sanitização');
  });
  const logText = container.textContent;
  assert.match(logText, /\[REDACTED\]/);
  assert.ok(!logText.includes('segredo123'), 'senha mascarada');
  assert.ok(!logText.includes('98765-4321'), 'telefone mascarado');
  assert.ok(!logText.includes('0123456789abcdef0123456789abcdef'), 'api_hash mascarado');

  await act2(async () => {
    root.unmount();
  });
  await viteServer.close();
});
