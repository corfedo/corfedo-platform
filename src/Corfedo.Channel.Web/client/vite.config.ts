import { readFileSync } from 'node:fs';
import { Agent } from 'node:https';
import { defineConfig, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';
import { codeIcons } from './codeIcons';

// The development server serves HTTPS with web.crt and web.key from CORFEDO_DEV_CERTIFICATES and proxies Web API and OIDC paths to the
// platform at CORFEDO_DEV_BACKEND, whose certificate it validates against ca.crt from the same directory.
const devCertificates = (file: string) => {
  const directory = process.env.CORFEDO_DEV_CERTIFICATES;
  if (!directory) throw new Error('Set CORFEDO_DEV_CERTIFICATES to the directory holding web.crt, web.key and ca.crt.');
  return readFileSync(`${directory}/${file}`);
};

// The public demo build starts from its own entry point, which adds the demo to the application; other builds start from src/main.tsx and
// contain no demo code (src/demo).
const demoEntry: Plugin = {
  name: 'corfedo-demo-entry',
  transformIndexHtml: {
    order: 'pre',
    handler: (html) => {
      if (!html.includes('/src/main.tsx')) throw new Error('index.html does not load /src/main.tsx, so the demo build cannot replace it.');
      return html.replace('/src/main.tsx', '/src/demo/main.tsx');
    },
  },
};

export default defineConfig(({ command, mode }) => ({
  plugins: [react(), tailwindcss(), codeIcons(), ...(mode === 'demo' ? [demoEntry] : [])],
  // The demo build's deployment settings come from CORFEDO_POSTHOG_KEY and CORFEDO_DEMO_AI_SIGN_IN; other builds get none.
  define: {
    __CORFEDO_DEMO__: JSON.stringify(
      mode === 'demo'
        ? { posthogKey: process.env.CORFEDO_POSTHOG_KEY ?? '', aiSignIn: process.env.CORFEDO_DEMO_AI_SIGN_IN ?? '' }
        : { posthogKey: '', aiSignIn: '' },
    ),
  },
  resolve: {
    alias: {
      '@': new URL('./src', import.meta.url).pathname,
      // The page and the render worker share one entity decoder. The package's browser build decodes through the DOM, which workers lack,
      // and Vite resolves worker modules like page modules, so both use its DOM-free build.
      'decode-named-character-reference': new URL('./node_modules/decode-named-character-reference/index.js', import.meta.url).pathname,
    },
  },
  // The server replaces the nonce placeholder per response (WebAssets.NoncePlaceholder).
  html: { cspNonce: 'CORFEDO_CSP_NONCE' },
  // ES module workers load Shiki and each grammar on first use instead of bundling them into one file.
  worker: { format: 'es' },
  // Fonts stay files: the document CSP allows fonts only from 'self', not data: URLs.
  build: {
    outDir: '../wwwroot',
    emptyOutDir: true,
    sourcemap: false,
    target: 'es2023',
    license: { fileName: 'licenses/dependencies.md' },
    assetsInlineLimit: (file: string) => (/\.(woff2?|ttf|otf)$/.test(file) ? false : undefined),
  },
  server:
    command === 'serve'
      ? {
          host: '127.0.0.1',
          port: 5173,
          strictPort: true,
          https: { cert: devCertificates('web.crt'), key: devCertificates('web.key') },
          proxy: Object.fromEntries(
            ['/web-api', '/oauth'].map((path) => [
              path,
              {
                target: process.env.CORFEDO_DEV_BACKEND ?? 'https://localhost:58081',
                changeOrigin: false,
                agent: new Agent({ ca: devCertificates('ca.crt') }),
              },
            ]),
          ),
        }
      : undefined,
}));
