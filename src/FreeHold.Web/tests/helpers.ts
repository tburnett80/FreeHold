// Made-up accounts and files, encrypted as the iPhone app encrypts them. The codes are worked out here with Node's own
// cryptography, so the app's are checked against a second implementation.
import { createHash, createHmac, hkdfSync } from 'node:crypto';
import { bech32 } from '@scure/base';
import { Encrypter, generateX25519Identity, identityToRecipient } from 'age-encryption';
import { concat, int64, utf8 } from '../src/engines/bytes.ts';
import type { Identity } from '../src/engines/keyFile.ts';
import type { RecordKind, ServerFile, ServerRecord } from '../src/models.ts';

export async function newIdentity(): Promise<Identity> {
  const secret = await generateX25519Identity();
  return { secret, publicKey: await identityToRecipient(secret) };
}

export async function encrypt(identity: Identity, content: Uint8Array): Promise<Uint8Array<ArrayBuffer>> {
  const encrypter = new Encrypter();
  encrypter.addRecipient(identity.publicKey);
  return new Uint8Array(await encrypter.encrypt(content));
}

export const pattern = (size: number): Uint8Array<ArrayBuffer> =>
  Uint8Array.from({ length: size }, (_, i) => (i * 31 + (i >> 9)) % 256);

export const sha = (bytes: Uint8Array): Buffer => createHash('sha256').update(bytes).digest();

export function mac(identity: Identity, purpose: string, signed: Uint8Array): string {
  const secret = bech32.decodeToBytes(identity.secret).bytes;
  const key = hkdfSync('sha256', secret, new Uint8Array(0), `freehold/v1/${purpose}`, 32);
  return createHmac('sha256', Buffer.from(key)).update(signed).digest('hex');
}

export const tag = (identity: Identity, content: Uint8Array): string =>
  mac(identity, 'content-tag', concat(sha(content), int64(content.length)));

export const payload = (file: Uint8Array): Uint8Array => {
  const text = Buffer.from(file).toString('latin1');
  return file.subarray(text.indexOf('\n', text.indexOf('\n--- ') + 1) + 1);
};

export const base64 = (bytes: Uint8Array): string => Buffer.from(bytes).toString('base64');

export function serverFile(id: string, stored: Uint8Array, more: Partial<ServerFile> = {}): ServerFile {
  return {
    id, name: `${id}.jpg`, contentType: 'image/jpeg', sizeBytes: stored.length, sha256: sha(stored).toString('base64'),
    uploadedAt: '2026-12-02T10:00:00Z', takenAt: '2026-12-01T09:00:00Z', groupId: null, deletedAt: null, eraseAt: null,
    hasThumbnail: true, folder: null, contentTag: null, editOf: null, key: null, info: null, ...more,
  };
}

/** A file of an encrypted account, with what is stored for it. */
export async function encryptedFile(
  identity: Identity, id: string, content: Uint8Array, details: Record<string, unknown> = {},
): Promise<{ stored: Uint8Array<ArrayBuffer>; file: ServerFile }> {
  const stored = await encrypt(identity, content);
  const info = {
    name: `${id}.jpg`, contentType: 'image/jpeg', takenAt: '2026-12-01T09:00:00Z', sha256: sha(content).toString('hex'),
    sizeBytes: content.length, ...details,
  };
  const file = serverFile(id, stored, {
    name: null, contentType: null, takenAt: null, key: identity.publicKey, contentTag: tag(identity, content),
    info: base64(await encrypt(identity, utf8(JSON.stringify(info)))),
  });
  return { stored, file };
}

export async function record(
  identity: Identity | null, kind: RecordKind, id: string, version: number, entry: object,
): Promise<ServerRecord> {
  const plain = utf8(JSON.stringify(entry));
  const content = identity ? await encrypt(identity, plain) : plain;
  const editedAt = '2026-12-05T12:00:00.500Z';
  const named = concat(utf8(`${kind}\n${id}\n`), int64(Math.floor(Date.parse(editedAt) / 1000)));
  return {
    id, version, editedAt, contentEditedAt: editedAt, content: base64(content), deletedAt: null,
    key: identity?.publicKey ?? null,
    code: identity ? mac(identity, 'record-code', concat(named, sha(payload(content)))) : null,
    deleteCode: identity ? mac(identity, 'delete-code', named) : null,
    contentSha256: identity ? null : sha(content).toString('hex'), contentMissing: false,
  };
}

export const streamOf = (...pieces: Uint8Array[]): ReadableStream<Uint8Array> =>
  new ReadableStream({
    start(controller) {
      for (const piece of pieces) controller.enqueue(piece);
      controller.close();
    },
  });

export class MemoryStorage implements Storage {
  private readonly items = new Map<string, string>();
  get length() { return this.items.size; }
  clear() { this.items.clear(); }
  getItem(name: string) { return this.items.get(name) ?? null; }
  key(index: number) { return [...this.items.keys()][index] ?? null; }
  removeItem(name: string) { this.items.delete(name); }
  setItem(name: string, value: string) { this.items.set(name, value); }
}
