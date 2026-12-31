import { cpSync, mkdirSync } from 'node:fs';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import type { Plugin } from 'vite';
import { defineConfig } from 'vitest/config';
import { licenses } from './scripts/licenses.ts';

// libheif is LGPL, so it ships as its own unmodified file with its licence, never inside the app's bundle.
function libheif(outDir: string): Plugin {
  return {
    name: 'libheif',
    apply: 'build',
    closeBundle() {
      const from = 'node_modules/libheif-js';
      const to = `${outDir}/vendor/libheif`;
      mkdirSync(to, { recursive: true });
      cpSync(`${from}/libheif-wasm/libheif-bundle.mjs`, `${to}/libheif-bundle.mjs`);
      cpSync(`${from}/libheif-wasm/LICENSE`, `${to}/LICENSE`);
    },
  };
}

// What PDF.js reads at run time besides its own code, with the licences that come with it.
function pdfjs(outDir: string): Plugin {
  return {
    name: 'pdfjs',
    apply: 'build',
    closeBundle() {
      const from = 'node_modules/pdfjs-dist';
      const to = `${outDir}/vendor/pdfjs`;
      cpSync(`${from}/cmaps`, `${to}/cmaps`, { recursive: true });
      cpSync(`${from}/standard_fonts`, `${to}/standard_fonts`, { recursive: true });
      // The decoders without WebAssembly, which the page may not compile.
      cpSync(`${from}/wasm`, `${to}/wasm`, {
        recursive: true,
        filter: (path) => !path.endsWith('.wasm') && !path.includes('quickjs') && !path.includes('QUICKJS'),
      });
    },
  };
}

const outDir = process.env.WEB_OUT ?? 'dist';
const notices = licenses();

export default defineConfig({
  base: '/app/',
  // Shown in Settings. Who runs a changed FreeHold sets SOURCE_URL to where their source is.
  define: {
    __APP_VERSION__: JSON.stringify(process.env.VERSION ?? ''),
    __SOURCE_URL__: JSON.stringify(process.env.SOURCE_URL || 'https://github.com/tburnett80/FreeHold'),
  },
  plugins: [svelte(), libheif(outDir), pdfjs(outDir), notices.collect(), notices.write()],
  worker: { plugins: () => [notices.collect()] },
  build: { outDir, emptyOutDir: true, target: 'es2022' },
  // "npm run dev" serves the app on this computer and passes API calls to a FreeHold server elsewhere. The sign-in
  // provider must allow http://localhost:<port>/app/ as a return address.
  server: {
    port: Number(process.env.WEB_PORT ?? 5191),
    strictPort: true,
    proxy: {
      '/api': process.env.FREEHOLD_SERVER ?? 'http://localhost:8080',
      // Where an admin's sign-in returns to. The server sends it on to /app/.
      '/admin': process.env.FREEHOLD_SERVER ?? 'http://localhost:8080',
      '/favicon.ico': process.env.FREEHOLD_SERVER ?? 'http://localhost:8080',
    },
  },
  test: {
    include: ['tests/**/*.test.ts'],
    coverage: { include: ['src/engines/**', 'src/accessors/**', 'src/managers/**', 'public/sw.js'] },
  },
});
