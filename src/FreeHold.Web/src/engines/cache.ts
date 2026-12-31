// What the browser remembers of an encrypted account's list, sealed so that only the user's key can read it. It does
// not use the browser's own cryptography, which plain HTTP does not offer.
import { xchacha20poly1305 } from '@noble/ciphers/chacha.js';
import { hmac } from '@noble/hashes/hmac.js';
import { sha256 } from '@noble/hashes/sha2.js';
import { concat, text, toHex, utf8 } from './bytes.ts';
import type { Identity } from './keyFile.ts';
import { derive } from './vault.ts';

/** Raised when what is remembered changes shape, so that older pieces are left unread. */
const VERSION = 'web-cache/1';
const NONCE = 24;

/** The name it is kept under, which tells nothing about the account. */
export function cacheName(identity: Identity): string {
  return toHex(hmac(sha256, derive(identity, VERSION), utf8('name')));
}

export function seal(identity: Identity, value: unknown): Uint8Array {
  const nonce = crypto.getRandomValues(new Uint8Array(NONCE));
  const cipher = xchacha20poly1305(derive(identity, VERSION), nonce);
  return concat(nonce, cipher.encrypt(utf8(JSON.stringify(value))));
}

/** Fails when it was not sealed with this key, or was changed since. */
export function unseal(identity: Identity, sealed: Uint8Array): unknown {
  const cipher = xchacha20poly1305(derive(identity, VERSION), sealed.subarray(0, NONCE));
  return JSON.parse(text(concat(cipher.decrypt(sealed.subarray(NONCE))))) as unknown;
}
