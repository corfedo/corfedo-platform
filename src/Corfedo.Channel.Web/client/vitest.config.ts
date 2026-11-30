import { defineConfig } from 'vitest/config';
import { codeIcons } from './codeIcons';

// `--mode demo` runs the tests of the public demo build (`*.demo.test.*`); other runs test the standard build.
export default defineConfig(({ mode }) => ({
  plugins: [codeIcons()],
  // Demo tests run with a PostHog project key, so analytics start after consent as in a demo image built with one, and the demo's AI sign-in.
  define: {
    __CORFEDO_DEMO__: JSON.stringify(mode === 'demo' ? { posthogKey: 'phc_test', aiSignIn: 'GitHub' } : { posthogKey: '', aiSignIn: '' }),
  },
  resolve: { alias: { '@': new URL('./src', import.meta.url).pathname } },
  test:
    mode === 'demo'
      ? { include: ['src/**/*.demo.test.{ts,tsx}'] }
      : { include: ['src/**/*.test.{ts,tsx}'], exclude: ['src/**/*.demo.test.{ts,tsx}', '**/node_modules/**'] },
}));
