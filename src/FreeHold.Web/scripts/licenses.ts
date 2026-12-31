// Writes licenses.txt beside the built app: the notices of everything that is shipped, as their licences ask to travel
// with the code. The build fails when something is shipped that is not named here, or has no licence to show.
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Plugin } from 'vite';

/** The packages whose code is shipped: bundled into the app, or copied beside it. */
export const PACKAGES = ['svelte', 'age-encryption', '@noble/ciphers', '@noble/hashes', '@noble/curves',
  '@noble/post-quantum', '@scure/base', 'client-zip', 'pdfjs-dist', 'libheif-js'];

/** libheif-js as third-party/ describes it. Another version may hold other code, so its notices are checked again. */
const LIBHEIF = '1.23.7';

/** What a package ships inside itself, and so has no package of its own to take the notice from. */
const WITHIN = [
  ['libheif and libde265', 'lgpl.txt'],
  ['libde265', 'libde265.txt'],
  ['Emscripten, in the libheif build', 'emscripten.txt'],
  ['musl, in the libheif build', 'musl.txt'],
  ['core-js, in PDF.js', 'core-js.txt'],
];

/** Files PDF.js reads at run time, which come with licences of their own. */
const FOLDERS = ['cmaps', 'standard_fonts', 'wasm'].map((folder) => `pdfjs-dist/${folder}`);

/** The package a module comes from, or null for the app's own. */
export function packageOf(id: string): string | null {
  const parts = id.split('node_modules/');
  if (parts.length < 2) return null;
  const [first, second] = parts.at(-1)!.split(/[/?]/);
  return first.startsWith('@') ? `${first}/${second}` : first;
}

/** The whole of licenses.txt. "shipped" holds the packages found in the bundle. */
export function notices(shipped: Iterable<string>, root = '.', packages = PACKAGES): string {
  const unnamed = [...shipped].filter((name) => !packages.includes(name));
  if (unnamed.length) throw new Error(`Shipped but not in scripts/licenses.ts: ${unnamed.join(', ')}`);

  const read = (...path: string[]) => readFileSync(join(root, ...path), 'utf8').trim();
  const texts = packages.map((name) => {
    const folder = join(root, 'node_modules', name);
    const file = existsSync(folder) && readdirSync(folder).find((n) => /^(licen[cs]e|copying)(\.(md|txt))?$/i.test(n));
    if (!file) throw new Error(`No licence file in ${name}.`);
    if (name === 'libheif-js' && JSON.parse(read('node_modules', name, 'package.json')).version !== LIBHEIF) {
      throw new Error(`libheif-js is not ${LIBHEIF}. Check what it holds and update third-party/.`);
    }
    return `${name}\n\n${read('node_modules', name, file)}`;
  });
  for (const [title, file] of WITHIN) texts.push(`${title}\n\n${read('third-party', file)}`);
  for (const folder of packages.includes('pdfjs-dist') ? FOLDERS : []) {
    for (const file of readdirSync(join(root, 'node_modules', folder)).sort()) {
      // QuickJS runs a PDF's scripts, which is left out of what is shipped.
      if (file.startsWith('LICENSE') && !file.includes('QUICKJS')) {
        texts.push(`${folder}: ${file}\n\n${read('node_modules', folder, file)}`);
      }
    }
  }
  return `${texts.join('\n\n----\n\n')}\n`;
}

/** FreeHold's own licence, which comes first. It is at the repository's top, two folders up from the app. */
export function own(path: string): string {
  return 'FreeHold is free software under the GNU Affero General Public License, version 3, below. The notices of the '
    + `code it is shipped with follow it.\n\n${readFileSync(path, 'utf8').trim()}\n\n----\n\n`;
}

/** Workers are bundled apart from the app, so "collect" runs in their builds too. */
export function licenses(): { collect: () => Plugin; write: () => Plugin } {
  const shipped = new Set<string>();
  const collect = (): Plugin => ({
    name: 'licenses-collect',
    apply: 'build',
    generateBundle(_, bundle) {
      for (const output of Object.values(bundle)) {
        const ids = output.type === 'chunk' ? output.moduleIds : output.originalFileNames;
        for (const id of ids) {
          const name = packageOf(id);
          if (name) shipped.add(name);
        }
      }
    },
  });
  const write = (): Plugin => ({
    name: 'licenses-write',
    apply: 'build',
    // After the others, so that what they add to the bundle is seen.
    enforce: 'post',
    generateBundle() {
      this.emitFile({ type: 'asset', fileName: 'licenses.txt', source: own('../../LICENSE') + notices(shipped) });
    },
  });
  return { collect, write };
}
