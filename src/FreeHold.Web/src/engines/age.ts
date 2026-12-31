// Reading the age format (https://age-encryption.org/v1) a piece at a time. typage opens the header; the payload is
// read here, so that any 64 KiB piece of it can be had on its own.
import { chacha20poly1305 } from '@noble/ciphers/chacha.js';
import { hkdf } from '@noble/hashes/hkdf.js';
import { sha256 } from '@noble/hashes/sha2.js';
import { Decrypter } from 'age-encryption';
import { collect, concat, utf8 } from './bytes.ts';
import './plainHttp.ts';

export const CHUNK = 64 * 1024;
export const SEALED_CHUNK = CHUNK + 16;
const NONCE = 16;

/** The length of the header, up to the newline that ends its MAC line. Null when more bytes are needed. */
export function headerLength(bytes: Uint8Array): number | null {
  for (let i = 0; i + 4 < bytes.length; i++) {
    // "\n--- "
    if (bytes[i] === 10 && bytes[i + 1] === 45 && bytes[i + 2] === 45 && bytes[i + 3] === 45 && bytes[i + 4] === 32) {
      const end = bytes.indexOf(10, i + 5);
      return end < 0 ? null : end + 1;
    }
  }
  return null;
}

/** What it takes to decrypt the pieces of one file. */
export interface Payload {
  key: Uint8Array;
  /** Where the first chunk starts in the encrypted file. */
  start: number;
}

/** Opens the header. "prefix" is the start of the file, with at least the header and the 16 bytes after it. */
export async function openHeader(prefix: Uint8Array, identity: string): Promise<Payload> {
  const length = headerLength(prefix);
  if (length === null || prefix.length < length + NONCE) throw new Error('This is not an age file.');
  const decrypter = new Decrypter();
  decrypter.addIdentity(identity);
  const fileKey = await decrypter.decryptHeader(prefix.slice(0, length));
  const nonce = prefix.slice(length, length + NONCE);
  return { key: hkdf(sha256, fileKey, nonce, utf8('payload'), 32), start: length + NONCE };
}

export function chunkCount(storedBytes: number, payload: Payload): number {
  return Math.max(1, Math.ceil((storedBytes - payload.start) / SEALED_CHUNK));
}

export function plainSize(storedBytes: number, payload: Payload): number {
  return storedBytes - payload.start - 16 * chunkCount(storedBytes, payload);
}

export function openChunk(payload: Payload, index: number, last: boolean, sealed: Uint8Array): Uint8Array {
  const nonce = new Uint8Array(12);
  new DataView(nonce.buffer).setBigUint64(3, BigInt(index));
  nonce[11] = last ? 1 : 0;
  return chacha20poly1305(payload.key, nonce).decrypt(sealed);
}

/**
 * Decrypts chunks as they arrive, starting with chunk "first" of "count". The stream must hold exactly those chunks up
 * to and including chunk "until": a file that was cut short fails.
 */
export function chunkStream(
  payload: Payload, first: number, until: number, count: number,
): TransformStream<Uint8Array, Uint8Array> {
  let index = first;
  let held: Uint8Array[] = [];
  let length = 0;

  const take = (size: number): Uint8Array => {
    const all = concat(...held);
    held = [all.subarray(size)];
    length -= size;
    return all.subarray(0, size);
  };

  return new TransformStream({
    transform(piece, controller) {
      held.push(piece);
      length += piece.length;
      // The last chunk of the file may be short, so it waits for the end.
      while (length >= SEALED_CHUNK && index < count - 1 && index <= until) {
        controller.enqueue(openChunk(payload, index, false, take(SEALED_CHUNK)));
        index++;
      }
    },
    flush(controller) {
      if (index <= until && index === count - 1) {
        controller.enqueue(openChunk(payload, index, true, take(length)));
        index++;
      }
      if (index <= until) throw new Error('The file ended too soon.');
    },
  });
}

/** Decrypts a small file held whole, such as a picture's thumbnail, a record or a file's details. */
export async function decryptBytes(file: Uint8Array, identity: string): Promise<Uint8Array<ArrayBuffer>> {
  const payload = await openHeader(file, identity);
  const count = chunkCount(file.length, payload);
  const source = new Blob([concat(file.subarray(payload.start))]).stream();
  return collect(source.pipeThrough(chunkStream(payload, 0, count - 1, count)));
}

/** What follows the header: the nonce and the chunks. Codes cover its checksum, which stays when a key is replaced. */
export function payloadOf(file: Uint8Array): Uint8Array {
  const length = headerLength(file);
  if (length === null) throw new Error('This is not an age file.');
  return file.subarray(length);
}
