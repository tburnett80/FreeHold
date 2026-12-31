// Keeps sealed pieces in the browser's database. It is told nothing of what is in them.

export interface Held {
  /** Written with the last piece. */
  mark: Uint8Array;
  /** In the order they were written. */
  pieces: Uint8Array[];
}

export interface CacheAccessor {
  load(name: string): Promise<Held | null>;
  /** Adds a piece, if there is one, and sets the mark, both or neither. */
  append(name: string, piece: Uint8Array | null, mark: Uint8Array): Promise<void>;
  /** Puts these pieces in place of all of them. */
  replace(name: string, pieces: Uint8Array[], mark: Uint8Array): Promise<void>;
  clear(name: string): Promise<void>;
}

const DATABASE = 'freehold-library';
const PIECES = 'pieces';
const MARKS = 'marks';
const BY_NAME = 'name';

const done = <T>(request: IDBRequest<T>): Promise<T> =>
  new Promise((resolve, reject) => {
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });

export class IndexedDbCacheAccessor implements CacheAccessor {
  private readonly factory: IDBFactory;
  private database: Promise<IDBDatabase> | null = null;

  constructor(factory: IDBFactory) {
    this.factory = factory;
  }

  async load(name: string): Promise<Held | null> {
    const transaction = (await this.open()).transaction([PIECES, MARKS], 'readonly');
    const [mark, pieces] = await Promise.all([
      done<{ mark: Uint8Array } | undefined>(transaction.objectStore(MARKS).get(name)),
      done<{ piece: Uint8Array }[]>(transaction.objectStore(PIECES).index(BY_NAME).getAll(name)),
    ]);
    return mark ? { mark: mark.mark, pieces: pieces.map((row) => row.piece) } : null;
  }

  append(name: string, piece: Uint8Array | null, mark: Uint8Array): Promise<void> {
    return this.write((pieces, marks) => {
      if (piece) pieces.add({ name, piece });
      marks.put({ mark }, name);
    });
  }

  replace(name: string, all: Uint8Array[], mark: Uint8Array): Promise<void> {
    return this.write((pieces, marks) => {
      this.drop(pieces, name, () => {
        for (const piece of all) pieces.add({ name, piece });
      });
      marks.put({ mark }, name);
    });
  }

  clear(name: string): Promise<void> {
    return this.write((pieces, marks) => {
      this.drop(pieces, name);
      marks.delete(name);
    });
  }

  private drop(pieces: IDBObjectStore, name: string, then?: () => void): void {
    const keys = pieces.index(BY_NAME).getAllKeys(name);
    keys.onsuccess = () => {
      for (const key of keys.result) pieces.delete(key);
      then?.();
    };
  }

  private async write(act: (pieces: IDBObjectStore, marks: IDBObjectStore) => void): Promise<void> {
    const transaction = (await this.open()).transaction([PIECES, MARKS], 'readwrite');
    await new Promise<void>((resolve, reject) => {
      transaction.oncomplete = () => resolve();
      transaction.onabort = () => reject(transaction.error);
      act(transaction.objectStore(PIECES), transaction.objectStore(MARKS));
    });
  }

  private open(): Promise<IDBDatabase> {
    this.database ??= new Promise((resolve, reject) => {
      const request = this.factory.open(DATABASE, 1);
      request.onupgradeneeded = () => {
        const database = request.result;
        database.createObjectStore(PIECES, { autoIncrement: true }).createIndex(BY_NAME, 'name');
        database.createObjectStore(MARKS);
      };
      request.onsuccess = () => resolve(request.result);
      request.onerror = () => {
        this.database = null;
        reject(request.error);
      };
    });
    return this.database;
  }
}
