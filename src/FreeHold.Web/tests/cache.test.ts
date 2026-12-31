import { describe, expect, it, vi } from 'vitest';
import { IndexedDbCacheAccessor } from '../src/accessors/cache.ts';
import { WorkerRevealAccessor, type RevealRequest } from '../src/accessors/reveal.ts';
import type { ServerAccessor } from '../src/accessors/server.ts';
import { utf8 } from '../src/engines/bytes.ts';
import { cacheName, seal, unseal } from '../src/engines/cache.ts';
import { decryptBytes } from '../src/engines/age.ts';
import { sayUnsupported } from '../src/engines/plainHttp.ts';
import { Vault } from '../src/engines/vault.ts';
import { DefaultLibraryManager } from '../src/managers/library.ts';
import type { ChangePage, LibraryFile, Listing, ServerChange } from '../src/models.ts';
import { fakeIndexedDb } from './fakeIndexedDb.ts';
import { encrypt, encryptedFile, newIdentity, serverFile } from './helpers.ts';

const page = (files: ServerChange[], liveCount: number, next: number, more = false): ChangePage =>
  ({ list: 'L', files, next, more, liveCount });
const fake = (parts: object) => ({ storedFolders: async () => [], ...parts }) as unknown as ServerAccessor;

async function made(identity: Awaited<ReturnType<typeof newIdentity>>, id: string) {
  return (await encryptedFile(identity, id, utf8(id))).file;
}

async function top(manager: DefaultLibraryManager): Promise<Listing[]> {
  const seen: Listing[] = [];
  await manager.open('2026/12', (listing) => {
    seen.push(listing);
    return true;
  });
  return seen;
}
const names = (files: LibraryFile[]) => files.map((file) => file.name).sort();

describe('sealing what is remembered', () => {
  it('unseal_WithTheSameKey_GivesItBack_AndWithAnotherFails', async () => {
    const identity = await newIdentity();
    const other = await newIdentity();
    const sealed = seal(identity, { name: 'secret.jpg' });

    expect(unseal(identity, sealed)).toEqual({ name: 'secret.jpg' });
    expect(Buffer.from(sealed).toString('latin1')).not.toContain('secret');
    expect(() => unseal(other, sealed)).toThrow();
    expect(cacheName(identity)).not.toBe(cacheName(other));
  });
});

describe('cache accessor', () => {
  it('appendReplaceClear_KeepEachNameApart', async () => {
    const cache = new IndexedDbCacheAccessor(fakeIndexedDb());
    const bytes = (value: string) => utf8(value);

    expect(await cache.load('a')).toBeNull();
    await cache.append('a', bytes('1'), bytes('m1'));
    await cache.append('b', bytes('x'), bytes('mb'));
    await cache.append('a', bytes('2'), bytes('m2'));
    await cache.append('a', null, bytes('m3'));
    expect(await cache.load('a')).toEqual({ mark: bytes('m3'), pieces: [bytes('1'), bytes('2')] });

    await cache.replace('a', [bytes('3')], bytes('m4'));
    expect(await cache.load('a')).toEqual({ mark: bytes('m4'), pieces: [bytes('3')] });

    await cache.clear('a');
    expect(await cache.load('a')).toBeNull();
    expect((await cache.load('b'))?.pieces).toEqual([bytes('x')]);
  });

  it('refused_Fails_AndOpeningIsTriedAgain', async () => {
    const fail = { open: true, write: false };
    const cache = new IndexedDbCacheAccessor(fakeIndexedDb(fail));

    await expect(cache.load('a')).rejects.toThrow('refused');
    fail.open = false;
    fail.write = true;
    await expect(cache.append('a', null, utf8('m'))).rejects.toThrow('full');
  });
});

describe('reveal accessor', () => {
  it('reveal_ShareBetweenThreads_KeepsTheOrder_AndCloseEndsThem', async () => {
    const ended = vi.fn();
    const asked: number[] = [];
    const create = () => {
      const worker = {
        onmessage: null as ((event: { data: unknown }) => void) | null,
        onerror: null,
        terminate: ended,
        postMessage: ({ files }: RevealRequest) => {
          asked.push(files.length);
          queueMicrotask(() => worker.onmessage!({ data: files.map((file) => file.id) }));
        },
      };
      return worker as unknown as Worker;
    };
    const reveal = new WorkerRevealAccessor({ secret: 's', publicKey: 'p' }, create, 3);
    const files = Array.from({ length: 200 }, (_, i) => serverFile(`f${i}`, utf8('x')));

    expect(await reveal.reveal(files)).toEqual(files.map((file) => file.id));
    expect(await reveal.reveal([])).toEqual([]);
    expect(asked).toEqual([67, 67, 66]);
    reveal.close();
    expect(ended).toHaveBeenCalledTimes(3);
  });

  it('reveal_ThreadFails_SaysSo', async () => {
    const create = () => {
      const worker = { onerror: null as (() => void) | null, postMessage: () => queueMicrotask(() => worker.onerror!()) };
      return worker as unknown as Worker;
    };
    const reveal = new WorkerRevealAccessor({ secret: 's', publicKey: 'p' }, create, 1);

    await expect(reveal.reveal([serverFile('a', utf8('a'))])).rejects.toThrow('could not be read');
  });
});

describe('library manager, remembering', () => {
  it('open_NextVisit_AsksOnlyForWhatChanged', async () => {
    const identity = await newIdentity();
    const [a, b] = [await made(identity, 'a'), await made(identity, 'b')];
    const cache = new IndexedDbCacheAccessor(fakeIndexedDb());
    const first = vi.fn()
      .mockResolvedValueOnce(page([a], 2, 1, true))
      .mockResolvedValueOnce(page([b], 2, 2));
    const seen = await top(new DefaultLibraryManager(fake({ changes: first }), new Vault(identity), null, cache));
    expect(seen.map((listing) => listing.reading)).toEqual([{ done: 1, total: 2 }, undefined]);

    const later = vi.fn().mockResolvedValue(page([{ id: 'a', erased: true }], 1, 3));
    const again = await top(new DefaultLibraryManager(fake({ changes: later }), new Vault(identity), null, cache));

    expect(later.mock.calls).toEqual([['L', 2]]);
    expect(names(again[0].files)).toEqual(['a.jpg', 'b.jpg']);
    expect(names(again.at(-1)!.files)).toEqual(['b.jpg']);
  });

  it('open_CutOff_GoesOnWhereItStopped', async () => {
    const identity = await newIdentity();
    const cache = new IndexedDbCacheAccessor(fakeIndexedDb());
    const first = vi.fn()
      .mockResolvedValueOnce(page([await made(identity, 'a')], 2, 1, true))
      .mockRejectedValueOnce(new Error('offline'));
    await expect(top(new DefaultLibraryManager(fake({ changes: first }), new Vault(identity), null, cache)))
      .rejects.toThrow('offline');

    const later = vi.fn().mockResolvedValue(page([await made(identity, 'b')], 2, 2));
    const seen = await top(new DefaultLibraryManager(fake({ changes: later }), new Vault(identity), null, cache));

    expect(later.mock.calls).toEqual([['L', 1]]);
    expect(names(seen.at(-1)!.files)).toEqual(['a.jpg', 'b.jpg']);
  });

  it('open_WhileTheFirstReadRuns_IsToldOfTheRest', async () => {
    const identity = await newIdentity();
    let release!: (value: ChangePage) => void;
    const changes = vi.fn()
      .mockResolvedValueOnce(page([await made(identity, 'a')], 2, 1, true))
      .mockReturnValueOnce(new Promise<ChangePage>((resolve) => (release = resolve)))
      .mockResolvedValue(page([], 2, 2));
    const manager = new DefaultLibraryManager(fake({ changes }), new Vault(identity));
    let left = 0;
    const one = manager.open('2026/12', () => ++left < 1);
    await vi.waitFor(() => expect(left).toBe(1));
    let seen: LibraryFile[] = [];
    const two = manager.open('2026/12', (listing) => {
      seen = listing.files;
      return true;
    });
    expect(names(seen)).toEqual(['a.jpg']);
    release(page([await made(identity, 'b')], 2, 2));
    await Promise.all([one, two]);

    expect(names(seen)).toEqual(['a.jpg', 'b.jpg']);
    expect(left).toBe(1);
    expect(changes).toHaveBeenCalledTimes(3);
  });

  it('open_RememberedUnreadably_ReadsEverythingAgain', async () => {
    const identity = await newIdentity();
    const cache = new IndexedDbCacheAccessor(fakeIndexedDb());
    await cache.append(cacheName(identity), utf8('spoiled'), utf8('spoiled'));
    const changes = vi.fn().mockResolvedValue(page([await made(identity, 'a')], 1, 1));

    const seen = await top(new DefaultLibraryManager(fake({ changes }), new Vault(identity), null, cache));

    expect(changes.mock.calls).toEqual([[null, 0]]);
    expect(names(seen.at(-1)!.files)).toEqual(['a.jpg']);
  });

  it('open_BrowserWillNotKeepIt_StillShowsTheFiles', async () => {
    const identity = await newIdentity();
    const cache = new IndexedDbCacheAccessor(fakeIndexedDb({ write: true }));
    const changes = vi.fn().mockResolvedValue(page([await made(identity, 'a')], 1, 1));

    const seen = await top(new DefaultLibraryManager(fake({ changes }), new Vault(identity), null, cache));

    expect(names(seen.at(-1)!.files)).toEqual(['a.jpg']);
  });

  it('open_ManyRepeats_AreWrittenAnew', async () => {
    const vault = new Vault({ secret: (await newIdentity()).secret, publicKey: 'k' });
    const cache = new IndexedDbCacheAccessor(fakeIndexedDb());
    const rows = Array.from({ length: 1500 }, () => serverFile('a', utf8('a')));
    const changes = vi.fn().mockResolvedValueOnce(page(rows, 1, 1, true)).mockResolvedValueOnce(page(rows, 1, 2));

    await top(new DefaultLibraryManager(fake({ changes }), vault, null, cache));

    const held = await cache.load(cacheName(vault.identity!));
    expect(held!.pieces.map((piece) => (unseal(vault.identity!, piece) as unknown[]).length)).toEqual([1]);
  });
});

describe('plain HTTP', () => {
  it('sayUnsupported_NoCryptographyOffered_AgeStillOpens', async () => {
    const identity = await newIdentity();
    const sealed = await encrypt(identity, utf8('hello'));
    const offered = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(crypto), 'subtle')!;
    Object.defineProperty(crypto, 'subtle', { configurable: true, value: undefined });
    try {
      sayUnsupported(crypto);
      expect(Buffer.from(await decryptBytes(sealed, identity.secret)).toString()).toBe('hello');
    } finally {
      delete (crypto as { subtle?: unknown }).subtle;
      expect(offered).toBeDefined();
    }
  });
});
