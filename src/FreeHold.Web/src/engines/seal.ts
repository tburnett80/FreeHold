// Writing the age format (https://age-encryption.org/v1) for one X25519 key, as AgeFormat.swift of the iPhone app does.
// typage picks its random values itself; here they are given, so that the same content always gives the same bytes and
// an upload can be continued, or recognised when the phone already sent it.
import { chacha20poly1305 } from '@noble/ciphers/chacha.js';
import { x25519 } from '@noble/curves/ed25519.js';
import { hkdf } from '@noble/hashes/hkdf.js';
import { hmac } from '@noble/hashes/hmac.js';
import { sha256 } from '@noble/hashes/sha2.js';
import { bech32 } from '@scure/base';
import { CHUNK, SEALED_CHUNK } from './age.ts';
import { concat, utf8 } from './bytes.ts';

/** The random values of one encrypted file. Only content that is the same each time may get the same ones. */
export interface Secrets {
  fileKey: Uint8Array;
  ephemeralKey: Uint8Array;
  nonce: Uint8Array;
}

export function randomSecrets(): Secrets {
  const random = (length: number) => crypto.getRandomValues(new Uint8Array(length));
  return { fileKey: random(16), ephemeralKey: random(32), nonce: random(16) };
}

/** What it takes to encrypt the pieces of one file. */
export interface Sealing {
  /** The header and the nonce, which the chunks follow. */
  start: Uint8Array;
  key: Uint8Array;
}

const base64 = (bytes: Uint8Array): string => btoa(String.fromCharCode(...bytes)).replace(/=+$/, '');

export function sealing(publicKey: string, secrets: Secrets): Sealing {
  const recipient = bech32.decodeToBytes(publicKey).bytes;
  const share = x25519.getPublicKey(secrets.ephemeralKey);
  const wrapKey = hkdf(
    sha256, x25519.getSharedSecret(secrets.ephemeralKey, recipient), concat(share, recipient),
    utf8('age-encryption.org/v1/X25519'), 32);
  const wrapped = chacha20poly1305(wrapKey, new Uint8Array(12)).encrypt(secrets.fileKey);
  const signed = `age-encryption.org/v1\n-> X25519 ${base64(share)}\n${base64(wrapped)}\n---`;
  const headerKey = hkdf(sha256, secrets.fileKey, new Uint8Array(0), utf8('header'), 32);
  const header = `${signed} ${base64(hmac(sha256, headerKey, utf8(signed)))}\n`;
  return {
    start: concat(utf8(header), secrets.nonce),
    key: hkdf(sha256, secrets.fileKey, secrets.nonce, utf8('payload'), 32),
  };
}

/** How long the encrypted file of so many bytes is. An empty one still has its one chunk. */
export function sealedSize(made: Sealing, plainBytes: number): number {
  return made.start.length + plainBytes + 16 * Math.max(1, Math.ceil(plainBytes / CHUNK));
}

function sealChunk(made: Sealing, index: number, last: boolean, plain: Uint8Array): Uint8Array {
  const nonce = new Uint8Array(12);
  new DataView(nonce.buffer).setBigUint64(3, BigInt(index));
  nonce[11] = last ? 1 : 0;
  return chacha20poly1305(made.key, nonce).encrypt(plain);
}

/**
 * The bytes from "from" up to "to" of the encrypted file. Any part can be had without the ones before it, so an upload
 * goes on from wherever the server got to.
 */
export async function sealedPart(
  made: Sealing, plain: Blob, from: number, to: number,
): Promise<Uint8Array<ArrayBuffer>> {
  const total = sealedSize(made, plain.size);
  const end = Math.min(to, total);
  const out = new Uint8Array(Math.max(0, end - from));
  const put = (bytes: Uint8Array, at: number) => {
    const skip = Math.max(0, from - at);
    const take = bytes.subarray(skip, Math.max(skip, end - at));
    if (take.length) out.set(take, at + skip - from);
  };
  put(made.start, 0);
  const chunks = Math.max(1, Math.ceil(plain.size / CHUNK));
  let index = Math.max(0, Math.floor((from - made.start.length) / SEALED_CHUNK));
  for (; index < chunks && made.start.length + index * SEALED_CHUNK < end; index++) {
    const piece = new Uint8Array(await plain.slice(index * CHUNK, (index + 1) * CHUNK).arrayBuffer());
    put(sealChunk(made, index, index === chunks - 1, piece), made.start.length + index * SEALED_CHUNK);
  }
  return out;
}

/** A small file held whole, such as a picture's thumbnail, a record or a file's details. */
export async function sealBytes(
  plain: Uint8Array, publicKey: string, secrets: Secrets = randomSecrets(),
): Promise<Uint8Array<ArrayBuffer>> {
  const made = sealing(publicKey, secrets);
  const content = new Blob([concat(plain)]);
  return sealedPart(made, content, 0, sealedSize(made, content.size));
}
