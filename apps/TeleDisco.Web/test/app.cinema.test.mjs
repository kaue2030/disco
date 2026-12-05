// Smoke test da seção Cinema: monta o app, entra na conta demo e verifica a
// parte de streaming (lista de vídeos, player e o aviso de biblioteca própria).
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
globalThis.URL.createObjectURL = () => 'blob:mock';
globalThis.URL.revokeObjectURL = () => {};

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
const { default: Cinema } = await viteServer.ssrLoadModule('/src/components/Cinema.jsx');

globalThis.IS_REACT_ACT_ENVIRONMENT = true;
const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function clickText(root, selector, text) {
  const el = [...root.querySelectorAll(selector)].find((n) => n.textContent.trim().includes(text));
  assert.ok(el, `não achei ${selector} com '${text}'`);
  el.dispatchEvent(new dom.window.MouseEvent('click', { bubbles: true }));
  return el;
}

test('seção Cinema aparece na navegação e lista vídeos do índice', async () => {
  const container = document.getElementById('root');
  const root = createRoot(container);
  await act(async () => {
    root.render(createElement(DiscoProvider, null, createElement(App)));
  });

  try {
    // Login rápido pela conta demo (botão do modo QR).
    await act(async () => {
      clickText(container, 'button', 'Entrar na conta demo');
    });
    await act(async () => {
      await wait(300);
    });

    // A seção Cinema deve existir na sidebar.
    assert.ok(container.textContent.includes('Cinema'));
    await act(async () => {
      clickText(container, '.nav-item', 'Cinema');
    });
    const has = (needle) => container.textContent.includes(needle);
    assert.ok(has('SÓ A SUA BIBLIOTECA'), 'aviso de biblioteca própria');
    assert.ok(has('HTTP Range'), 'explica streaming por range');
    assert.ok(has('Vídeos na sua biblioteca'), 'título da lista');
    // O seed do índice já contém vídeos de cursos: a lista deve renderizá-los.
    const items = container.querySelectorAll('.cinema-item');
    assert.ok(items.length > 0, 'lista de vídeos renderizada');
    assert.match(container.querySelector('.cinema-item').textContent, /\.(mp4|mkv|webm|mov|avi|m4v)/i);

  } finally {
    await act(async () => {
      root.unmount();
    });
    await viteServer.close();
  }
});

test('Cinema toca arquivo local e mantém o aviso de legalidade', async () => {
  const container = document.createElement('div');
  document.body.appendChild(container);
  const root = createRoot(container);
  await act(async () => {
    root.render(createElement(DiscoProvider, null, createElement(Cinema)));
  });

  assert.ok(container.textContent.includes('Cinema'));
  assert.ok(container.textContent.includes('direito de assistir'));

  // Simula drag&drop de um vídeo (File é suportado pelo jsdom).
  const file = new dom.window.File(['fake-video-bytes'], 'Filme-Demo.mp4', { type: 'video/mp4' });
  const dropzone = container.querySelector('.dropzone');
  assert.ok(dropzone, 'dropzone presente');
  const drop = new dom.window.Event('drop', { bubbles: true, cancelable: true });
  Object.defineProperty(drop, 'dataTransfer', { value: { files: [file] } });
  await act(async () => {
    dropzone.dispatchEvent(drop);
  });
  await act(async () => {
    await wait(200);
  });

  const video = container.querySelector('video.cinema-video');
  assert.ok(video, 'player de vídeo montado após soltar o arquivo');
  assert.equal(video.src, 'blob:mock');
  assert.ok(container.textContent.includes('Filme-Demo.mp4'), 'título do vídeo no player');

  await act(async () => {
    root.unmount();
  });
  container.remove();
});
