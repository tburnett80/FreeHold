// Writes the licences of what the app's bundle includes beside it, as they ask to travel with the code.
import { existsSync, readFileSync, writeFileSync } from 'node:fs';

const names = ['svelte', 'age-encryption', '@noble/ciphers', '@noble/hashes', '@noble/curves', '@noble/post-quantum',
  '@scure/base', 'client-zip'];
const texts = names.flatMap((name) => {
  const file = ['LICENSE', 'LICENSE.md', 'license'].map((n) => `node_modules/${name}/${n}`).find(existsSync);
  return file ? [`${name}\n\n${readFileSync(file, 'utf8').trim()}\n`] : [];
});
writeFileSync(`${process.env.WEB_OUT ?? 'dist'}/licenses.txt`, texts.join('\n\n----\n\n'));
