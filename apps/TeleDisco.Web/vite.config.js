import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Servidor exposto em 0.0.0.0 para o preview do sandbox (proxy https://{port}-{sandbox}.e2b.app).
// O app não usa backend: todo o estado vive no navegador (localStorage).
export default defineConfig({
  plugins: [react()],
  server: {
    host: '0.0.0.0',
    port: 5173,
    strictPort: true,
    allowedHosts: true,
  },
  preview: {
    host: '0.0.0.0',
    port: 4173,
    allowedHosts: true,
  },
});
