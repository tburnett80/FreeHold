import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, describe, expect, it } from 'vitest';
import { notices, own, packageOf } from '../scripts/licenses.ts';

describe('licenses', () => {
  const root = mkdtempSync(join(tmpdir(), 'licenses-'));
  const add = (path: string, text: string) => {
    mkdirSync(join(root, path, '..'), { recursive: true });
    writeFileSync(join(root, path), text);
  };
  add('node_modules/a/LICENSE.txt', 'A licence');
  add('node_modules/bare/package.json', '{}');
  for (const file of ['lgpl', 'libde265', 'emscripten', 'musl', 'core-js']) add(`third-party/${file}.txt`, `${file} text`);
  afterAll(() => rmSync(root, { recursive: true, force: true }));

  it.each([
    ['/web/src/main.ts', null],
    ['/web/node_modules/client-zip/index.js', 'client-zip'],
    ['/web/node_modules/@noble/hashes/sha2.js', '@noble/hashes'],
    ['node_modules/pdfjs-dist/legacy/build/pdf.worker.min.mjs?url', 'pdfjs-dist'],
  ])('packageOf_%s_Is%s', (id, name) => {
    expect(packageOf(id)).toBe(name);
  });

  it('notices_ListedPackages_HoldEveryNotice', () => {
    const text = notices(['a'], root, ['a']);

    expect(text).toContain('A licence');
    expect(text).toContain('musl text');
  });

  it('own_Licence_ComesWithItsName', () => {
    const text = own(join(root, 'node_modules/a/LICENSE.txt'));

    expect(text).toContain('Affero');
    expect(text).toContain('A licence');
  });

  it('notices_ShippedButNotListed_Fails', () => {
    expect(() => notices(['other'], root, ['a'])).toThrow('other');
  });

  it.each(['bare', 'missing'])('notices_%sHasNoLicence_Fails', (name) => {
    expect(() => notices([], root, [name])).toThrow('No licence file');
  });
});
