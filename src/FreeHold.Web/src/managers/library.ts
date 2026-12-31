// The user's files, one folder at a time, their pictures, and deleting and recovering them.
import type { CacheAccessor } from '../accessors/cache.ts';
import type { RevealAccessor } from '../accessors/reveal.ts';
import { ServerError, type ServerAccessor } from '../accessors/server.ts';
import { cacheName, seal, unseal } from '../engines/cache.ts';
import { children, isErased, wholeItems } from '../engines/library.ts';
import { newId } from '../engines/media.ts';
import { dateFolder, freeName, isDateFolder, isWithin, parentOf, sameName } from '../engines/naming.ts';
import type { Vault } from '../engines/vault.ts';
import { base64 } from '../engines/bytes.ts';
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
  /** Takes a small picture that was just saved for the file, so that it shows without asking the server. */
  keepThumbnail(file: LibraryFile, picture: Uint8Array<ArrayBuffer>): void;
  remove(files: LibraryFile[]): Promise<void>;
  restore(files: LibraryFile[]): Promise<void>;
  erase(files: LibraryFile[]): Promise<void>;
  emptyBin(): Promise<void>;
  /** Every folder there is, as whole paths. */
  folders(): Promise<string[]>;
  /** The files directly in a folder ("" for the top), all of them. */
  filesIn(folder: string): Promise<LibraryFile[]>;
  /** The files in a folder and in the folders below it. */
  filesUnder(folder: string): Promise<LibraryFile[]>;
  createFolder(path: string): Promise<void>;
  /** Makes those that are not there yet. */
  makeFolders(paths: string[]): Promise<void>;
  /** Gives a file another name or folder. */
  change(file: LibraryFile, to: { name?: string; folder?: string }): Promise<void>;
  /** How many would get a name that another file in their folder has. */
  clashes(changes: Relocation[]): Promise<number>;
  /** Renames and moves files. Where a name is taken, the other file goes to Recently deleted, or this one is numbered. */
  relocate(changes: Relocation[], taken: 'replace' | 'both'): Promise<void>;
  /** Renames or moves a folder and everything in it, one file after the other. "done" is told how many are left. */
  moveFolder(from: string, to: string, left?: (files: number) => void): Promise<void>;
  /** Its files go to Recently deleted. */
  deleteFolder(folder: string): Promise<void>;
  /** Makes folders that are about to be emptied stay. */
  keepFolders(folders: string[]): Promise<void>;
}

/** A file and the name and folder it is to have. */
export interface Relocation {
  file: LibraryFile;
  name: string;
  folder: string;
}

/** A folder the user made, with its path opened. */
interface Stored {
  id: string;
  path: string;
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

  async open(folder: string, report: Report): Promise<void> {
    // The server is told no folders of encrypted files, so for those the whole list is read and sorted out here.
    if (this.vault.identity) {
      let made: string[] = [];
      const view = (files: LibraryFile[]) => {
        const live = files.filter((file) => !file.deletedAt);
        return {
          folders: children([...live.map((file) => file.folder), ...made], folder),
          files: live.filter((file) => file.folder === folder),
        };
      };
      // The list is shown as it is read, without waiting for the folders that were made.
      const [, stored] = await Promise.all([this.fromList(report, view), this.stored()]);
      made = stored.map((each) => each.path);
      if (made.length) report(view([...this.files.values()]));
      return;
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
    await this.pages(folders, (after) => this.server.list(folder || '/', after), report);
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

  keepThumbnail(file: LibraryFile, picture: Uint8Array<ArrayBuffer>): void {
    this.drop(file.id);
    file.hasThumbnail = true;
    this.pictures.set(file.id, Promise.resolve(URL.createObjectURL(new Blob([picture], { type: 'image/jpeg' }))));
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
    await this.keepFolders(files.map((file) => file.folder));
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

  async folders(): Promise<string[]> {
    const paths = new Set<string>();
    const add = (path: string) => {
      const parts = path.split('/').filter(Boolean);
      for (let i = 1; i <= parts.length; i++) paths.add(parts.slice(0, i).join('/'));
    };
    if (this.vault.identity) {
      (await this.all()).forEach((file) => add(file.folder));
      (await this.stored()).forEach((each) => add(each.path));
    } else {
      (await this.server.folders()).forEach(add);
    }
    return [...paths].sort((a, b) => a.localeCompare(b));
  }

  async filesIn(folder: string): Promise<LibraryFile[]> {
    if (this.vault.identity) return (await this.all()).filter((file) => file.folder === folder);
    let files: LibraryFile[] = [];
    // A folder that is not there yet has none.
    await this.pages([], (after) => this.server.list(folder || '/', after), (listing) => {
      files = listing.files;
      return true;
    });
    return files;
  }

  async filesUnder(folder: string): Promise<LibraryFile[]> {
    if (this.vault.identity) return (await this.all()).filter((file) => isWithin(file.folder, folder));
    const files: LibraryFile[] = [];
    for (const each of (await this.folders()).filter((path) => isWithin(path, folder))) {
      files.push(...await this.filesIn(each));
    }
    return files;
  }

  /** The files of an encrypted account that are not in Recently deleted. */
  private async all(): Promise<LibraryFile[]> {
    await this.update(() => true);
    return [...this.files.values()].filter((file) => !file.deletedAt);
  }

  private async stored(): Promise<Stored[]> {
    const found = await this.server.storedFolders();
    const opened = await Promise.all(found.map(async ({ id, path, key, info }) => {
      if (path !== null) return { id, path };
      try {
        const details = await this.vault.openDetails<{ path: string }>(info!, key);
        return { id, path: details.path.split('/').filter((part) => part && part !== '.' && part !== '..').join('/') };
      } catch {
        // Locked to a key that is not open here.
        return null;
      }
    }));
    return opened.filter((each) => each !== null);
  }

  createFolder(path: string): Promise<void> {
    return this.saveFolder(newId(), path);
  }

  async makeFolders(paths: string[]): Promise<void> {
    if (!paths.length) return;
    const there = new Set((await this.folders()).map(sameName));
    for (const path of paths) {
      if (!there.has(sameName(path))) await this.createFolder(path);
    }
  }

  private async saveFolder(id: string, path: string): Promise<void> {
    const identity = this.vault.identity;
    await this.server.saveFolder(id, identity
      ? { key: identity.publicKey, info: base64(await this.vault.sealDetails({ path })) }
      : { path });
  }

  async keepFolders(folders: string[]): Promise<void> {
    // The folders of the months come and go with their photos.
    const wanted = [...new Set(folders)].filter((folder) => folder && !isDateFolder(folder));
    if (!wanted.length) return;
    const made = new Set((await this.stored()).map((each) => sameName(each.path)));
    for (const folder of wanted) {
      if (!made.has(sameName(folder))) await this.createFolder(folder);
    }
  }

  async change(file: LibraryFile, to: { name?: string; folder?: string }): Promise<void> {
    const name = to.name ?? file.name;
    const folder = to.folder ?? file.folder;
    if (name === file.name && folder === file.folder) return;
    if (folder !== file.folder) await this.keepFolders([file.folder]);
    await this.setDetails(file, name, folder);
  }

  /** Each with the files its name would be among, those being changed left out. */
  private async among(changes: Relocation[]): Promise<{ change: Relocation; others: LibraryFile[] }[]> {
    const moving = new Set(changes.map((change) => change.file.id));
    const folders = new Map<string, LibraryFile[]>();
    for (const { folder } of changes) {
      if (!folders.has(folder)) {
        folders.set(folder, (await this.filesIn(folder)).filter((file) => !moving.has(file.id)));
      }
    }
    return changes.map((change) => ({ change, others: folders.get(change.folder)! }));
  }

  async clashes(changes: Relocation[]): Promise<number> {
    return (await this.among(changes))
      .filter(({ change, others }) => others.some((file) => sameName(file.name) === sameName(change.name))).length;
  }

  async relocate(changes: Relocation[], taken: 'replace' | 'both'): Promise<void> {
    const used = new Map<string, Set<string>>();
    const gone = new Set<string>();
    for (const { change, others } of await this.among(changes)) {
      let names = used.get(change.folder);
      if (!names) used.set(change.folder, (names = new Set(others.map((file) => sameName(file.name)))));
      const old = wholeItems(
        others.filter((file) => sameName(file.name) === sameName(change.name)),
        others.filter((file) => !change.file.groupId || file.groupId !== change.file.groupId));
      const name = taken === 'both' ? freeName(change.name, names) : change.name;
      names.add(sameName(name));
      await this.change(change.file, { name, folder: change.folder });
      // Only once the new one is in its place.
      if (taken === 'replace') {
        for (const id of old.filter((each) => !gone.has(each))) {
          gone.add(id);
          // Removed elsewhere meanwhile is as good as removed.
          await this.server.remove(id).catch((error: unknown) => {
            if (!(error instanceof ServerError && error.status === 404)) throw error;
          });
        }
      }
    }
  }

  private async setDetails(file: LibraryFile, name: string, folder: string): Promise<void> {
    const identity = this.vault.identity;
    if (!identity) {
      await this.server.setDetails(file.id, {
        name: name === file.name ? undefined : name,
        folder: folder === file.folder ? undefined : folder || '/',
      });
      return;
    }
    if (file.unreadable) throw new Error(`${file.name}: this file cannot be opened with your key.`);
    const info = await this.vault.sealDetails({
      name,
      contentType: file.contentType,
      takenAt: file.takenAt,
      // Null leaves it filed by its date.
      folder: folder === dateFolder(file.takenAt) ? null : folder || '/',
      sha256: file.sha256,
      sizeBytes: file.sizeBytes,
      editOf: file.editOf,
    });
    await this.server.setDetails(file.id, { key: identity.publicKey, info: base64(info) });
  }

  async moveFolder(from: string, to: string, left?: (files: number) => void): Promise<void> {
    if (from === to) return;
    if (isWithin(to, from) && sameName(to) !== sameName(from)) throw new Error('A folder cannot go into itself.');
    const taken = (await this.folders()).filter((path) => !isWithin(path, from));
    if (taken.some((path) => sameName(path) === sameName(to))) {
      throw new Error('A folder with that name is already there.');
    }
    const files = await this.filesUnder(from);
    const made = (await this.stored()).filter((each) => isWithin(each.path, from));
    // Stored first, so that the folder is there whole if this stops halfway.
    await this.keepFolders([parentOf(from)]);
    if (!made.some((each) => each.path === from)) await this.createFolder(to);
    let remaining = files.length;
    for (const file of files) {
      left?.(remaining--);
      await this.setDetails(file, file.name, to + file.folder.slice(from.length));
    }
    for (const each of made) await this.saveFolder(each.id, to + each.path.slice(from.length));
  }

  async deleteFolder(folder: string): Promise<void> {
    await this.keepFolders([parentOf(folder)]);
    const files = await this.filesUnder(folder);
    await this.each(files, (file) => this.server.remove(file.id));
    for (const each of await this.stored()) {
      if (isWithin(each.path, folder)) await this.server.deleteFolder(each.id);
    }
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
