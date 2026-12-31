// The user's files, one folder at a time, their pictures, and deleting and recovering them.
import type { CacheAccessor } from '../accessors/cache.ts';
import type { RevealAccessor } from '../accessors/reveal.ts';
import { ServerError, type ServerAccessor } from '../accessors/server.ts';
import { cacheName, seal, unseal } from '../engines/cache.ts';
import { children, isErased } from '../engines/library.ts';
import type { Vault } from '../engines/vault.ts';
import type { ChangePage, FilePage, LibraryFile, Listing } from '../models.ts';

export type Report = (listing: Listing) => boolean;

export interface LibraryManager {
  /**
   * What is in a folder ("" for the top). "report" is given it as it grows, and answers false once it is no longer
   * wanted.
   */
  open(folder: string, report: Report): Promise<void>;
  /** What is in Recently deleted, reported the same way. */
  openDeleted(report: Report): Promise<void>;
  /** An address of the file's small picture, or null when there is none that can be opened. */
  thumbnail(file: LibraryFile): Promise<string | null>;
  remove(files: LibraryFile[]): Promise<void>;
  restore(files: LibraryFile[]): Promise<void>;
  erase(files: LibraryFile[]): Promise<void>;
  emptyBin(): Promise<void>;
}

/** Pictures asked for at once. */
const PICTURES = 6;
/** Pictures kept. */
const KEPT = 2000;
/** Files in one piece of what is remembered, when it is written anew. */
const PIECE = 2000;

type Change = LibraryFile | { id: string; erased: true };
/** Where to go on asking from. */
interface Mark {
  list: string;
  after: number;
}

export class DefaultLibraryManager implements LibraryManager {
  private readonly server: ServerAccessor;
  private readonly vault: Vault;
  private files = new Map<string, LibraryFile>();
  private list: string | null = null;
  private after = 0;
  private reading: Promise<void> | null = null;
  private again = false;
  private readonly listeners = new Set<() => boolean>();
  /** Set until the whole list has been read once. */
  private partial = true;
  private total = 0;
  private recalled = false;
  /** Changes in what is remembered, repeats included. */
  private remembered = 0;
  private readonly revealer: RevealAccessor | null;
  private readonly cache: CacheAccessor | null;
  private readonly pictures = new Map<string, Promise<string | null>>();
  private readonly waiting: (() => void)[] = [];
  private asking = 0;

  constructor(
    server: ServerAccessor, vault: Vault, revealer: RevealAccessor | null = null, cache: CacheAccessor | null = null,
  ) {
    this.server = server;
    this.vault = vault;
    this.revealer = revealer;
    this.cache = cache;
  }

  open(folder: string, report: Report): Promise<void> {
    // The server is told no folders of encrypted files, so for those the whole list is read and sorted out here.
    if (this.vault.identity) {
      return this.fromList(report, (files) => {
        const live = files.filter((file) => !file.deletedAt);
        return {
          folders: children(live.map((file) => file.folder), folder),
          files: live.filter((file) => file.folder === folder),
        };
      });
    }
    return this.fromServer(folder, report);
  }

  openDeleted(report: Report): Promise<void> {
    if (this.vault.identity) {
      return this.fromList(report, (files) => ({ folders: [], files: files.filter((file) => file.deletedAt) }));
    }
    return this.pages([], (after) => this.server.deleted(after), report);
  }

  private async fromServer(folder: string, report: Report): Promise<void> {
    const folders = children(await this.server.folders(), folder);
    // No file of an unencrypted account is at the top: one with no folder of its own is in its month's.
    if (!folder) {
      report({ folders, files: [] });
      return;
    }
    await this.pages(folders, (after) => this.server.list(folder, after), report);
  }

  private async pages(folders: string[], ask: (after: string | null) => Promise<FilePage>, report: Report): Promise<void> {
    const files: LibraryFile[] = [];
    let after: string | null = null;
    do {
      const page: FilePage = await ask(after);
      files.push(...await Promise.all(page.files.map((file) => this.vault.reveal(file))));
      if (!report({ folders, files: [...files] })) return;
      after = page.next;
    } while (after);
  }

  private fromList(report: Report, view: (files: LibraryFile[]) => Listing): Promise<void> {
    return this.update(() => {
      const files = [...this.files.values()];
      const reading = this.partial
        ? { done: files.filter((file) => !file.deletedAt).length, total: this.total }
        : undefined;
      return report({ ...view(files), reading });
    });
  }

  /**
   * Brings the list up to date, asking only for what changed. There is one read at a time, and whoever asks while it
   * runs is told of the rest of it, so a folder opened during the first read fills as that goes on.
   */
  private update(listener: () => boolean): Promise<void> {
    this.listeners.add(listener);
    // What is already held is shown at once.
    if (this.files.size && !listener()) this.listeners.delete(listener);
    if (this.reading) this.again = true;
    else this.reading = this.readAll();
    return this.reading;
  }

  private async readAll(): Promise<void> {
    try {
      await this.recall();
      do {
        this.again = false;
        await this.read();
      } while (this.again);
    } finally {
      this.reading = null;
      this.listeners.clear();
      this.revealer?.close();
    }
  }

  private tell(): void {
    for (const listener of this.listeners) {
      if (!listener()) this.listeners.delete(listener);
    }
  }

  private async read(again = false): Promise<void> {
    let live: number;
    try {
      let asked = this.server.changes(this.list, this.after);
      for (;;) {
        const page: ChangePage = await asked;
        const more = page.more && page.files.length > 0;
        // The next page is asked for while this one is opened.
        if (more) {
          asked = this.server.changes(page.list, page.next);
          asked.catch(() => {});
        }
        const changes = await this.reveal(page);
        this.apply(changes);
        this.list = page.list;
        this.after = page.next;
        this.total = live = page.liveCount;
        if (!more) this.partial = false;
        this.tell();
        await this.remember(changes);
        if (!more) break;
      }
    } catch (error) {
      if (again || !(error instanceof ServerError && error.code === 'list_reset')) throw error;
      return this.startOver();
    }
    // What is held must add up to what the server says it has.
    if (!again && live !== [...this.files.values()].filter((file) => !file.deletedAt).length) {
      return this.startOver();
    }
    if (this.remembered > 2 * this.files.size + PIECE) await this.rewrite();
  }

  private async reveal(page: ChangePage): Promise<Change[]> {
    const present = page.files.flatMap((change) => (isErased(change) ? [] : [change]));
    const revealed = this.revealer
      ? await this.revealer.reveal(present)
      : await Promise.all(present.map((file) => this.vault.reveal(file)));
    let next = 0;
    return page.files.map((change) => (isErased(change) ? change : revealed[next++]));
  }

  private apply(changes: Change[]): void {
    for (const change of changes) {
      if ('erased' in change) this.files.delete(change.id);
      else this.files.set(change.id, change);
    }
  }

  private async startOver(): Promise<void> {
    this.files = new Map();
    this.list = null;
    this.after = 0;
    this.partial = true;
    await this.forget();
    return this.read(true);
  }

  // What was read is remembered in the browser, sealed with a key that only the user's own key gives, so the next
  // visit asks only for what changed. A browser that will not keep it only makes that visit read everything again.

  private async recall(): Promise<void> {
    const identity = this.vault.identity;
    if (this.recalled || !this.cache || !identity) return;
    this.recalled = true;
    try {
      const held = await this.cache.load(cacheName(identity));
      if (!held) return;
      const mark = unseal(identity, held.mark) as Mark;
      for (const piece of held.pieces) {
        const changes = unseal(identity, piece) as Change[];
        this.apply(changes);
        this.remembered += changes.length;
      }
      this.list = mark.list;
      this.after = mark.after;
      // A first read that was cut off goes on from where it stopped.
      this.total = this.files.size;
      this.tell();
    } catch {
      this.files = new Map();
      await this.forget();
    }
  }

  private async remember(changes: Change[]): Promise<void> {
    const identity = this.vault.identity;
    if (!this.cache || !identity || !this.list) return;
    const mark: Mark = { list: this.list, after: this.after };
    try {
      await this.cache.append(
        cacheName(identity), changes.length ? seal(identity, changes) : null, seal(identity, mark));
      this.remembered += changes.length;
    } catch {
      // The pieces would no longer add up, so none are kept.
      await this.forget();
    }
  }

  private async rewrite(): Promise<void> {
    const identity = this.vault.identity;
    if (!this.cache || !identity || !this.list) return;
    const files = [...this.files.values()];
    const pieces: Uint8Array[] = [];
    for (let start = 0; start < files.length; start += PIECE) {
      pieces.push(seal(identity, files.slice(start, start + PIECE)));
    }
    try {
      await this.cache.replace(cacheName(identity), pieces, seal(identity, { list: this.list, after: this.after }));
      this.remembered = files.length;
    } catch {
      await this.forget();
    }
  }

  private async forget(): Promise<void> {
    this.remembered = 0;
    const identity = this.vault.identity;
    if (!this.cache || !identity) return;
    await this.cache.clear(cacheName(identity)).catch(() => {});
  }

  thumbnail(file: LibraryFile): Promise<string | null> {
    if (!file.hasThumbnail || file.unreadable) return Promise.resolve(null);
    let picture = this.pictures.get(file.id);
    if (!picture) {
      picture = this.load(file).catch(() => {
        this.pictures.delete(file.id);
        return null;
      });
      this.pictures.set(file.id, picture);
      if (this.pictures.size > KEPT) this.drop(this.pictures.keys().next().value!);
    }
    return picture;
  }

  private drop(id: string): void {
    void this.pictures.get(id)?.then((url) => url && URL.revokeObjectURL(url));
    this.pictures.delete(id);
  }

  private async load(file: LibraryFile): Promise<string | null> {
    while (this.asking >= PICTURES) await new Promise<void>((resolve) => this.waiting.push(resolve));
    this.asking++;
    try {
      const stored = await this.server.thumbnail(file.id);
      if (!stored) return null;
      const picture = await this.vault.openThumbnail(stored, file.id);
      return URL.createObjectURL(new Blob([picture], { type: 'image/jpeg' }));
    } finally {
      this.asking--;
      this.waiting.shift()?.();
    }
  }

  async remove(files: LibraryFile[]): Promise<void> {
    await this.each(files, (file) => this.server.remove(file.id));
  }

  async restore(files: LibraryFile[]): Promise<void> {
    await this.each(files, (file) => this.server.restore(file.id));
  }

  async erase(files: LibraryFile[]): Promise<void> {
    await this.each(files, (file) => this.server.erase(file.id));
  }

  emptyBin(): Promise<void> {
    return this.server.emptyBin();
  }

  /** One after the other. One already gone, as another device may have done it, does not stop the rest. */
  private async each(files: LibraryFile[], act: (file: LibraryFile) => Promise<void>): Promise<void> {
    for (const file of files) {
      try {
        await act(file);
      } catch (error) {
        if (!(error instanceof ServerError && error.status === 404)) throw error;
      }
    }
  }
}
