// Sending files: encrypted here for an encrypted account, in pieces, one file after the other.
import { sha256 } from '@noble/hashes/sha2.js';
import type { PictureAccessor } from '../accessors/pictures.ts';
import { ServerError, SignedOutError, type ServerAccessor, type UploadDetails } from '../accessors/server.ts';
import { toHex } from '../engines/bytes.ts';
import { EXIF_BYTES, newId, takenAt, typeOf } from '../engines/media.ts';
import { sealedPart, sealedSize, sealing } from '../engines/seal.ts';
import { saveThumbnail } from '../engines/thumbnail.ts';
import { contentTag, fileSecrets, type Vault } from '../engines/vault.ts';

export interface UploadJob {
  /** Kept when the job is tried again, so what already arrived is not sent twice. */
  id: string;
  file: File;
  name: string;
  /** Empty for the top. */
  folder: string;
  groupId: string | null;
  /** Files that go to Recently deleted once this one has arrived. */
  replaces: string[];
}

export interface UploadManager {
  /** "sent" is told how much of the file has left, from 0 to 1. */
  send(job: UploadJob, sent: (part: number) => void, signal?: AbortSignal): Promise<void>;
}

/** Whether nothing else can be sent either, so there is no point going on. */
export function stopsAll(error: unknown): boolean {
  return error instanceof SignedOutError || (error instanceof ServerError
    && (error.status === 507 || error.status === 403
      || ['encryption_required', 'wrong_key', 'encryption_in_progress'].includes(error.code)));
}

/** How much is sent at once. Only this much of an encrypted file is held in memory. */
const PIECE_BYTES = 8 * 1024 * 1024;
/** Read at a time while a file's checksum is worked out. */
const READ_BYTES = 1024 * 1024;
/** How often a piece is tried before the file is given up. */
const TRIES = 4;

export class DefaultUploadManager implements UploadManager {
  private readonly server: ServerAccessor;
  private readonly vault: Vault;
  private readonly pictures: PictureAccessor;
  private readonly pieceBytes: number;
  private readonly wait: (milliseconds: number) => Promise<unknown>;

  constructor(
    server: ServerAccessor, vault: Vault, pictures: PictureAccessor, pieceBytes = PIECE_BYTES,
    wait: (milliseconds: number) => Promise<unknown> = (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
  ) {
    this.server = server;
    this.vault = vault;
    this.pictures = pictures;
    this.pieceBytes = pieceBytes;
    this.wait = wait;
  }

  async send(job: UploadJob, sent: (part: number) => void, signal?: AbortSignal): Promise<void> {
    const contentType = typeOf(job.name, job.file.type);
    const taken = contentType.startsWith('image/')
      ? takenAt(new Uint8Array(await job.file.slice(0, EXIF_BYTES).arrayBuffer()))
      : null;
    const { details, part } = await this.prepare(job, contentType, taken, signal);
    await this.pieces(job.id, details, part, sent, signal);
    await this.picture(job, contentType);
    for (const old of job.replaces) {
      try {
        await this.server.remove(old);
      } catch (error) {
        // Gone already, as another device may have deleted it.
        if (!(error instanceof ServerError && error.status === 404)) throw error;
      }
    }
  }

  /** What to say about the file, and how to get any part of what is to be sent. */
  private async prepare(job: UploadJob, contentType: string, taken: string | null, signal?: AbortSignal): Promise<{
    details: UploadDetails;
    part: (from: number, to: number) => Promise<Blob>;
  }> {
    const { file, name, folder, groupId } = job;
    const checksum = await digest(file.size, (from, to) => Promise.resolve(file.slice(from, to)), signal);
    const identity = this.vault.identity;
    if (!identity) {
      return {
        details: {
          sizeBytes: file.size, sha256: checksum, groupId, sealed: null,
          plain: { name, contentType, folder, takenAt: taken },
        },
        part: (from, to) => Promise.resolve(file.slice(from, to)),
      };
    }
    const made = sealing(identity.publicKey, fileSecrets(identity, checksum));
    const size = sealedSize(made, file.size);
    const part = async (from: number, to: number) => new Blob([await sealedPart(made, file, from, to)]);
    const info = await this.vault.sealDetails({
      name, contentType, takenAt: taken, folder: folder || '/', sha256: toHex(checksum), sizeBytes: file.size,
    });
    return {
      details: {
        sizeBytes: size, sha256: await digest(size, part, signal), groupId, plain: null,
        sealed: { key: identity.publicKey, info, contentTag: contentTag(identity, file.size, checksum) },
      },
      part,
    };
  }

  private async pieces(
    id: string, details: UploadDetails, part: (from: number, to: number) => Promise<Blob>,
    sent: (part: number) => void, signal?: AbortSignal,
  ): Promise<void> {
    let offset: number | null = await this.server.uploadOffset(id);
    let failed = 0;
    // What the server has in full is sent once more, empty, so that a lost answer does not look like a failure.
    while (offset !== null) {
      signal?.throwIfAborted();
      const from = Math.min(offset, details.sizeBytes);
      sent(details.sizeBytes ? from / details.sizeBytes : 0);
      const piece = await part(from, Math.min(from + this.pieceBytes, details.sizeBytes));
      try {
        offset = await this.server.upload(id, from, piece, details, signal);
        failed = 0;
      } catch (error) {
        if (signal?.aborted || !passing(error) || ++failed >= TRIES) throw error;
        await this.wait(1000 * 2 ** failed);
        offset = await this.server.uploadOffset(id);
      }
    }
    sent(1);
  }

  private async picture(job: UploadJob, contentType: string): Promise<void> {
    const picture = await this.pictures.thumbnail(job.file, contentType);
    if (!picture) return;
    try {
      await saveThumbnail(this.server, this.vault, job.id, picture);
    } catch (error) {
      if (stopsAll(error)) throw error;
    }
  }
}

/** Worth trying again: the connection broke, or the server was not ready. */
function passing(error: unknown): boolean {
  if (error instanceof ServerError) {
    return ['offset_mismatch', 'upload_in_progress', 'upload_stalled', 'busy'].includes(error.code)
      || [502, 503, 504].includes(error.status);
  }
  return error instanceof TypeError;
}

async function digest(
  size: number, part: (from: number, to: number) => Promise<Blob>, signal?: AbortSignal,
): Promise<Uint8Array> {
  const hash = sha256.create();
  for (let from = 0; from < size; from += READ_BYTES) {
    signal?.throwIfAborted();
    hash.update(new Uint8Array(await (await part(from, Math.min(from + READ_BYTES, size))).arrayBuffer()));
  }
  return hash.digest();
}

export const newJob = (file: File, name: string, folder: string, groupId: string | null): UploadJob =>
  ({ id: newId(), file, name, folder, groupId, replaces: [] });
