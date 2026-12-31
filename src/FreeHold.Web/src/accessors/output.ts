// Saving and playing what the app has decrypted. Where the page is secure, a service worker streams it, so only the
// piece in hand is in memory. Elsewhere the whole of it is gathered first.
import type { ByteSource } from '../models.ts';

export interface Opened {
  url: string;
  close(): void;
}

export interface OutputAccessor {
  /** Whether what is saved goes to disk as it arrives. */
  readonly streams: boolean;
  /** An address the page can show or play the source from. */
  open(source: ByteSource): Promise<Opened>;
  /** Saves a file under "name". "size" is given when it is known. */
  save(name: string, contentType: string, size: number | null, read: () => ReadableStream<Uint8Array>): Promise<void>;
}

/** Gathers the whole file. The pieces become parts of a Blob as they come, which lets the browser keep them on disk. */
export async function gather(stream: ReadableStream<Uint8Array>, type: string): Promise<Blob> {
  const reader = stream.getReader();
  let parts: Blob[] = [];
  let pieces: Uint8Array<ArrayBuffer>[] = [];
  let length = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (value) {
      pieces.push(new Uint8Array(value));
      length += value.length;
    }
    if (done || length >= 8 * 1024 * 1024) {
      parts.push(new Blob(pieces));
      pieces = [];
      length = 0;
    }
    if (done) return new Blob(parts, { type });
  }
}

export class BlobOutputAccessor implements OutputAccessor {
  readonly streams = false;
  private readonly page: Document;

  constructor(page: Document) {
    this.page = page;
  }

  async open(source: ByteSource): Promise<Opened> {
    const url = URL.createObjectURL(await gather(source.read(), source.contentType));
    return { url, close: () => URL.revokeObjectURL(url) };
  }

  async save(
    name: string, contentType: string, _size: number | null, read: () => ReadableStream<Uint8Array>,
  ): Promise<void> {
    const url = URL.createObjectURL(await gather(read(), contentType));
    const link = this.page.createElement('a');
    link.href = url;
    link.download = name;
    link.click();
    // The browser reads it after the click returns.
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
  }
}

interface Job {
  name: string;
  contentType: string;
  size: number | null;
  attachment: boolean;
  read(range?: { start: number; end: number }): ReadableStream<Uint8Array>;
  /** Told when a whole read ends, so a save can report a failure. */
  done?(error?: unknown): void;
}

/** Hands a stream to the service worker a piece at a time, as it asks. */
export function serve(job: Job, port: MessagePort, range?: { start: number; end: number }): void {
  let reader: ReadableStreamDefaultReader<Uint8Array> | null = null;
  port.onmessage = async ({ data }: MessageEvent<'pull' | 'cancel'>) => {
    try {
      reader ??= job.read(range).getReader();
      if (data === 'cancel') {
        port.close();
        await reader.cancel();
        job.done?.(new Error('The download was cancelled.'));
        return;
      }
      const { done, value } = await reader.read();
      if (done) {
        port.postMessage({ done: true });
        port.close();
        job.done?.();
      } else {
        // A copy of its own, so that handing it over takes nothing else with it.
        const chunk = value.slice();
        port.postMessage({ chunk }, [chunk.buffer]);
      }
    } catch (error) {
      port.postMessage({ error: String(error) });
      port.close();
      job.done?.(error);
    }
  };
}

export class StreamingOutputAccessor implements OutputAccessor {
  readonly streams = true;
  private readonly jobs = new Map<string, Job>();
  private readonly workers: ServiceWorkerContainer;
  private readonly page: Document;

  constructor(workers: ServiceWorkerContainer, page: Document) {
    this.workers = workers;
    this.page = page;
    workers.addEventListener('message', (event) => {
      const { type, id, range } = event.data as { type: string; id: string; range?: { start: number; end: number } };
      const port = event.ports[0];
      if (type !== 'open' || !port) return;
      const job = this.jobs.get(id);
      if (job) serve(job, port, range);
      else port.postMessage({ error: 'gone' });
    });
    workers.startMessages();
  }

  async open(source: ByteSource): Promise<Opened> {
    const id = await this.register({
      name: source.name, contentType: source.contentType, size: source.size, attachment: false,
      read: (range) => source.read(range ?? { start: 0, end: source.size - 1 }),
    });
    const awake = setInterval(() => void this.send({ type: 'ping' }), 10_000);
    return {
      url: this.address(id, source.name),
      close: () => {
        clearInterval(awake);
        this.jobs.delete(id);
        void this.send({ type: 'forget', id });
      },
    };
  }

  async save(
    name: string, contentType: string, size: number | null, read: () => ReadableStream<Uint8Array>,
  ): Promise<void> {
    let done!: (error?: unknown) => void;
    const finished = new Promise<void>((resolve, reject) => {
      done = (error) => (error ? reject(error) : resolve());
    });
    const id = await this.register({ name, contentType, size, attachment: true, read: () => read(), done });
    const awake = setInterval(() => void this.send({ type: 'ping' }), 10_000);
    // A frame of its own, so the download starts without leaving the page.
    const frame = this.page.createElement('iframe');
    frame.hidden = true;
    frame.src = this.address(id, name);
    this.page.body.append(frame);
    try {
      await finished;
    } finally {
      clearInterval(awake);
      this.jobs.delete(id);
      void this.send({ type: 'forget', id });
      setTimeout(() => frame.remove(), 60_000);
    }
  }

  private address(id: string, name: string): string {
    return `/app/stream/${id}/${encodeURIComponent(name)}`;
  }

  private async register(job: Job): Promise<string> {
    const id = Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
    this.jobs.set(id, job);
    await this.send({
      type: 'job', id, name: job.name, contentType: job.contentType, size: job.size, attachment: job.attachment,
    });
    return id;
  }

  /** Waits for the worker to have taken the message in. */
  private async send(message: object): Promise<void> {
    const worker = (await this.workers.ready).active!;
    const channel = new MessageChannel();
    await new Promise<void>((resolve) => {
      channel.port1.onmessage = () => resolve();
      worker.postMessage(message, [channel.port2]);
    });
    channel.port1.close();
  }
}
