// Opens many files' details on threads of their own, so that the page stays usable while thousands are read.
import type { Identity } from '../engines/keyFile.ts';
import type { LibraryFile, ServerFile } from '../models.ts';

export interface RevealAccessor {
  /** In the order given. */
  reveal(files: ServerFile[]): Promise<LibraryFile[]>;
  /** Ends the threads, and with them their copies of the key. The next call starts new ones. */
  close(): void;
}

/** What a thread is asked. It answers with the files. */
export interface RevealRequest {
  identity: Identity;
  files: ServerFile[];
}

/** Fewer than this are not worth another thread. */
const SHARE = 50;

export class WorkerRevealAccessor implements RevealAccessor {
  private readonly identity: Identity;
  private readonly create: () => Worker;
  private readonly most: number;
  private workers: Worker[] = [];

  constructor(identity: Identity, create: () => Worker, most: number) {
    this.identity = identity;
    this.create = create;
    this.most = most;
  }

  async reveal(files: ServerFile[]): Promise<LibraryFile[]> {
    const count = Math.min(this.most, Math.ceil(files.length / SHARE));
    const size = Math.ceil(files.length / count);
    const shares = Array.from({ length: count }, (_, i) => files.slice(i * size, (i + 1) * size));
    return (await Promise.all(shares.map((share, i) => this.ask(i, share)))).flat();
  }

  close(): void {
    for (const worker of this.workers) worker.terminate();
    this.workers = [];
  }

  private ask(place: number, files: ServerFile[]): Promise<LibraryFile[]> {
    const worker = (this.workers[place] ??= this.create());
    return new Promise((resolve, reject) => {
      worker.onmessage = ({ data }: MessageEvent<LibraryFile[]>) => resolve(data);
      worker.onerror = () => reject(new Error('Your files could not be read. Reload the page.'));
      const request: RevealRequest = { identity: this.identity, files };
      worker.postMessage(request);
    });
  }
}
