import fs from 'node:fs';
import { isIPv4 } from 'node:net';
import path from 'node:path';
import { defineConfig } from 'vitest/config';

// The API binds only to IPv4 loopback; `localhost` may resolve to ::1.
const apiProxyTarget = 'http://127.0.0.1:5000';

// Proxied URLs can carry field values, such as record-grid search text in `q`.
// Vite's proxy error log and connect, timing, and proxy debug output print request URLs.
// Keep the query off req.url and restore it only while http-proxy builds the upstream request.
const apiProxyPrefix = '/api';
const healthProxyPath = /^\/health(?:[?#]|$)/;
const apiProxyUrls = new WeakMap();

function redactApiQueries({ middlewares }) {
  const handle = middlewares.handle;
  // Connect logs originalUrl before invoking even the first middleware.
  middlewares.handle = function (req, res, next) {
    const url = req.url;
    if (url && (url.startsWith(apiProxyPrefix) || healthProxyPath.test(url))) {
      const queryStart = url.indexOf('?');
      if (queryStart !== -1) {
        apiProxyUrls.set(req, url);
        req.url = url.slice(0, queryStart);
        // Keep Vite's rejection of raw fragments in development.
        if (url.includes('#', queryStart)) req.url += '#';
        req.originalUrl = req.url;
      }
    }
    return handle.call(this, req, res, next);
  };
}

function forwardApiQueries(proxy) {
  const web = proxy.web;
  proxy.web = function (req, ...args) {
    const url = apiProxyUrls.get(req);
    if (url === undefined) return web.call(this, req, ...args);

    apiProxyUrls.delete(req);
    const redactedUrl = req.url;
    req.url = url;
    try {
      // http-proxy builds the outgoing URL synchronously, even with Expect.
      return web.call(this, req, ...args);
    } finally {
      req.url = redactedUrl;
    }
  };
}

function configurePreviewServer(server) {
  const { root, build: { outDir } } = server.config;
  // Vite skips its missing-build check when a plugin defines this hook.
  if (!fs.existsSync(path.resolve(root, outDir)) &&
      process.argv[1]?.endsWith(path.normalize('bin/vite.js')) &&
      process.argv[2] === 'preview') {
    throw new Error(`The directory "${outDir}" does not exist. Did you build your project?`);
  }
  redactApiQueries(server);
}

const loopbackBindHosts = new Set(['127.0.0.1', '::1']);
const loopbackAuthority = /^(?:localhost|127\.0\.0\.1|\[::1\])(?::[0-9]+)?$/i;

function requireLoopbackBind(host, option) {
  if (!loopbackBindHosts.has(host)) {
    throw new Error(`Invalid ${option}: Vite listens on 127.0.0.1 or ::1 only because it forwards /api and /health to the loopback-only API.`);
  }
}

function isLoopbackPeer(address = '') {
  const ipv4 = address.replace(/^::ffff:/i, '');
  return address === '::1' || (ipv4.startsWith('127.') && isIPv4(ipv4));
}

function requireLoopbackRequest(req, res, next) {
  // Vite accepts IP-literal Host headers. Check the original authority before
  // changeOrigin rewrites it to the trusted API host, and trust only the socket peer.
  const host = req.headers.host;
  if (isLoopbackPeer(req.socket.remoteAddress) && typeof host === 'string' && loopbackAuthority.test(host)) {
    return next();
  }
  res.statusCode = 403;
  res.setHeader('Content-Type', 'text/plain; charset=utf-8');
  res.end('Forbidden: this server only accepts loopback requests.');
}

// Build output stays at the default `dist/`, the directory the API serves
// (Client:DistPath) and the container image copies.
export default defineConfig({
  plugins: [{
    name: 'loopback-only-dev-server',
    configureServer(server) {
      const { host, hmr, middlewareMode, port, ws } = server.config.server;
      requireLoopbackBind(host, 'server.host');
      // Without an HTTP server to share, Vite's standalone HMR listener uses
      // hmr.host directly and defaults to all interfaces.
      const standaloneHmr = ws !== false && !hmr?.server &&
        (middlewareMode || (hmr?.port && hmr.port !== port));
      if (standaloneHmr) {
        requireLoopbackBind(hmr?.host, 'server.hmr.host');
      }
      server.middlewares.use(requireLoopbackRequest);
    },
    configurePreviewServer(server) {
      requireLoopbackBind(server.config.preview.host, 'preview.host');
      server.middlewares.use(requireLoopbackRequest);
    },
  }, {
    name: 'redact-api-proxy-queries',
    configureServer: redactApiQueries,
    configurePreviewServer,
  }],
  // JSX is compiled by Vite's built-in esbuild transform with the automatic
  // runtime, so components never import React for JSX. No React plugin is
  // used: the package list does not include one.
  esbuild: {
    jsx: 'automatic',
    jsxImportSource: 'react',
  },
  server: {
    // A numeric address avoids OS hostname resolution at bind time.
    // Vite preview inherits server.host unless preview.host is set.
    host: '127.0.0.1',
    proxy: {
      [apiProxyPrefix]: {
        target: apiProxyTarget,
        changeOrigin: true,
        configure: forwardApiQueries,
      },
      // The shared client also calls the plain-JSON /health endpoint outside /api.
      [healthProxyPath.source]: {
        target: apiProxyTarget,
        changeOrigin: true,
        configure: forwardApiQueries,
      },
    },
    // CORS stays disabled in development as it is on the API: the client and
    // the proxied /api and /health paths share this origin. Vite's default
    // would grant any localhost origin cross-origin reads and writes through
    // the proxy.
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
