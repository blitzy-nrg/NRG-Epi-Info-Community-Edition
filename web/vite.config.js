import { defineConfig } from 'vitest/config';

// Build output stays at the default `dist/`, the directory the API serves
// (Client:DistPath) and the container image copies.
export default defineConfig({
  // JSX is compiled by Vite's built-in esbuild transform with the automatic
  // runtime, so components never import React for JSX. No React plugin is
  // used: the package list does not include one.
  esbuild: {
    jsx: 'automatic',
    jsxImportSource: 'react',
  },
  server: {
    // The client calls relative /api URLs only. The API binds 127.0.0.1 alone,
    // and `localhost` may resolve to ::1, so the target is the IPv4 loopback.
    proxy: {
      '/api': 'http://127.0.0.1:5000',
    },
    // CORS stays disabled in development as it is on the API: the client and
    // the proxied /api share this origin. Vite's default would grant any
    // localhost origin cross-origin reads and writes through the proxy.
    cors: false,
  },
  test: {
    environment: 'jsdom',
    // Vitest's default include also matches e2e/*.spec.js, which belongs to
    // Playwright; scripts/test-lists.mjs fails lint if the two lists overlap.
    include: ['src/**/*.test.{ts,tsx}'],
    exclude: ['e2e/**', 'node_modules/**', 'dist/**'],
    // Without this Vitest replaces CSS imports, `?raw` included, with empty
    // strings, and the style tests that read tokens.css would see nothing.
    css: {
      include: [/.+/],
    },
    // Globals stay off: tests import from vitest and register
    // afterEach(cleanup) themselves.
    globals: false,
  },
});
