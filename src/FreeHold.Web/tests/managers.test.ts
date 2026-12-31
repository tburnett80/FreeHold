import { TEXT_BYTES } from '../src/engines/view.ts';
import { describe, expect, it, vi } from 'vitest';
import type { KeyStoreAccessor } from '../src/accessors/keyStore.ts';
import type { OutputAccessor } from '../src/accessors/output.ts';
import { ServerError, type ServerAccessor } from '../src/accessors/server.ts';
import type { SignInAccessor } from '../src/accessors/signIn.ts';
import { collect, concat, text, utf8 } from '../src/engines/bytes.ts';
import type { Identity } from '../src/engines/keyFile.ts';
import { Vault } from '../src/engines/vault.ts';
import { DefaultLibraryManager } from '../src/managers/library.ts';
import { DefaultRecordsManager, type EntrySummary } from '../src/managers/records.ts';
import { DefaultSessionManager } from '../src/managers/session.ts';
import { DefaultTransferManager } from '../src/managers/transfer.ts';
import type { ByteSource, ChangePage, LibraryFile, Listing, ServerChange } from '../src/models.ts';
import { encryptedFile, newIdentity, pattern, record, serverFile } from './helpers.ts';

const page = (files: ServerChange[], liveCount: number, more = false): ChangePage =>
  ({ list: 'L', files, next: files.length, more, liveCount });
const reset = () => new ServerError(400, 'list_reset', 'Ask for the whole list again.');
const fake = (parts: object) => ({ storedFolders: async () => [], ...parts }) as unknown as ServerAccessor;
const plain = (id: string) => serverFile(id, utf8(id));

describe('library manager', () => {
  // An encrypted account's list is read whole. These files have no details to open, so a key is all it takes.
  const keyed = () => new Vault({ secret: '', publicKey: 'k' });
  const month = '2026/12';

  async function update(manager: DefaultLibraryManager): Promise<string[]> {
    let seen: LibraryFile[] = [];
    await manager.open(month, (listing) => {
      seen = listing.files;
      return true;
    });
    return seen.map((file) => file.id).sort();
  }

  it('open_PagesThenChanges_KeepsTheListCurrent', async () => {
    const changes = vi.fn()
      .mockResolvedValueOnce(page([plain('a')], 2, true))
      .mockResolvedValueOnce(page([plain('b')], 2))
      .mockResolvedValueOnce(page([{ id: 'a', erased: true }], 1));
    const manager = new DefaultLibraryManager(fake({ changes }), keyed());

    expect(await update(manager)).toEqual(['a', 'b']);
    expect(await update(manager)).toEqual(['b']);
    expect(changes.mock.calls).toEqual([[null, 0], ['L', 1], ['L', 1]]);
  });

  it.each(['reset', 'count'])('open_%sDoesNotAddUp_StartsOver', async (why) => {
    const changes = vi.fn().mockResolvedValueOnce(page([plain('a')], 1));
    if (why === 'reset') changes.mockRejectedValueOnce(reset());
    else changes.mockResolvedValueOnce(page([], 5));
    changes.mockResolvedValueOnce(page([plain('b')], 1));
    const manager = new DefaultLibraryManager(fake({ changes }), keyed());
    await update(manager);

    expect(await update(manager)).toEqual(['b']);
  });

  it('open_OtherFailure_IsPassedOn_AndTheNextStillRuns', async () => {
    const changes = vi.fn().mockRejectedValueOnce(new Error('offline')).mockResolvedValue(page([plain('a')], 1));
    const manager = new DefaultLibraryManager(fake({ changes }), keyed());

    await expect(update(manager)).rejects.toThrow('offline');
    expect(await update(manager)).toEqual(['a']);
  });

  it('open_Unencrypted_AsksOnlyForThatFolder', async () => {
    const folders = vi.fn(async () => ['2026', '2026/12', 'Family']);
    const list = vi.fn()
      .mockResolvedValueOnce({ files: [], next: null })
      .mockResolvedValueOnce({ files: [plain('a')], next: 'a' })
      .mockResolvedValueOnce({ files: [plain('b')], next: null });
    const manager = new DefaultLibraryManager(fake({ folders, list }), new Vault(null));
    const seen: [string[], string[]][] = [];
    const report = (listing: Listing) => {
      seen.push([listing.folders, listing.files.map((file) => file.id)]);
      return true;
    };

    await manager.open('', report);
    await manager.open(month, report);

    expect(list.mock.calls).toEqual([['/', null], [month, null], [month, 'a']]);
    expect(seen).toEqual([[['Family', '2026'], []], [[], ['a']], [[], ['a', 'b']]]);
  });

  it('open_NoLongerWanted_AsksForNoMore', async () => {
    const list = vi.fn().mockResolvedValue({ files: [plain('a')], next: 'a' });
    const manager = new DefaultLibraryManager(fake({ folders: async () => [], list }), new Vault(null));

    await manager.open(month, () => false);

    expect(list).toHaveBeenCalledTimes(1);
  });

  it('openDeleted_Unencrypted_AsksForTheBinOnly', async () => {
    const deleted = vi.fn(async () => ({ files: [plain('a')], next: null }));
    const manager = new DefaultLibraryManager(fake({ deleted }), new Vault(null));
    let seen: LibraryFile[] = [];

    await manager.openDeleted((listing) => {
      seen = listing.files;
      return true;
    });

    expect(seen.map((file) => file.id)).toEqual(['a']);
  });

  it('open_Encrypted_SortsOutFoldersAndTheBinHere', async () => {
    const changes = vi.fn().mockResolvedValue(page([plain('a'), { ...plain('b'), deletedAt: '2026-12-02T00:00:00Z' }], 1));
    const manager = new DefaultLibraryManager(fake({ changes }), keyed());
    let seen: Listing = { folders: [], files: [] };
    const report = (listing: Listing) => {
      seen = listing;
      return true;
    };

    await manager.open('', report);
    expect([seen.folders, seen.files]).toEqual([['2026'], []]);
    await manager.openDeleted(report);
    expect(seen.files.map((file) => file.id)).toEqual(['b']);
  });

  it('keepThumbnail_IsShownWithoutAsking', async () => {
    const thumbnail = vi.fn();
    const manager = new DefaultLibraryManager(fake({ thumbnail }), new Vault(null));
    const file = { id: 'a', hasThumbnail: false, unreadable: false } as LibraryFile;

    manager.keepThumbnail(file, utf8('small'));

    expect(await manager.thumbnail(file)).toMatch(/^blob:/);
    expect(thumbnail).not.toHaveBeenCalled();
  });

  it('thumbnail_AskedOnceAndNotForWhatHasNone', async () => {
    const thumbnail = vi.fn(async (id: string) => (id === 'none' ? null : { content: utf8('t'), key: null, code: null }));
    const manager = new DefaultLibraryManager(fake({ thumbnail }), new Vault(null));
    const vault = new Vault(null);
    const files = await Promise.all(Array.from({ length: 10 }, (_, i) => vault.reveal(plain(`f${i}`))));

    const urls = await Promise.all([...files, files[0]].map((file) => manager.thumbnail(file)));

    expect(urls[0]).toBe(urls[10]);
    expect(thumbnail).toHaveBeenCalledTimes(10);
    expect(await manager.thumbnail({ ...files[0], id: 'none' })).toBeNull();
    expect(await manager.thumbnail({ ...files[0], hasThumbnail: false })).toBeNull();
  });

  it('thumbnail_Fails_IsNullAndAskedAgain', async () => {
    const thumbnail = vi.fn().mockRejectedValue(new Error('offline'));
    const manager = new DefaultLibraryManager(fake({ thumbnail }), new Vault(null));
    const file = await new Vault(null).reveal(plain('a'));

    expect(await manager.thumbnail(file)).toBeNull();
    expect(await manager.thumbnail(file)).toBeNull();
    expect(thumbnail).toHaveBeenCalledTimes(2);
  });

  it('thumbnail_MoreThanAreKept_DropsTheOldest', async () => {
    const thumbnail = vi.fn(async () => ({ content: utf8('t'), key: null, code: null }));
    const revoke = vi.spyOn(URL, 'revokeObjectURL');
    const manager = new DefaultLibraryManager(fake({ thumbnail }), new Vault(null));
    const file = await new Vault(null).reveal(plain('a'));

    await Promise.all(Array.from({ length: 2001 }, (_, i) => manager.thumbnail({ ...file, id: `f${i}` })));

    await vi.waitFor(() => expect(revoke).toHaveBeenCalledTimes(1));
    revoke.mockRestore();
  });

  it('removeRestoreErase_OneAlreadyGone_DoesTheRest', async () => {
    const act = vi.fn().mockRejectedValueOnce(new ServerError(404, '', '')).mockResolvedValue(undefined);
    const emptyBin = vi.fn();
    const server = fake({ remove: act, restore: act, erase: act, emptyBin });
    const manager = new DefaultLibraryManager(server, new Vault(null));
    const files = [{ id: 'a' }, { id: 'b' }] as LibraryFile[];

    await manager.remove(files);
    await manager.restore(files);
    await manager.erase(files);
    await manager.emptyBin();

    expect(act).toHaveBeenCalledTimes(6);
    expect(emptyBin).toHaveBeenCalled();
    act.mockRejectedValueOnce(new ServerError(500, '', 'broken'));
    await expect(manager.remove(files)).rejects.toThrow('broken');
  });
});

describe('records manager', () => {
  async function list(manager: DefaultRecordsManager): Promise<EntrySummary[]> {
    let seen: EntrySummary[] = [];
    await manager.list('contacts', (entries) => (seen = entries));
    return seen;
  }

  async function made(identity: Identity) {
    const ada = await record(identity, 'contacts', 'c1', 1, { givenName: 'Ada' });
    const bob = await record(identity, 'contacts', 'c2', 2, { givenName: 'Bob' });
    const bad = { ...(await record(identity, 'contacts', 'c3', 3, {})), code: '00' };
    const gone = { ...ada, version: 4, deletedAt: '2026-12-06T00:00:00Z' };
    return { ada, bob, bad, gone };
  }

  it('list_PagesAndDeletes_NamesWhatIsLeft', async () => {
    const identity = await newIdentity();
    const { ada, bob, bad, gone } = await made(identity);
    const records = vi.fn()
      .mockResolvedValueOnce({ list: 'L', records: [bob, ada, bad], next: 3, more: true })
      .mockResolvedValueOnce({ list: 'L', records: [gone], next: 4, more: false });
    const manager = new DefaultRecordsManager(fake({ records }), new Vault(identity), {} as OutputAccessor);

    const entries = await list(manager);

    expect(entries.map((entry) => [entry.name, entry.problem])).toEqual(
      [['Bob', null], ['Cannot be opened', 'This entry was not made with your key.']]);
  });

  it('open_AsksForThatEntryAgain', async () => {
    const identity = await newIdentity();
    const { ada, bob } = await made(identity);
    const answer = (only: object) => ({ list: 'L', records: [only], next: 1, more: false });
    const records = vi.fn()
      .mockResolvedValueOnce(answer(ada))
      .mockResolvedValueOnce(answer(ada))
      .mockResolvedValueOnce(answer(bob));
    const manager = new DefaultRecordsManager(fake({ records }), new Vault(identity), {} as OutputAccessor);
    const [entry] = await list(manager);

    const opened = await manager.open('contacts', entry);

    expect(opened.entry).toEqual({ givenName: 'Ada' });
    expect(opened.json).toContain('"givenName": "Ada"');
    expect(records.mock.calls[1]).toEqual(['contacts', 'L', 0, 1]);
    await expect(manager.open('contacts', entry)).rejects.toThrow('has changed');
  });

  it('open_BeforeAnyList_AsksWithoutOne', async () => {
    const records = vi.fn().mockResolvedValue({ list: 'L', records: [], next: 0, more: false });
    const manager = new DefaultRecordsManager(fake({ records }), new Vault(null), {} as OutputAccessor);

    await expect(manager.open('events', { id: 'x', version: 1, name: '', problem: null })).rejects.toThrow();
    expect(records).toHaveBeenCalledWith('events', null, 0, 1);
  });

  it('list_ListReset_StartsOverOnce', async () => {
    const records = vi.fn().mockRejectedValueOnce(reset())
      .mockResolvedValue({ list: 'L', records: [], next: 0, more: false });
    const manager = new DefaultRecordsManager(fake({ records }), new Vault(null), {} as OutputAccessor);

    expect(await list(manager)).toEqual([]);
    records.mockReset().mockRejectedValue(reset());
    await expect(list(manager)).rejects.toThrow('whole list');
    expect(records).toHaveBeenCalledTimes(2);
  });
});

describe('session manager', () => {
  function make(account: object | Error, signedIn = true, held: Identity | null = null) {
    let kept = held;
    const keys: KeyStoreAccessor = { get: () => kept, set: (identity) => void (kept = identity) };
    const signIn = { finish: vi.fn(), signedIn: () => signedIn, signIn: vi.fn(), signOut: vi.fn() };
    const server = fake({
      account: async () => {
        if (account instanceof Error) throw account;
        return account;
      },
    });
    const manager = new DefaultSessionManager(signIn as unknown as SignInAccessor, server, keys);
    return { manager, signIn, keys };
  }

  const approved = (publicKey: string | null) => ({ status: 'approved', publicKey });

  it('start_NotSignedIn_DropsAnyKey', async () => {
    const { manager, keys } = make({}, false, await newIdentity());

    expect(await manager.start()).toEqual({ state: 'signed-out' });
    expect(keys.get()).toBeNull();
  });

  it('start_EachKindOfAccount_GivesItsState', async () => {
    const identity = await newIdentity();

    expect((await make({ status: 'pending' }).manager.start()).state).toBe('refused');
    expect((await make(approved(null)).manager.start()).state).toBe('ready');
    expect((await make(approved(identity.publicKey)).manager.start()).state).toBe('locked');
    expect((await make(approved(identity.publicKey), true, identity).manager.start()).state).toBe('ready');
    expect((await make(new ServerError(401, '', '')).manager.start()).state).toBe('signed-out');
    await expect(make(new Error('offline')).manager.start()).rejects.toThrow('offline');
  });

  it('unlock_OnlyTheAccountsKeyOpensIt', async () => {
    const identity = await newIdentity();
    const other = await newIdentity();
    const { manager, keys } = make(approved(identity.publicKey));

    await expect(manager.unlock(utf8(other.secret), '')).rejects.toThrow('not the key of this account');
    expect(keys.get()).toBeNull();
    expect((await manager.unlock(utf8(identity.secret), '')).state).toBe('ready');
    expect(keys.get()).toEqual(identity);
  });

  it('signInAndOut_PassThrough_AndSignOutDropsTheKey', async () => {
    const { manager, signIn, keys } = make({}, true, await newIdentity());

    await manager.signIn();
    await manager.signOut();

    expect(signIn.signIn).toHaveBeenCalled();
    expect(signIn.signOut).toHaveBeenCalled();
    expect(keys.get()).toBeNull();
  });
});

describe('transfer manager', () => {
  async function setup(content: Uint8Array, encrypted: boolean, streams = true) {
    const identity = encrypted ? await newIdentity() : null;
    const vault = new Vault(identity);
    const made = identity
      ? await encryptedFile(identity, 'f', content)
      : { stored: concat(content), file: serverFile('f', content) };
    const file = await vault.reveal(made.file);
    let stored = made.stored;
    const download = vi.fn(async (_id: string, range?: { start: number; end: number }) =>
      new Response(range ? stored.slice(range.start, range.end + 1) : stored.slice()));
    const saved: { name: string; content: Uint8Array }[] = [];
    let source!: ByteSource;
    const output: OutputAccessor = {
      streams,
      open: async (given) => {
        source = given;
        return { url: 'u', close: () => {} };
      },
      save: async (name, _type, _size, read) => void saved.push({ name, content: await collect(read()) }),
    };
    const viewable = vi.fn(async (blob: Blob) => blob);
    const thumbnail = vi.fn(async (): Promise<Uint8Array<ArrayBuffer> | null> => null);
    const putThumbnail = vi.fn(async (..._args: unknown[]) => {});
    const manager = new DefaultTransferManager(
      fake({ download, putThumbnail }), vault, output, { viewable, thumbnail });
    return {
      manager, file, saved, viewable, download, thumbnail, putThumbnail,
      source: () => source,
      damage: () => void (stored = concat(stored, utf8('!'))),
    };
  }

  it.each([false, true])('save_Encrypted%s_GivesTheOriginal', async (encrypted) => {
    const { manager, file, saved } = await setup(pattern(150_000), encrypted);

    await manager.save(file);

    expect(saved).toEqual([{ name: 'f.jpg', content: pattern(150_000) }]);
  });

  it('save_StoredBytesChanged_Fails', async () => {
    const { manager, file, damage } = await setup(pattern(10), false);
    damage();

    await expect(manager.save(file)).rejects.toThrow('damaged');
  });

  it('save_NotTheContentThatWasTagged_Fails', async () => {
    const { manager, file } = await setup(pattern(10), true);

    await expect(manager.save({ ...file, contentTag: '00' })).rejects.toThrow('not the file that was backed up');
  });

  it('save_Unreadable_Fails', async () => {
    const { manager, file, download } = await setup(pattern(10), false);

    await expect(manager.save({ ...file, unreadable: true })).rejects.toThrow('cannot be opened');
    expect(download).not.toHaveBeenCalled();
  });

  it.each([false, true])('video_Encrypted%s_ReadsAnyPart', async (encrypted) => {
    const content = pattern(200_000);
    const { manager, file, source } = await setup(content, encrypted);
    await manager.video(file);

    expect(source().size).toBe(content.length);
    expect(await collect(source().read({ start: 65_000, end: 140_000 }))).toEqual(content.slice(65_000, 140_001));
    expect(await collect(source().read({ start: 199_990, end: 199_999 }))).toEqual(content.slice(199_990));
    expect(await collect(source().read())).toEqual(content);
  });

  it('Streams_Cancelled_StopTheDownload', async () => {
    const { manager, file, source } = await setup(pattern(200_000), true);
    await manager.video(file);

    for (const stream of [source().read(), source().read({ start: 0, end: 100_000 })]) {
      const reader = stream.getReader();
      await reader.read();
      await expect(reader.cancel()).resolves.toBeUndefined();
    }
  });

  it.each([false, true])('text_Encrypted%s_Short_GivesAllOfIt', async (encrypted) => {
    const { manager, file } = await setup(utf8('<script>alert(1)</script>'), encrypted);

    expect(await manager.text(file)).toEqual({ text: '<script>alert(1)</script>', cut: false });
  });

  it('text_Empty_IsEmpty', async () => {
    const { manager, file } = await setup(new Uint8Array(0), false);

    expect(await manager.text(file)).toEqual({ text: '', cut: false });
  });

  it.each([false, true])('text_Encrypted%s_Long_GivesTheStart', async (encrypted) => {
    const { manager, file } = await setup(utf8('a'.repeat(TEXT_BYTES + 100)), encrypted);

    const { text, cut } = await manager.text(file);

    expect(cut).toBe(true);
    expect(text).toBe('a'.repeat(TEXT_BYTES));
  });

  it('text_NotWhatWasTagged_Fails', async () => {
    const { manager, file } = await setup(utf8('hello'), true);

    await expect(manager.text({ ...file, contentTag: '00' })).rejects.toThrow('not the file that was backed up');
  });

  it('audio_SaidToBeHtml_IsPlayedAsAudio', async () => {
    const { manager, file, source } = await setup(utf8('x'), true);

    await manager.audio({ ...file, name: 'a.mp3', contentType: 'text/html' });

    expect(source().contentType).toBe('audio/mpeg');
  });

  it('pdf_SaidToBeHtml_IsGivenAsPdf', async () => {
    const { manager, file } = await setup(utf8('%PDF-1.7'), true);

    const opened = await manager.pdf({ ...file, contentType: 'text/html' });
    const blob = await (await fetch(opened.url)).blob();
    opened.close();

    expect(blob.type).toBe('application/pdf');
    expect(await blob.text()).toBe('%PDF-1.7');
  });

  it.each([false, true])('pdf_Encrypted%s_WithoutAPicture_SavesOne', async (encrypted) => {
    const { manager, file, thumbnail, putThumbnail } = await setup(utf8('%PDF-1.7'), encrypted);
    thumbnail.mockResolvedValue(utf8('small'));

    const opened = await manager.pdf({ ...file, hasThumbnail: false });

    expect(await opened.preview).toEqual(utf8('small'));
    expect(putThumbnail).toHaveBeenCalledTimes(1);
    expect(putThumbnail.mock.calls[0][3] === null).toBe(!encrypted);
    opened.close();
  });

  it('pdf_HasAPicture_MakesNone', async () => {
    const { manager, file, thumbnail } = await setup(utf8('%PDF-1.7'), false);

    const opened = await manager.pdf({ ...file, hasThumbnail: true });

    expect(await opened.preview).toBeNull();
    expect(thumbnail).not.toHaveBeenCalled();
    opened.close();
  });

  it.each(['drawing', 'saving'])('pdf_%sFails_StillOpens', async (part) => {
    const { manager, file, thumbnail, putThumbnail } = await setup(utf8('%PDF-1.7'), false);
    if (part === 'saving') {
      thumbnail.mockResolvedValue(utf8('small'));
      putThumbnail.mockRejectedValue(new Error('no'));
    }

    const opened = await manager.pdf({ ...file, hasThumbnail: false });

    expect(await opened.preview).toBeNull();
    expect(opened.url).toMatch(/^blob:/);
    opened.close();
  });

  it('picture_Heic_IsMadeViewable', async () => {
    const { manager, file, viewable } = await setup(utf8('heic'), true);

    const opened = await manager.picture({ ...file, contentType: 'image/heic' });
    const other = await manager.picture(file);

    expect(viewable).toHaveBeenCalledTimes(1);
    opened.close();
    other.close();
  });

  it('saveZip_Streaming_IsOneZipWithFolders', async () => {
    const { manager, file, saved } = await setup(utf8('hello'), true);

    await manager.saveZip([file, file], '2026-12');

    expect(saved.map((each) => each.name)).toEqual(['2026-12.zip']);
    const zip = text(saved[0].content);
    for (const expected of ['2026/12/f.jpg', '2026/12/f (2).jpg', 'hello']) expect(zip).toContain(expected);
  });

  it('saveZip_GatheredAndTooLarge_IsSplit', async () => {
    const { manager, file, saved } = await setup(utf8('hello'), false, false);
    const large = { ...file, takenAt: null, sizeBytes: 1.5 * 1024 ** 3 };

    await manager.saveZip([large, large], 'all');

    expect(saved.map((each) => each.name)).toEqual(['all (1 of 2).zip', 'all (2 of 2).zip']);
  });
});
