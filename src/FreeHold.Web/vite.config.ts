import { cpSync, mkdirSync } from 'node:fs';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import type { Plugin } from 'vite';
import { defineConfig } from 'vitest/config';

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

const outDir = process.env.WEB_OUT ?? 'dist';

export default defineConfig({
  base: '/app/',
  plugins: [svelte(), libheif(outDir)],
  build: { outDir, emptyOutDir: true, target: 'es2022' },
  // "npm run dev" serves the app on this computer and passes API calls to a FreeHold server elsewhere. The sign-in
  // provider must allow http://localhost:<port>/app/ as a return address.
  server: {
    port: Number(process.env.WEB_PORT ?? 5191),
    strictPort: true,
    proxy: {
      '/api': process.env.FREEHOLD_SERVER ?? 'http://localhost:8080',
      '/favicon.ico': process.env.FREEHOLD_SERVER ?? 'http://localhost:8080',
    },
  },
  test: {
    include: ['tests/**/*.test.ts'],
    coverage: { include: ['src/engines/**', 'src/accessors/**', 'src/managers/**', 'public/sw.js'] },
  },
});
