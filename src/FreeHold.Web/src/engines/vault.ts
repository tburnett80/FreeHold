// What the user's private key can tell. It matches VaultEngine.swift of the iPhone app byte for byte: the codes and
// tags tie what the server holds to the key, so the server cannot make anything up or pass one thing off as another.
import { hkdf } from '@noble/hashes/hkdf.js';
import { hmac } from '@noble/hashes/hmac.js';
import { sha256 } from '@noble/hashes/sha2.js';
import { bech32 } from '@scure/base';
import type { LibraryFile, RecordKind, ServerFile, ServerRecord, StoredThumbnail } from '../models.ts';
import { decryptBytes, payloadOf } from './age.ts';
import { concat, fromBase64, fromHex, int64, text, toHex, utf8 } from './bytes.ts';
import type { Identity } from './keyFile.ts';
import { sealBytes, type Secrets } from './seal.ts';

interface Details {
  name: string;
  contentType: string;
  takenAt?: string | null;
  folder?: string | null;
  sha256: string;
  sizeBytes: number;
  editOf?: string | null;
}

export function derive(
  identity: Identity, purpose: string, salt: Uint8Array = new Uint8Array(0), length = 32,
): Uint8Array {
  const secret = bech32.decodeToBytes(identity.secret).bytes;
  return hkdf(sha256, secret, salt, utf8(`freehold/v1/${purpose}`), length);
}

/** The values a file with this checksum is encrypted with, as the iPhone app works them out. */
export function fileSecrets(identity: Identity, checksum: Uint8Array): Secrets {
  return {
    fileKey: derive(identity, 'file-key', checksum, 16),
    ephemeralKey: derive(identity, 'ephemeral-key', checksum),
    nonce: derive(identity, 'payload-nonce', checksum, 16),
  };
}

function code(identity: Identity, purpose: string, signed: Uint8Array): string {
  return toHex(hmac(sha256, derive(identity, purpose), signed));
}

/** Recognises content without telling the server what it is. */
export function contentTag(identity: Identity, sizeBytes: number, checksum: Uint8Array): string {
  return code(identity, 'content-tag', concat(checksum, int64(sizeBytes)));
}

export function thumbnailCode(identity: Identity, fileId: string, payloadSha256: Uint8Array): string {
  return code(identity, 'thumbnail-code', concat(utf8(`${fileId.toLowerCase()}\n`), payloadSha256));
}

function named(kind: RecordKind, id: string, editedAt: string): Uint8Array {
  const seconds = Math.floor(Date.parse(editedAt) / 1000);
  return concat(utf8(`${kind}\n${id.toLowerCase()}\n`), int64(seconds));
}

export function recordCode(
  identity: Identity, kind: RecordKind, id: string, editedAt: string, payloadSha256: Uint8Array,
): string {
  return code(identity, 'record-code', concat(named(kind, id, editedAt), payloadSha256));
}

export function deleteCode(identity: Identity, kind: RecordKind, id: string, editedAt: string): string {
  return code(identity, 'delete-code', named(kind, id, editedAt));
}

/** A name from the details becomes the name of a saved file, so it must not lead anywhere else. */
export function safeName(name: string): string {
  const last = name.split(/[/\\]/).filter(Boolean).pop() ?? '';
  return last === '' || last === '.' || last === '..' ? 'file' : last;
}

function safeFolder(folder: string): string {
  return folder.split(/[/\\]/).filter((part) => part !== '' && part !== '.' && part !== '..').join('/');
}

export class Vault {
  /** Null for an account that is not encrypted. */
  readonly identity: Identity | null;

  constructor(identity: Identity | null) {
    this.identity = identity;
  }

  /** Fills in what the server is not told about a file. */
  async reveal(file: ServerFile): Promise<LibraryFile> {
    const month = file.takenAt?.slice(0, 7) ?? '';
    const known: LibraryFile = {
      id: file.id,
      name: file.name ?? 'Cannot be opened',
      contentType: file.contentType ?? 'application/octet-stream',
      storedBytes: file.sizeBytes,
      storedSha256: toHex(fromBase64(file.sha256)),
      sizeBytes: file.sizeBytes,
      sha256: toHex(fromBase64(file.sha256)),
      takenAt: file.takenAt,
      month,
      // "/" is the top of the library.
      folder: file.folder === '/' ? '' : file.folder ?? (month ? month.replace('-', '/') : 'Undated'),
      groupId: file.groupId,
      editOf: file.editOf,
      uploadedAt: file.uploadedAt,
      deletedAt: file.deletedAt,
      eraseAt: file.eraseAt,
      hasThumbnail: file.hasThumbnail,
      contentTag: file.contentTag,
      key: file.key,
      unreadable: false,
    };
    if (!file.info) return known;
    try {
      const identity = this.holder(file.key);
      const details = JSON.parse(text(await decryptBytes(fromBase64(file.info), identity.secret))) as Details;
      // Only someone with the private key can make the tag, so this ties the details to the file.
      if (file.contentTag !== contentTag(identity, details.sizeBytes, fromHex(details.sha256))) throw new Error();
      const taken = details.takenAt?.slice(0, 7) ?? '';
      return {
        ...known,
        name: safeName(details.name),
        contentType: details.contentType,
        takenAt: details.takenAt ?? null,
        month: taken,
        folder: safeFolder(details.folder ?? (taken ? taken.replace('-', '/') : 'Undated')),
        sizeBytes: details.sizeBytes,
        sha256: details.sha256,
        editOf: file.editOf ?? details.editOf?.toLowerCase() ?? null,
      };
    } catch {
      return { ...known, unreadable: true };
    }
  }

  async openThumbnail(stored: StoredThumbnail, fileId: string): Promise<Uint8Array<ArrayBuffer>> {
    if (!this.identity) return concat(stored.content);
    const identity = this.holder(stored.key);
    if (stored.code !== thumbnailCode(identity, fileId, sha256(payloadOf(stored.content)))) {
      throw new Error('This picture was not made with your key.');
    }
    return decryptBytes(stored.content, identity.secret);
  }

  /** The content of a contact or event, when it arrived whole and, if encrypted, was made with the user's key. */
  async openRecord(record: ServerRecord, kind: RecordKind): Promise<Uint8Array<ArrayBuffer>> {
    if (record.contentMissing || !record.content) throw new Error('The server has lost the content of this entry.');
    const content = fromBase64(record.content);
    if (!this.identity) {
      if (record.contentSha256 && record.contentSha256 !== toHex(sha256(content))) {
        throw new Error('This entry arrived damaged. Refresh to ask for it again.');
      }
      return content;
    }
    const identity = this.holder(record.key);
    const expected = recordCode(identity, kind, record.id, record.contentEditedAt, sha256(payloadOf(content)));
    if (!record.key || record.code !== expected) throw new Error('This entry was not made with your key.');
    return decryptBytes(content, identity.secret);
  }

  /** Whether a delete is one the user made. An unsigned one is ignored, as the phone does. */
  isDeleted(record: ServerRecord, kind: RecordKind): boolean {
    if (!record.deletedAt) return false;
    if (!this.identity) return true;
    return record.deleteCode === deleteCode(this.identity, kind, record.id, record.editedAt);
  }

  /** "details" as an encrypted file's or folder's details. */
  async sealDetails(details: object): Promise<Uint8Array<ArrayBuffer>> {
    const identity = this.holder(null);
    return sealBytes(utf8(JSON.stringify(details)), identity.publicKey);
  }

  async openDetails<T>(info: string, key: string | null): Promise<T> {
    return JSON.parse(text(await decryptBytes(fromBase64(info), this.holder(key).secret))) as T;
  }

  /** The key that opens what is marked with "publicKey". */
  holder(publicKey: string | null): Identity {
    if (!this.identity || (publicKey !== null && publicKey !== this.identity.publicKey)) {
      throw new Error('This is locked to a key that is not open here.');
    }
    return this.identity;
  }
}
