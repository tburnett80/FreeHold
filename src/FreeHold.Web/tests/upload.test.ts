import { Decrypter } from 'age-encryption';
import { describe, expect, it, vi } from 'vitest';
import { dropped, picked } from '../src/accessors/chosen.ts';
import type { PictureAccessor } from '../src/accessors/pictures.ts';
import { HttpServerAccessor, ServerError, type ServerAccessor, type UploadDetails } from '../src/accessors/server.ts';
import type { SignInAccessor } from '../src/accessors/signIn.ts';
import { decryptBytes } from '../src/engines/age.ts';
import { concat, text, toHex, utf8 } from '../src/engines/bytes.ts';
import { contactFile } from '../src/engines/contact.ts';
import { kindOf } from '../src/engines/fileKind.ts';
import { livePhotos, newId, takenAt, typeOf } from '../src/engines/media.ts';
import { dateFolder, folderProblem, freeName, isDateFolder, nameProblem } from '../src/engines/naming.ts';
import { sealBytes, sealedPart, sealedSize, sealing } from '../src/engines/seal.ts';
import { plan, settle } from '../src/engines/uploadPlan.ts';
import { contentTag, fileSecrets, recordCode, thumbnailCode, Vault } from '../src/engines/vault.ts';
import { DefaultLibraryManager } from '../src/managers/library.ts';
import { DefaultRecordsManager } from '../src/managers/records.ts';
import { DefaultUploadManager, newJob, stopsAll } from '../src/managers/upload.ts';
import type { LibraryFile, ServerFile, ServerFolder } from '../src/models.ts';
import { newIdentity, pattern, payload, serverFile, sha } from './helpers.ts';

const fake = (parts: object) => parts as unknown as ServerAccessor;
const noPictures: PictureAccessor = { viewable: async (blob) => blob, thumbnail: async () => null };

async function decrypt(secret: string, content: Uint8Array): Promise<Uint8Array> {
  const decrypter = new Decrypter();
  decrypter.addIdentity(secret);
  return decrypter.decrypt(content);
}

describe('sealing', () => {
  it.each([0, 1, 65536, 65537, 200_000])('seals %i bytes as the age library opens them', async (size) => {
    const identity = await newIdentity();
    const plain = pattern(size);
    const made = sealing(identity.publicKey, fileSecrets(identity, sha(plain)));
    const total = sealedSize(made, size);

    const whole = await sealedPart(made, new Blob([plain]), 0, total);

    expect(whole.length).toBe(total);
    expect(sha(await decrypt(identity.secret, whole))).toEqual(sha(plain));
  });

  it('gives any part on its own, and the same bytes each time', async () => {
    const identity = await newIdentity();
    const plain = new Blob([pattern(150_000)]);
    const made = sealing(identity.publicKey, fileSecrets(identity, sha(pattern(150_000))));
    const again = sealing(identity.publicKey, fileSecrets(identity, sha(pattern(150_000))));
    const whole = await sealedPart(made, plain, 0, sealedSize(made, plain.size));

    for (const piece of [9_999, 70_000, whole.length - 1]) {
      const parts: Uint8Array[] = [];
      for (let from = 0; from < whole.length; from += piece) {
        parts.push(await sealedPart(again, plain, from, from + piece));
      }
      expect(sha(concat(...parts))).toEqual(sha(whole));
    }
    expect((await sealedPart(made, plain, 10, 20)).length).toBe(10);
  });

  it('seals a small file with values of its own', async () => {
    const identity = await newIdentity();

    const first = await sealBytes(utf8('hello'), identity.publicKey);
    const second = await sealBytes(utf8('hello'), identity.publicKey);

    expect(text(await decryptBytes(first, identity.secret))).toBe('hello');
    expect(toHex(first)).not.toBe(toHex(second));
  });
});

describe('names', () => {
  it('numbers a taken name, from 1', () => {
    const taken = new Set(['a.jpg', 'a (1).jpg', 'notes', '.env']);

    expect(freeName('b.jpg', taken)).toBe('b.jpg');
    expect(freeName('A.jpg', taken)).toBe('A (2).jpg');
    expect(freeName('notes', taken)).toBe('notes (1)');
    expect(freeName('.env', taken)).toBe('.env (1)');
  });

  it('refuses what the server would', () => {
    expect(nameProblem('a.jpg')).toBeNull();
    for (const bad of [' ', 'a/b', 'x'.repeat(256)]) expect(nameProblem(bad)).not.toBeNull();
    expect(folderProblem('Family/Scans 2')).toBeNull();
    for (const bad of ['a//b', '.a', 'a.', 'a ', 'a:b', 'CON', 'é'.repeat(101), 'a/'.repeat(10) + 'a']) {
      expect(folderProblem(bad), bad).not.toBeNull();
    }
  });

  it('knows the folders of dates', () => {
    expect(dateFolder('2026-12-01T09:00:00Z')).toBe('2026/12');
    expect(dateFolder(null)).toBe('Undated');
    expect(['2026', '2026/03', 'undated', 'Family', '2026/13'].map(isDateFolder))
      .toEqual([true, true, true, false, false]);
  });
});

/** A picture's start as a camera writes it: a TIFF block with the time in its Exif directory. */
function exif(time: string, offset: string | null, little: boolean): Uint8Array {
  const bytes = new Uint8Array(200);
  const view = new DataView(bytes.buffer);
  bytes.set(utf8('Exif\0\0'), 4);
  const tiff = 10;
  const u16 = (at: number, value: number) => view.setUint16(tiff + at, value, little);
  const u32 = (at: number, value: number) => view.setUint32(tiff + at, value, little);
  bytes.set(utf8(little ? 'II' : 'MM'), tiff);
  u16(2, 42);
  u32(4, 8);
  u16(8, 1);
  u16(10, 0x8769);
  u16(12, 4);
  u32(14, 1);
  u32(18, 26);
  u16(26, offset ? 2 : 1);
  u16(28, 0x9003);
  u16(30, 2);
  u32(32, time.length + 1);
  u32(36, 80);
  bytes.set(utf8(time), tiff + 80);
  if (offset) {
    u16(40, 0x9011);
    u16(42, 2);
    u32(44, offset.length + 1);
    u32(48, 110);
    bytes.set(utf8(offset), tiff + 110);
  }
  return bytes;
}

describe('chosen files', () => {
  it('reads when a picture was taken', () => {
    const local = () => '-05:00';

    expect(takenAt(exif('2026:12:01 09:30:00', '+01:00', true), local)).toBe('2026-12-01T09:30:00+01:00');
    expect(takenAt(exif('2026:12:01 09:30:00', null, false), local)).toBe('2026-12-01T09:30:00-05:00');
    expect(takenAt(exif('2026:12:01 09:30:00', null, true))).toMatch(/^2026-12-01T09:30:00[+-]\d\d:\d\d$/);
    expect(takenAt(exif('0000:00:00 00:00:00', null, true), local)).toBeNull();
    expect(takenAt(exif('not a time', null, true), local)).toBeNull();
    expect(takenAt(pattern(500), local)).toBeNull();
    expect(takenAt(utf8('Exif\0\0XXXXXXXXXXXXXXXX'), local)).toBeNull();
  });

  it('knows types the browser does not', () => {
    expect(typeOf('a.HEIC', '')).toBe('image/heic');
    expect(typeOf('a.xyz', 'text/x')).toBe('text/x');
    expect(typeOf('a', '')).toBe('application/octet-stream');
  });

  it('pairs the two files of a Live Photo', () => {
    let next = 0;
    const groups = livePhotos(
      [
        { folder: 'a', name: 'IMG_1.HEIC' }, { folder: 'a', name: 'img_1.mov' }, { folder: 'b', name: 'IMG_1.MOV' },
        { folder: 'a', name: 'IMG_2.jpg' }, { folder: '', name: 'README' },
      ],
      () => `g${next++}`,
    );

    expect(groups).toEqual(['g0', 'g0', null, null, null]);
  });

  it('makes ids without a secure page', () => {
    expect(newId()).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  });

  it('takes the folders of a choice', () => {
    const inFolder = new File(['x'], 'a.txt');
    Object.defineProperty(inFolder, 'webkitRelativePath', { value: 'Top/Sub/a.txt' });

    const chosen = picked([inFolder, Object.assign(new File(['y'], 'b.txt'), { webkitRelativePath: '' })]);

    expect(chosen.files.map((each) => each.folder)).toEqual(['Top/Sub', '']);
  });

  it('walks what is dropped, empty folders too', async () => {
    const file = (name: string) => ({
      isFile: true, name, file: (done: (file: File) => void) => done(new File(['x'], name)),
    });
    const folder = (name: string, ...parts: unknown[][]) => ({
      isFile: false,
      name,
      createReader: () => {
        const left = [...parts, []];
        return { readEntries: (done: (entries: unknown[]) => void) => done(left.shift()!) };
      },
    });
    const items = [
      { kind: 'file', webkitGetAsEntry: () => folder('Top', [file('a'), folder('Empty')], [file('b')]) },
      { kind: 'file', webkitGetAsEntry: undefined, getAsFile: () => new File(['z'], 'loose') },
      { kind: 'string' },
    ];

    const chosen = await dropped({ items } as unknown as DataTransfer);

    expect(chosen.files.map((each) => [each.folder, each.file.name]))
      .toEqual([['Top', 'a'], ['Top', 'b'], ['', 'loose']]);
    expect(chosen.emptyFolders).toEqual(['Top/Empty']);
  });
});

describe('the sort of a file', () => {
  it.each([
    ['MOAR.txt', '', 'text'], ['a.PDF', '', 'pdf'], ['a.docx', '', 'word'], ['a.csv', 'text/csv', 'sheet'],
    ['a.pptx', '', 'slides'], ['a.tar.gz', '', 'archive'], ['a.flac', '', 'audio'], ['a.json', '', 'code'],
    ['a.heic', '', 'image'], ['a.mkv', '', 'video'], ['a.unknown', '', 'other'], ['README', '', 'other'],
    ['photo', 'image/jpeg', 'image'], ['clip', 'video/mp4', 'video'], ['song', 'audio/mpeg', 'audio'],
    ['form', 'application/pdf', 'pdf'], ['letter', 'application/msword', 'word'],
    ['sums', 'application/vnd.ms-excel', 'sheet'], ['talk', 'application/vnd.ms-powerpoint', 'slides'],
    ['bundle', 'application/zip', 'archive'], ['data', 'application/json', 'code'], ['notes', 'text/plain', 'text'],
  ])('tells "%s" of type "%s" as %s', (name, type, kind) => {
    expect(kindOf(name, type)).toBe(kind);
  });
});

describe('upload plan', () => {
  const there = (...names: string[]) => names.map((name, i) => ({ id: `old${i}`, name }) as LibraryFile);
  const chosen = (name: string, folder = '') => ({ file: new File(['x'], name), folder });

  it('marks taken names and wrong folders', () => {
    const planned = plan(
      [chosen('a.jpg'), chosen('b.jpg', 'CON'), chosen('c.jpg')], ['A.jpg', 'b.jpg', ''], 'Family',
      new Map([['family', there('a.jpg')]]));

    expect(planned.map((each) => [each.folder, each.taken, each.problem !== null]))
      .toEqual([['Family', true, false], ['Family/CON', false, true], ['Family', false, true]]);
  });

  it('replaces the old file, or numbers the new one', () => {
    const existing = new Map([['', there('a.jpg', 'b.jpg')]]);
    const files = [chosen('a.jpg'), chosen('a.jpg'), chosen('b.jpg'), chosen('c.jpg')];
    const planned = plan(files, files.map((each) => each.file.name), '', existing);

    const final = settle(planned, ['replace', 'replace', 'both', 'both'], existing);

    expect(final.map((each) => [each.name, each.replaces]))
      .toEqual([['a.jpg', ['old0']], ['a (1).jpg', []], ['b (1).jpg', []], ['c.jpg', []]]);
  });
});

describe('replacing a Live Photo', () => {
  const half = (id: string, name: string) => ({
    id, name, groupId: 'pair', editOf: null, contentType: '', takenAt: null,
  }) as LibraryFile;

  it('takes both of its files, once', () => {
    const existing = new Map([['', [half('still', 'a.heic'), half('video', 'a.mov')]]]);
    const files = ['a.heic', 'a.mov'].map((name) => ({ file: new File(['x'], name), folder: '' }));
    const planned = plan(files, ['a.heic', 'a.mov'], '', existing);

    const final = settle(planned, ['replace', 'replace'], existing);

    expect(final.map((each) => each.replaces)).toEqual([['still', 'video'], ['still', 'video']]);
  });
});

describe('contact files', () => {
  const contact = () => ({
    isOrganization: false, namePrefix: '', givenName: 'Bo', middleName: '', familyName: 'Li', previousFamilyName: '',
    nameSuffix: '', nickname: '', phoneticGivenName: '', phoneticMiddleName: '', phoneticFamilyName: '',
    organization: '', phoneticOrganization: '', department: '', jobTitle: '',
    phones: [{ label: 'mobile', value: '1' }], emails: [], urls: [], relations: [], addresses: [],
    dates: [{ label: 'anniversary', day: { month: 2, day: 3 } }], socialProfiles: [], messaging: [], groups: ['a'],
    birthday: { year: 2000, month: 1, day: 2 }, photo: 'aGk=',
  });
  const file = (value: unknown) => utf8(JSON.stringify(value, null, 2));

  it('takes one the phone can read', () => {
    expect(JSON.parse(text(contactFile(file(contact()))))).toEqual(contact());
  });

  it('names what the phone could not read', () => {
    const broken = { ...contact(), givenName: 1, phones: [{ label: 'x' }], birthday: { month: '1' }, photo: '!' };

    expect(() => contactFile(file(broken))).toThrow(/givenName, phones, birthday, photo/);
    expect(() => contactFile(utf8('{'))).toThrow(/JSON/);
    expect(() => contactFile(file([]))).toThrow(/not a contact/);
    expect(() => contactFile(new Uint8Array(11 * 1024 * 1024))).toThrow(/too large/);
  });
});

describe('server calls', () => {
  const signIn = { token: async () => 't' } as unknown as SignInAccessor;
  const details: UploadDetails = {
    sizeBytes: 10, sha256: new Uint8Array(32), groupId: 'g', sealed: null,
    plain: { name: 'é 1.jpg', contentType: 'image/jpeg', folder: 'A b/c', takenAt: '2026-12-01T00:00:00Z' },
  };

  function server(...answers: Response[]) {
    const calls: { url: string; init: RequestInit }[] = [];
    const fetcher = (async (url: string, init: RequestInit) => {
      calls.push({ url, init });
      return answers.shift() ?? new Response(null, { status: 204 });
    }) as typeof fetch;
    return { calls, accessor: new HttpServerAccessor(signIn, fetcher) };
  }

  it('sends a piece with what describes the whole file', async () => {
    const { calls, accessor } = server(
      new Response(null, { status: 204, headers: { 'Upload-Offset': '5' } }),
      new Response('{}', { status: 201 }));

    expect(await accessor.upload('id', 0, new Blob(['12345']), details)).toBe(5);
    expect(await accessor.upload('id', 5, new Blob(['67890']), {
      ...details, plain: null, groupId: null,
      sealed: { key: 'age1x', info: utf8('i'), contentTag: 'tag' },
    })).toBeNull();

    expect(calls[0].init.headers).toMatchObject({
      'Upload-Offset': '0', 'Upload-Length': '10', 'FreeHold-Group': 'g', 'FreeHold-Folder': 'A%20b/c',
      'Content-Disposition': "attachment; filename*=UTF-8''%C3%A9%201.jpg",
      'FreeHold-Taken-At': '2026-12-01T00:00:00Z',
    });
    expect(calls[1].init.headers).toMatchObject({
      'FreeHold-Key': 'age1x', 'FreeHold-Info': 'aQ==', 'FreeHold-Content-Tag': 'tag',
    });
    expect(calls[1].init.headers).not.toHaveProperty('Content-Disposition');
  });

  it('escapes what a header cannot hold in a file name', async () => {
    const { calls, accessor } = server();

    await accessor.upload('id', 0, new Blob(['x']), {
      ...details, plain: { ...details.plain!, name: "a (1)'*.jpg" },
    });

    expect(calls[0].init.headers).toMatchObject({
      'Content-Disposition': "attachment; filename*=UTF-8''a%20%281%29%27%2A.jpg",
    });
  });

  it('asks for the offset, and changes files, folders, pictures and records', async () => {
    const { calls, accessor } = server(
      new Response(null, { status: 204, headers: { 'Upload-Offset': '7' } }),
      new Response(null, { status: 204 }),
      new Response(null, { status: 204 }),
      new Response('{"id":"f"}'),
      new Response('{"folders":[]}'),
      new Response(null, { status: 204 }),
      new Response(null, { status: 204 }),
      new Response('{}'));

    expect(await accessor.uploadOffset('id')).toBe(7);
    await accessor.putThumbnail('id', utf8('x'), new Uint8Array(32), null);
    await accessor.putThumbnail('id', utf8('x'), new Uint8Array(32), { key: 'k', code: 'c' });
    await accessor.setDetails('id', { name: 'n' });
    await accessor.storedFolders();
    await accessor.saveFolder('d', { path: 'A' });
    await accessor.deleteFolder('d');
    await accessor.putRecord('contacts', 'r', { content: utf8('x'), editedAt: 'now' });

    expect(calls.map((call) => `${call.init.method} ${call.url.slice(8)}`)).toEqual([
      'HEAD files/id/upload', 'PUT files/id/thumbnail', 'PUT files/id/thumbnail', 'PUT files/id/details',
      'GET folders', 'PUT folders/d', 'DELETE folders/d', 'PUT sync/contacts/r',
    ]);
    expect(calls[2].init.headers).toMatchObject({ 'FreeHold-Key': 'k', 'FreeHold-Code': 'c' });
    expect(calls[7].init.body).toBe('{"content":"eA==","editedAt":"now"}');
  });
});

/** A server that gathers what it is sent, piece by piece. */
function receiving(broken: unknown[] = []) {
  const got = new Map<string, Uint8Array>();
  const described = new Map<string, UploadDetails>();
  const server = {
    uploadOffset: vi.fn(async (id: string) => got.get(id)?.length ?? 0),
    upload: vi.fn(async (id: string, offset: number, piece: Blob, details: UploadDetails) => {
      const error = broken.shift();
      if (error) throw error;
      described.set(id, details);
      const held = (got.get(id) ?? new Uint8Array()).subarray(0, offset);
      const next = concat(held, new Uint8Array(await piece.arrayBuffer()));
      got.set(id, next);
      return next.length < details.sizeBytes ? next.length : null;
    }),
    putThumbnail: vi.fn(async (..._: Parameters<ServerAccessor['putThumbnail']>) => {}),
    remove: vi.fn(async (_: string) => {}),
  };
  return { server, got, described };
}

describe('upload manager', () => {
  const content = pattern(200_000);
  const job = (name = 'a.txt') => newJob(new File([content], name), name, 'Family', null);
  const nowait = async () => {};
  const manager = (server: object, vault = new Vault(null), pictures = noPictures) =>
    new DefaultUploadManager(fake(server), vault, pictures, 90_000, nowait);

  it('sends a plain file in pieces, then removes what it replaces', async () => {
    const { server, got, described } = receiving();
    server.remove.mockRejectedValueOnce(new ServerError(404, 'file_not_found', ''));
    const parts: number[] = [];
    const one = { ...job(), replaces: ['gone', 'old'] };

    await manager(server).send(one, (part) => parts.push(part));

    expect(sha(got.get(one.id)!)).toEqual(sha(content));
    expect(server.upload).toHaveBeenCalledTimes(3);
    expect(parts).toEqual([0, 0.45, 0.9, 1]);
    expect(described.get(one.id)!.plain).toEqual({
      name: 'a.txt', contentType: 'text/plain', folder: 'Family', takenAt: null,
    });
    expect(server.remove.mock.calls).toEqual([['gone'], ['old']]);
  });

  it('sends an encrypted file that only the key opens, with a signed picture', async () => {
    const identity = await newIdentity();
    const { server, got, described } = receiving();
    const pictures = { ...noPictures, thumbnail: async () => utf8('small') };
    const one = job('a.jpg');

    await manager(server, new Vault(identity), pictures).send(one, () => {});

    const stored = got.get(one.id)!;
    const details = described.get(one.id)!;
    expect(sha(await decrypt(identity.secret, stored))).toEqual(sha(content));
    expect(toHex(details.sha256)).toBe(sha(stored).toString('hex'));
    expect(details.plain).toBeNull();
    expect(details.sealed!.contentTag).toBe(contentTag(identity, content.length, sha(content)));
    expect(JSON.parse(text(await decryptBytes(details.sealed!.info, identity.secret)))).toEqual({
      name: 'a.jpg', contentType: 'image/jpeg', takenAt: null, folder: 'Family',
      sha256: sha(content).toString('hex'), sizeBytes: content.length,
    });
    const [id, picture, , signed] = server.putThumbnail.mock.calls[0];
    expect(signed!.code).toBe(thumbnailCode(identity, id, sha(payload(picture))));
    expect(text(await decryptBytes(picture, identity.secret))).toBe('small');
  });

  it('sends from a page without the browser\'s own crypto, as over plain HTTP', async () => {
    const identity = await newIdentity();
    const { server, got } = receiving();
    const pictures = { ...noPictures, thumbnail: async () => utf8('small') };
    const one = job('a.jpg');
    const real = globalThis.crypto;
    vi.stubGlobal('crypto', { getRandomValues: real.getRandomValues.bind(real) });
    try {
      await manager(server, new Vault(identity), pictures).send(one, () => {});
    } finally {
      vi.unstubAllGlobals();
    }

    expect(sha(await decrypt(identity.secret, got.get(one.id)!))).toEqual(sha(content));
    expect(server.putThumbnail).toHaveBeenCalled();
  });

  it('goes on from where a broken connection left it', async () => {
    const { server, got } = receiving([new TypeError('offline'), new ServerError(409, 'offset_mismatch', '')]);
    const one = job();

    await manager(server).send(one, () => {});

    expect(sha(got.get(one.id)!)).toEqual(sha(content));
    expect(server.uploadOffset).toHaveBeenCalledTimes(3);
  });

  it('gives up after a few tries, and at once when nothing would help', async () => {
    const offline = receiving(Array.from({ length: 4 }, () => new TypeError('offline')));
    await expect(manager(offline.server).send(job(), () => {})).rejects.toThrow('offline');
    expect(offline.server.upload).toHaveBeenCalledTimes(4);

    const full = receiving([new ServerError(507, 'user_limit_reached', 'Full.')]);
    await expect(manager(full.server).send(job(), () => {})).rejects.toThrow('Full.');
    expect(full.server.upload).toHaveBeenCalledTimes(1);

    expect(stopsAll(new ServerError(409, 'wrong_key', ''))).toBe(true);
    expect(stopsAll(new ServerError(400, 'invalid_folder', ''))).toBe(false);
  });

  it('keeps a file whose picture cannot be stored', async () => {
    const { server } = receiving();
    server.putThumbnail.mockRejectedValueOnce(new ServerError(413, '', ''));
    const pictures = { ...noPictures, thumbnail: async () => utf8('small') };

    await manager(server, new Vault(null), pictures).send(job('a.jpg'), () => {});

    server.putThumbnail.mockRejectedValueOnce(new ServerError(507, '', 'Full.'));
    await expect(manager(server, new Vault(null), pictures).send(job('a.jpg'), () => {})).rejects.toThrow('Full.');
  });

  it('stops when told to', async () => {
    const { server } = receiving();
    const stop = new AbortController();
    stop.abort();

    await expect(manager(server).send(job(), () => {}, stop.signal)).rejects.toThrow();
    expect(server.upload).not.toHaveBeenCalled();
  });
});

/** An unencrypted account's files and folders, kept in memory. */
function account(files: [string, string, string][], made: string[] = []) {
  const held = new Map(files.map(([id, folder, name]) => [id, { folder, name, deleted: false }]));
  const folders: ServerFolder[] = made.map((path, i) => ({ id: `made${i}`, path, key: null, info: null }));
  const live = () => [...held].filter(([, file]) => !file.deleted);
  const server = {
    storedFolders: async () => folders.map((each) => ({ ...each })),
    folders: async () => [...new Set([
      ...live().map(([, file]) => file.folder).filter(Boolean), ...folders.map((each) => each.path!),
    ])],
    list: async (folder: string) => ({
      next: null,
      files: live().filter(([, file]) => (file.folder || '/') === folder).map(([id, file]): ServerFile =>
        serverFile(id, utf8(id), { name: file.name, folder: file.folder || '/' })),
    }),
    saveFolder: async (id: string, folder: { path?: string }) => {
      const found = folders.find((each) => each.id === id);
      if (found) found.path = folder.path!;
      else folders.push({ id, path: folder.path!, key: null, info: null });
    },
    deleteFolder: async (id: string) => {
      folders.splice(folders.findIndex((each) => each.id === id), 1);
    },
    setDetails: async (id: string, change: { name?: string; folder?: string }) => {
      const file = held.get(id)!;
      file.name = change.name ?? file.name;
      if (change.folder) file.folder = change.folder === '/' ? '' : change.folder;
    },
    remove: async (id: string) => {
      held.get(id)!.deleted = true;
    },
  };
  const manager = new DefaultLibraryManager(fake(server), new Vault(null));
  return {
    manager,
    files: () => live().map(([id, file]) => `${id}:${file.folder}/${file.name}`),
    made: () => folders.map((each) => each.path).sort(),
  };
}

describe('folders and names', () => {
  it('lists every folder and the files in and under one', async () => {
    const { manager } = account([['a', 'A/B', 'a'], ['b', 'A', 'b'], ['c', '', 'c']], ['Empty/In']);

    expect(await manager.folders()).toEqual(['A', 'A/B', 'Empty', 'Empty/In']);
    expect((await manager.filesIn('')).map((file) => file.id)).toEqual(['c']);
    expect((await manager.filesUnder('A')).map((file) => file.id)).toEqual(['b', 'a']);
  });

  it('makes only the folders that are not there', async () => {
    const { manager, made } = account([['a', 'A', 'a']], ['Empty']);

    await manager.makeFolders(['a', 'empty', '2024', 'A/In']);
    await manager.makeFolders([]);

    expect(made()).toEqual(['2024', 'A/In', 'Empty']);
  });

  it('moves a folder with all in it, and keeps the one it came from', async () => {
    const { manager, files, made } = account([['a', 'A/B/C', 'a'], ['b', 'A/B', 'b']], ['A/B/Empty']);
    const left: number[] = [];

    await manager.moveFolder('A/B', 'X', (count) => left.push(count));

    expect(files()).toEqual(['a:X/C/a', 'b:X/b']);
    expect(made()).toEqual(['A', 'X', 'X/Empty']);
    expect(left).toEqual([2, 1]);
  });

  it('refuses to move a folder into itself or onto another', async () => {
    const { manager } = account([['a', 'A', 'a'], ['b', 'B', 'b']]);

    await manager.moveFolder('A', 'A');
    await expect(manager.moveFolder('A', 'A/In')).rejects.toThrow('into itself');
    await expect(manager.moveFolder('A', 'b')).rejects.toThrow('already there');
  });

  it('deletes a folder and its files', async () => {
    const { manager, files, made } = account([['a', 'A/B', 'a'], ['b', 'A', 'b']], ['A/B/Empty']);

    await manager.deleteFolder('A/B');

    expect(files()).toEqual(['b:A/b']);
    expect(made()).toEqual(['A']);
  });

  it('keeps a folder that deleting its last file would take away, but not a month', async () => {
    const { manager, made } = account([['a', 'A', 'a'], ['b', '2026/12', 'b']]);

    await manager.remove([...await manager.filesIn('A'), ...await manager.filesIn('2026/12')]);
    await manager.keepFolders(['a']);

    expect(made()).toEqual(['A']);
  });

  it('moves onto a taken name by replacing or numbering', async () => {
    for (const [taken, expected] of [['replace', ['a:B/x']], ['both', ['a:B/x (1)', 'b:B/x']]] as const) {
      const { manager, files } = account([['a', '', 'x'], ['b', 'B', 'x']]);
      const [file] = await manager.filesIn('');
      const changes = [{ file, name: 'x', folder: 'B' }];

      expect(await manager.clashes(changes)).toBe(1);
      await manager.relocate(changes, taken);

      expect(files()).toEqual(expected);
    }
  });

  it('seals the names of an encrypted account', async () => {
    const identity = await newIdentity();
    const vault = new Vault(identity);
    const folders: ServerFolder[] = [];
    const sent: { key?: string; info?: string }[] = [];
    const manager = new DefaultLibraryManager(fake({
      saveFolder: async (id: string, folder: { key: string; info: string }) =>
        void folders.push({ id, path: null, ...folder }),
      storedFolders: async () => [...folders, { id: 'other', path: null, key: 'age1other', info: 'AA==' }],
      setDetails: async (_: string, change: { key: string; info: string }) => void sent.push(change),
      changes: async () => ({ list: 'L', files: [], next: 0, more: false, liveCount: 0 }),
    }), vault);
    const file = {
      id: 'f', name: 'a.jpg', contentType: 'image/jpeg', takenAt: '2026-12-01T00:00:00Z', folder: 'Family',
      sha256: 'ab', sizeBytes: 3, editOf: null, unreadable: false,
    } as LibraryFile;

    await manager.createFolder('Trips');
    expect(await manager.folders()).toEqual(['Trips']);
    await manager.change(file, { name: 'b.jpg' });
    await manager.change(file, { folder: '2026/12' });
    await manager.change(file, { folder: '' });
    await manager.change(file, {});
    await expect(manager.change({ ...file, unreadable: true }, { name: 'c' })).rejects.toThrow('cannot be opened');

    const opened = await Promise.all(sent.map((each) => vault.openDetails<Record<string, unknown>>(
      each.info!, identity.publicKey)));
    expect(opened.map((each) => [each.name, each.folder])).toEqual([['b.jpg', 'Family'], ['a.jpg', null], ['a.jpg', '/']]);
    expect(folders.map((each) => each.key)).toEqual([identity.publicKey, identity.publicKey]);
  });
});

describe('contacts', () => {
  const entry = { id: 'c1', version: 3, name: 'Bo/Li', problem: null };
  const content = utf8(JSON.stringify({
    isOrganization: false,
    ...Object.fromEntries(['namePrefix', 'givenName', 'middleName', 'familyName', 'previousFamilyName', 'nameSuffix',
      'nickname', 'phoneticGivenName', 'phoneticMiddleName', 'phoneticFamilyName', 'organization',
      'phoneticOrganization', 'department', 'jobTitle'].map((name) => [name, ''])),
    ...Object.fromEntries(['phones', 'emails', 'urls', 'relations', 'addresses', 'dates', 'socialProfiles', 'messaging',
      'groups'].map((name) => [name, []])),
  }));
  const page = (version: number) => ({ list: 'L', records: [{ id: 'c1', version }], next: version, more: false });
  const now = () => Date.parse('2026-12-31T10:00:00.750Z');

  it('replaces a contact, keeping the old version', async () => {
    const putRecord = vi.fn(async (..._: Parameters<ServerAccessor['putRecord']>) => ({}));
    const manager = new DefaultRecordsManager(
      fake({ records: async () => page(3), putRecord }), new Vault(null), {} as never, now);

    await manager.replaceContact(entry, content);

    const [kind, id, change] = putRecord.mock.calls[0];
    expect([kind, id, change.editedAt, change.contentSha256])
      .toEqual(['contacts', 'c1', '2026-12-31T10:00:00Z', sha(change.content).toString('hex')]);
    expect(change).not.toHaveProperty('baseVersion');
  });

  it('seals and signs it on an encrypted account', async () => {
    const identity = await newIdentity();
    const putRecord = vi.fn(async (..._: Parameters<ServerAccessor['putRecord']>) => ({}));
    const manager = new DefaultRecordsManager(
      fake({ records: async () => page(3), putRecord }), new Vault(identity), {} as never, now);

    await manager.replaceContact(entry, content);

    const change = putRecord.mock.calls[0][2];
    expect(change.code).toBe(
      recordCode(identity, 'contacts', 'c1', change.editedAt, sha(payload(change.content))));
    expect(sha(await decrypt(identity.secret, change.content))).toEqual(sha(content));
  });

  it('refuses one that changed meanwhile', async () => {
    const putRecord = vi.fn();
    const manager = new DefaultRecordsManager(
      fake({ records: async () => page(4), putRecord }), new Vault(null), {} as never, now);

    await expect(manager.replaceContact(entry, content)).rejects.toThrow('has changed');
    expect(putRecord).not.toHaveBeenCalled();
  });

  it('saves the file under the contact\'s name', async () => {
    const save = vi.fn(async (_name: string, _type: string, _size: number | null, _from: () => ReadableStream) => {});
    const manager = new DefaultRecordsManager(fake({}), new Vault(null), { save } as never);

    await manager.download(entry, '{"a":1}');

    const [name, type, size, from] = save.mock.calls[0];
    expect([name, type, size]).toEqual(['Bo_Li.json', 'application/json', 7]);
    expect(await new Response(from()).text()).toBe('{"a":1}');
  });
});
