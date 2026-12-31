// A thread of its own for opening files' details. accessors/reveal.ts starts it and asks one thing at a time.
import type { RevealRequest } from './accessors/reveal.ts';
import { Vault } from './engines/vault.ts';

self.onmessage = async ({ data }: MessageEvent<RevealRequest>) => {
  const vault = new Vault(data.identity);
  self.postMessage(await Promise.all(data.files.map((file) => vault.reveal(file))));
};
