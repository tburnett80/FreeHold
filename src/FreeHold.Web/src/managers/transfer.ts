// Getting files' content: decrypted as it arrives, checked, and shown, played or saved.
import { downloadZip } from 'client-zip';
import { sha256 } from '@noble/hashes/sha2.js';
import { gather, type Opened, type OutputAccessor } from '../accessors/output.ts';
import type { PictureAccessor } from '../accessors/pictures.ts';
import type { ServerAccessor } from '../accessors/server.ts';
import { chunkCount, chunkStream, openHeader, plainSize, SEALED_CHUNK, CHUNK, type Payload } from '../engines/age.ts';
import { entries, split, type Entry } from '../engines/archive.ts';
import { collect, concat, toHex } from '../engines/bytes.ts';
import { isHeic } from '../engines/library.ts';
import { saveThumbnail } from '../engines/thumbnail.ts';
import { contentTag, type Vault } from '../engines/vault.ts';
import { asText, audioType, TEXT_BYTES } from '../engines/view.ts';
import type { ByteSource, LibraryFile } from '../models.ts';

export interface TransferManager {
  /** An address to show a picture from, made viewable where the browser needs it. */
  picture(file: LibraryFile): Promise<Opened>;
  /** An address to play a video from. */
  video(file: LibraryFile): Promise<Opened>;
  /** An address to play audio from. */
  audio(file: LibraryFile): Promise<Opened>;
  /** An address of a PDF, for the browser's own viewer. A PDF with no small picture is given one. */
  pdf(file: LibraryFile): Promise<Pdf>;
  /** A file's text, or the start of a long one. */
  text(file: LibraryFile): Promise<Text>;
  save(file: LibraryFile): Promise<void>;
  /** Saves several as a zip, or as a few when they are too large to gather at once. */
  saveZip(files: LibraryFile[], name: string): Promise<void>;
}

export interface Pdf extends Opened {
  /** The small picture that was made and saved, or null when none was. */
  preview: Promise<Uint8Array<ArrayBuffer> | null>;
}

export interface Text {
  /** Null when the file does not hold text. */
  text: string | null;
  /** Whether the file goes on after what is given. */
  cut: boolean;
}

/** Enough to hold any header this app or the age tool writes for one key. */
const HEADER_BYTES = 4096;
/** The most one zip holds where it has to be gathered before it is saved. */
const GATHERED_ZIP_BYTES = 2 * 1024 ** 3;

export class DefaultTransferManager implements TransferManager {
  private readonly server: ServerAccessor;
  private readonly vault: Vault;
  private readonly output: OutputAccessor;
  private readonly pictures: PictureAccessor;

  constructor(server: ServerAccessor, vault: Vault, output: OutputAccessor, pictures: PictureAccessor) {
    this.server = server;
    this.vault = vault;
    this.output = output;
    this.pictures = pictures;
  }

  async picture(file: LibraryFile): Promise<Opened> {
    let picture = new Blob([await collect(this.whole(file))], { type: file.contentType });
    if (isHeic(file)) picture = await this.pictures.viewable(picture);
    const url = URL.createObjectURL(picture);
    return { url, close: () => URL.revokeObjectURL(url) };
  }

  async video(file: LibraryFile): Promise<Opened> {
    return this.output.open(await this.source(file));
  }

  async audio(file: LibraryFile): Promise<Opened> {
    return this.output.open({ ...await this.source(file), contentType: audioType(file) });
  }

  async pdf(file: LibraryFile): Promise<Pdf> {
    // Never the type the file came with: a page at this address is the app's own, so it must only ever be a PDF.
    const content = await gather(this.whole(file), 'application/pdf');
    const url = URL.createObjectURL(content);
    const preview = file.hasThumbnail ? Promise.resolve(null) : this.preview(file.id, content);
    return { url, preview, close: () => URL.revokeObjectURL(url) };
  }

  private async preview(id: string, content: Blob): Promise<Uint8Array<ArrayBuffer> | null> {
    const picture = await this.pictures.thumbnail(content, 'application/pdf');
    if (!picture) return null;
    try {
      await saveThumbnail(this.server, this.vault, id, picture);
      return picture;
    } catch {
      // The PDF still opens. It is tried again the next time.
      return null;
    }
  }

  async text(file: LibraryFile): Promise<Text> {
    const source = await this.source(file);
    const cut = source.size > TEXT_BYTES;
    // A whole file is checked against what was backed up. The start of a long one cannot be.
    const bytes = await collect(cut ? source.read({ start: 0, end: TEXT_BYTES - 1 }) : this.whole(file));
    return { text: asText(bytes, cut), cut };
  }

  save(file: LibraryFile): Promise<void> {
    return this.output.save(file.name, file.contentType, file.sizeBytes, () => this.whole(file));
  }

  async saveZip(files: LibraryFile[], name: string): Promise<void> {
    const all = entries(files);
    const parts = this.output.streams ? [all] : split(all, GATHERED_ZIP_BYTES);
    for (const [index, part] of parts.entries()) {
      const partName = parts.length > 1 ? `${name} (${index + 1} of ${parts.length}).zip` : `${name}.zip`;
      await this.output.save(partName, 'application/zip', null, () => this.zip(part));
    }
  }

  private zip(part: Entry[]): ReadableStream<Uint8Array> {
    const whole = (file: LibraryFile) => this.whole(file);
    function* each() {
      // Taken one at a time, so a file is only asked for once the one before is written.
      for (const { file, path } of part) {
        yield {
          name: path,
          lastModified: new Date(file.takenAt ?? file.uploadedAt),
          input: whole(file),
        };
      }
    }
    return downloadZip(each()).body!;
  }

  private async source(file: LibraryFile): Promise<ByteSource> {
    const payload = await this.payload(file);
    return {
      name: file.name,
      contentType: file.contentType,
      size: payload ? plainSize(file.storedBytes, payload) : file.storedBytes,
      read: (range) => (range ? this.part(file, payload, range) : this.whole(file)),
    };
  }

  /** Null for a file stored as it is. */
  private async payload(file: LibraryFile): Promise<Payload | null> {
    if (!file.key) return null;
    const identity = this.vault.holder(file.key);
    const end = Math.min(file.storedBytes, HEADER_BYTES) - 1;
    const prefix = await (await this.server.download(file.id, { start: 0, end })).arrayBuffer();
    return openHeader(new Uint8Array(prefix), identity.secret);
  }

  /** The whole original. It fails at the end, before the last piece is given out, when it is not what was sent. */
  private whole(file: LibraryFile): ReadableStream<Uint8Array> {
    let reader: ReadableStreamDefaultReader<Uint8Array> | null = null;
    let held: Uint8Array | null = null;
    const stored = sha256.create();
    const original = sha256.create();
    let bytes = 0;
    const stop = new AbortController();

    const open = async () => {
      if (file.unreadable) throw new Error(`${file.name}: this file cannot be opened with your key.`);
      const identity = file.key ? this.vault.holder(file.key) : null;
      const response = await this.server.download(file.id, undefined, stop.signal);
      let body = response.body!.pipeThrough(new TransformStream<Uint8Array, Uint8Array>({
        transform: (chunk, controller) => {
          stored.update(chunk);
          controller.enqueue(chunk);
        },
      }));
      if (identity) body = await decrypted(body, file.storedBytes, identity.secret);
      return body.getReader();
    };

    const check = () => {
      if (toHex(stored.digest()) !== file.storedSha256) {
        throw new Error(`${file.name} arrived damaged. Try again.`);
      }
      // On an encrypted account only the tag shows that the content is the user's own, also for a file the server
      // has not encrypted yet.
      const identity = this.vault.identity;
      const checksum = original.digest();
      if (identity && file.contentTag !== contentTag(identity, bytes, checksum)) {
        throw new Error(`${file.name} is not the file that was backed up.`);
      }
    };

    return new ReadableStream<Uint8Array>({
      async pull(controller) {
        reader ??= await open();
        for (;;) {
          const { done, value } = await reader.read();
          if (done) {
            check();
            if (held) controller.enqueue(held);
            controller.close();
            return;
          }
          original.update(value);
          bytes += value.length;
          const ready = held;
          held = value;
          if (ready) {
            controller.enqueue(ready);
            return;
          }
        }
      },
      async cancel() {
        stop.abort();
        await reader?.cancel().catch(() => {});
      },
    });
  }

  /** Part of a file, for a player. Each piece of an encrypted one is still proved intact as it is decrypted. */
  private part(
    file: LibraryFile, payload: Payload | null, range: { start: number; end: number },
  ): ReadableStream<Uint8Array> {
    const stop = new AbortController();
    let reader: ReadableStreamDefaultReader<Uint8Array> | null = null;
    let skip = 0;
    let left = range.end - range.start + 1;

    const open = async () => {
      if (!payload) return (await this.server.download(file.id, range, stop.signal)).body!.getReader();
      const count = chunkCount(file.storedBytes, payload);
      const first = Math.floor(range.start / CHUNK);
      const last = Math.floor(range.end / CHUNK);
      skip = range.start - first * CHUNK;
      const stored = {
        start: payload.start + first * SEALED_CHUNK,
        end: Math.min(file.storedBytes, payload.start + (last + 1) * SEALED_CHUNK) - 1,
      };
      const response = await this.server.download(file.id, stored, stop.signal);
      return response.body!.pipeThrough(chunkStream(payload, first, last, count)).getReader();
    };

    return new ReadableStream<Uint8Array>({
      async pull(controller) {
        reader ??= await open();
        for (;;) {
          const { done, value } = await reader.read();
          if (done) {
            controller.close();
            return;
          }
          const piece = value.subarray(skip, skip + left);
          skip = Math.max(0, skip - value.length);
          left -= piece.length;
          if (piece.length) {
            controller.enqueue(piece);
            return;
          }
        }
      },
      async cancel() {
        stop.abort();
        await reader?.cancel().catch(() => {});
      },
    });
  }
}

/** Decrypts a whole file as it arrives. */
async function decrypted(
  body: ReadableStream<Uint8Array>, storedBytes: number, identity: string,
): Promise<ReadableStream<Uint8Array>> {
  const reader = body.getReader();
  let start = new Uint8Array(0);
  let done = false;
  while (!done && start.length < Math.min(storedBytes, HEADER_BYTES)) {
    const next = await reader.read();
    done = next.done;
    if (next.value) start = concat(start, next.value);
  }
  const payload = await openHeader(start, identity);
  const count = chunkCount(storedBytes, payload);
  const rest = new ReadableStream<Uint8Array>({
    start: (controller) => controller.enqueue(start.subarray(payload.start)),
    async pull(controller) {
      const next = await reader.read();
      if (next.done) controller.close();
      else controller.enqueue(next.value);
    },
    cancel: (reason) => reader.cancel(reason),
  });
  return rest.pipeThrough(chunkStream(payload, 0, count - 1, count));
}
