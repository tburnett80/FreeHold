import { sourceOf } from '../src/engines/about.ts';
import { canReceive, inLibrary, topNameProblem } from '../src/engines/naming.ts';
import { asText, audioType, viewOf } from '../src/engines/view.ts';
import { armor, Encrypter } from 'age-encryption';
import { describe, expect, it } from 'vitest';
import {
  chunkCount, chunkStream, decryptBytes, headerLength, openHeader, payloadOf, plainSize,
} from '../src/engines/age.ts';
import { entries, split } from '../src/engines/archive.ts';
import { collect, concat, fromHex, text, utf8 } from '../src/engines/bytes.ts';
import { fields, label, title } from '../src/engines/entries.ts';
import { isLocked, KeyError, readIdentity } from '../src/engines/keyFile.ts';
import { children, group, isErased, isHeic, shown } from '../src/engines/library.ts';
import { contentTag, deleteCode, recordCode, safeName, thumbnailCode, Vault } from '../src/engines/vault.ts';
import type { LibraryFile } from '../src/models.ts';
import {
  base64, encrypt, encryptedFile, mac, newIdentity, pattern, record, serverFile, sha, streamOf, tag,
} from './helpers.ts';

describe('age', () => {
  it.each([0, 1, 65535, 65536, 65537, 131072])('decryptBytes_FileOf%iBytes_GivesTheContent', async (size) => {
    const identity = await newIdentity();
    const file = await encrypt(identity, pattern(size));

    expect(await decryptBytes(file, identity.secret)).toEqual(pattern(size));
    expect(plainSize(file.length, await openHeader(file, identity.secret))).toBe(size);
  });

  it('chunkStream_PiecesFromTheMiddle_DecryptsOnlyThose', async () => {
    const identity = await newIdentity();
    const file = await encrypt(identity, pattern(200_000));
    const opened = await openHeader(file, identity.secret);
    const sealed = 65536 + 16;
    const stored = file.subarray(opened.start + sealed, opened.start + 2 * sealed);

    const out = await collect(streamOf(stored.subarray(0, 10), stored.subarray(10))
      .pipeThrough(chunkStream(opened, 1, 1, chunkCount(file.length, opened))));

    expect(out).toEqual(pattern(200_000).subarray(65536, 131072));
  });

  it('chunkStream_FileCutShort_Fails', async () => {
    const identity = await newIdentity();
    const file = await encrypt(identity, pattern(100_000));
    const opened = await openHeader(file, identity.secret);
    const cut = streamOf(file.subarray(opened.start, opened.start + 65552));

    await expect(collect(cut.pipeThrough(chunkStream(opened, 0, 1, 2)))).rejects.toThrow();
  });

  it('openHeader_NotAnAgeFile_Fails', async () => {
    await expect(openHeader(utf8('hello'), 'AGE-SECRET-KEY-1')).rejects.toThrow('not an age file');
    expect(headerLength(utf8('a\n--- mac'))).toBeNull();
    expect(() => payloadOf(utf8('hello'))).toThrow('not an age file');
  });
});

describe('key files', () => {
  const written = (secret: string) => utf8(`# created: today\n${secret}\n`);

  async function locked(content: Uint8Array, password: string): Promise<Uint8Array> {
    const encrypter = new Encrypter();
    encrypter.setScryptWorkFactor(10);
    encrypter.setPassphrase(password);
    return encrypter.encrypt(content);
  }

  it('readIdentity_PlainFile_GivesBothKeys', async () => {
    const identity = await newIdentity();

    expect(await readIdentity(written(identity.secret.toLowerCase()), '')).toEqual(identity);
  });

  it('readIdentity_LockedFile_OpensWithThePassword', async () => {
    const identity = await newIdentity();
    const file = await locked(written(identity.secret), 'made-up');

    expect(isLocked(file)).toBe(true);
    expect(await readIdentity(file, 'made-up')).toEqual(identity);
    await expect(readIdentity(file, '')).rejects.toThrow('locked');
    await expect(readIdentity(file, 'wrong')).rejects.toThrow('does not open');
  });

  it('readIdentity_ArmorThatLostItsLineBreaks_Opens', async () => {
    const identity = await newIdentity();
    const pasted = armor.encode(await locked(written(identity.secret), 'made-up')).replace(/\n/g, ' ');

    expect(await readIdentity(utf8(pasted), 'made-up')).toEqual(identity);
  });

  it('readIdentity_NoKeyOrDamagedKey_Fails', async () => {
    await expect(readIdentity(utf8('nothing'), '')).rejects.toThrow(KeyError);
    await expect(readIdentity(utf8(`AGE-SECRET-KEY-1${'Q'.repeat(58)}`), '')).rejects.toThrow('damaged');
  });
});

describe('vault', () => {
  it('Codes_MadeWithTheKey_MatchTheSecondImplementation', async () => {
    const identity = await newIdentity();
    const hash = sha(utf8('content'));
    const named = concat(utf8('contacts\nabc\n'), fromHex('0000000000000001'));

    expect(contentTag(identity, 7, hash)).toBe(tag(identity, utf8('content')));
    expect(thumbnailCode(identity, 'ABC', hash)).toBe(mac(identity, 'thumbnail-code', concat(utf8('abc\n'), hash)));
    expect(recordCode(identity, 'contacts', 'ABC', '1970-01-01T00:00:01.900Z', hash))
      .toBe(mac(identity, 'record-code', concat(named, hash)));
    expect(deleteCode(identity, 'contacts', 'ABC', '1970-01-01T00:00:01Z')).toBe(mac(identity, 'delete-code', named));
  });

  it.each([['../../etc/passwd', 'passwd'], ['a\\b.jpg', 'b.jpg'], ['..', 'file'], ['', 'file']])(
    'safeName_%s_IsOnlyAName', (name, safe) => expect(safeName(name)).toBe(safe));

  it('reveal_PlainFile_TakesTheFolderFromTheMonth', async () => {
    const vault = new Vault(null);

    const dated = await vault.reveal(serverFile('a', utf8('x')));
    const undated = await vault.reveal(serverFile('b', utf8('x'), { takenAt: null, name: null, contentType: null }));

    expect([dated.folder, dated.month, dated.unreadable]).toEqual(['2026/12', '2026-12', false]);
    expect([undated.folder, undated.name, undated.contentType])
      .toEqual(['Undated', 'Cannot be opened', 'application/octet-stream']);
    expect(dated.sha256).toBe(sha(utf8('x')).toString('hex'));
  });

  it('reveal_EncryptedFile_FillsInTheDetails', async () => {
    const identity = await newIdentity();
    const { file } = await encryptedFile(identity, 'a', utf8('picture'), {
      name: '../b.heic', folder: '../Family/./Garden', editOf: 'ABC',
    });

    const known = await new Vault(identity).reveal(file);

    expect(known).toMatchObject({
      name: 'b.heic', folder: 'Family/Garden', editOf: 'abc', sizeBytes: 7, month: '2026-12', unreadable: false,
    });
    expect(known.sha256).toBe(sha(utf8('picture')).toString('hex'));
  });

  it('reveal_DetailsOfAnotherFileOrKey_IsUnreadable', async () => {
    const identity = await newIdentity();
    const { file } = await encryptedFile(identity, 'a', utf8('picture'));
    const other = await encryptedFile(identity, 'b', utf8('other'));
    const vault = new Vault(identity);

    expect((await vault.reveal({ ...file, info: other.file.info })).unreadable).toBe(true);
    expect((await vault.reveal({ ...file, key: 'age1other' })).unreadable).toBe(true);
    expect((await new Vault(null).reveal(file)).unreadable).toBe(true);
  });

  it('openThumbnail_MadeForThisFile_Opens', async () => {
    const identity = await newIdentity();
    const content = await encrypt(identity, utf8('small'));
    const code = mac(identity, 'thumbnail-code', concat(utf8('id\n'), sha(payloadOf(content))));
    const vault = new Vault(identity);

    expect(text(await vault.openThumbnail({ content, key: identity.publicKey, code }, 'id'))).toBe('small');
    await expect(vault.openThumbnail({ content, key: identity.publicKey, code }, 'other')).rejects.toThrow();
    expect(await new Vault(null).openThumbnail({ content, key: null, code: null }, 'id')).toEqual(content);
  });

  it('openRecord_EncryptedEntry_OpensOnlyWhenMadeWithTheKey', async () => {
    const identity = await newIdentity();
    const made = await record(identity, 'events', 'e1', 1, { title: 'Picnic' });
    const vault = new Vault(identity);

    expect(text(await vault.openRecord(made, 'events'))).toContain('Picnic');
    await expect(vault.openRecord({ ...made, code: '00' }, 'events')).rejects.toThrow('not made with your key');
    await expect(vault.openRecord(made, 'contacts')).rejects.toThrow();
    await expect(vault.openRecord({ ...made, contentMissing: true }, 'events')).rejects.toThrow('lost');
  });

  it('openRecord_PlainEntry_ChecksTheChecksum', async () => {
    const made = await record(null, 'events', 'e1', 1, { title: 'Picnic' });
    const vault = new Vault(null);

    expect(text(await vault.openRecord(made, 'events'))).toContain('Picnic');
    await expect(vault.openRecord({ ...made, content: base64(utf8('{}')) }, 'events')).rejects.toThrow('damaged');
  });

  it('isDeleted_UnsignedDelete_IsIgnored', async () => {
    const identity = await newIdentity();
    const made = await record(identity, 'contacts', 'c1', 1, {});
    const gone = { ...made, deletedAt: '2026-12-06T00:00:00Z' };

    expect(new Vault(identity).isDeleted(made, 'contacts')).toBe(false);
    expect(new Vault(identity).isDeleted(gone, 'contacts')).toBe(true);
    expect(new Vault(identity).isDeleted({ ...gone, deleteCode: null }, 'contacts')).toBe(false);
    expect(new Vault(null).isDeleted(gone, 'contacts')).toBe(true);
  });
});

async function known(id: string, more: Partial<LibraryFile> = {}): Promise<LibraryFile> {
  return { ...(await new Vault(null).reveal(serverFile(id, utf8(id)))), ...more };
}

describe('library', () => {
  it('group_LivePhotoAndEdit_IsOneItemWithThePhotoFirst', async () => {
    const video = await known('v', { groupId: 'g', contentType: 'video/quicktime' });
    const photo = await known('p', { groupId: 'g' });
    const older = await known('e1', { editOf: 'p', uploadedAt: '2026-12-03T00:00:00Z' });
    const newer = await known('e2', { editOf: 'p', uploadedAt: '2026-12-04T00:00:00Z' });
    const alone = await known('z', { takenAt: null, month: '' });

    const items = group([video, older, photo, newer, alone]);

    expect(items.map((item) => item.id)).toEqual(['g', 'z']);
    expect(items[0].files.map((file) => file.id)).toEqual(['p', 'v', 'e1', 'e2']);
    expect(shown(items[0]).id).toBe('e2');
    expect(shown(items[1]).id).toBe('z');
  });

  it('children_Top_IsNamedFoldersThenYearsNewestFirstThenUndated', () => {
    const paths = ['2025/01', 'Undated', '2026', '2026/12', 'Scans', 'Family/Old', '2026/02'];

    expect(children(paths, '')).toEqual(['Family', 'Scans', '2026', '2025', 'Undated']);
    expect(children(paths, '2026')).toEqual(['2026/12', '2026/02']);
    expect(children(paths, 'Family')).toEqual(['Family/Old']);
    expect(children(paths, 'Scans')).toEqual([]);
  });

  it('Kinds_AreToldApart', () => {
    expect(isHeic({ contentType: 'image/heif', name: 'a' })).toBe(true);
    expect(isHeic({ contentType: 'application/octet-stream', name: 'a.HEIC' })).toBe(true);
    expect(isHeic({ contentType: 'image/jpeg', name: 'a.jpg' })).toBe(false);
    expect(isErased({ id: 'a', erased: true })).toBe(true);
  });
});

describe('zip names', () => {
  it('entries_SameName_GetsANumber', async () => {
    const files = [await known('a', { name: 'x.jpg' }), await known('b', { name: 'X.jpg' }),
      await known('c', { name: '.hidden' }), await known('d', { name: '.hidden' })];

    expect(entries(files).map((entry) => entry.path))
      .toEqual(['2026/12/x.jpg', '2026/12/X (2).jpg', '2026/12/.hidden', '2026/12/.hidden (2)']);
  });

  it('split_TooLargeTogether_MakesGroups', async () => {
    const files = await Promise.all([4, 4, 20, 1].map((sizeBytes, i) => known(String(i), { sizeBytes })));

    expect(split(entries(files), 10).map((part) => part.length)).toEqual([2, 1, 1]);
  });
});

describe('contacts and events', () => {
  it('title_PicksTheBestName', () => {
    expect(title('contacts', { givenName: 'Ada', familyName: 'Example' })).toBe('Ada Example');
    expect(title('contacts', { organization: 'Acme' })).toBe('Acme');
    expect(title('contacts', { emails: [{ value: 'a@example.test' }] })).toBe('a@example.test');
    expect(title('contacts', {})).toBe('No name');
    expect(title('events', { title: ' Picnic ' })).toBe('Picnic');
    expect(title('events', {})).toBe('Untitled event');
  });

  it('fields_EveryShape_IsReadable', () => {
    const all = fields({
      zebra: 'last', photo: 'AAAA', givenName: 'Ada', empty: '', off: false, on: true, count: 2, tags: ['a', 'b'],
      none: [], born: { month: 3, day: 4, year: 1990 }, birthday: { month: 3, day: 4 },
      odd: { calendar: 'x', month: 1, day: 1 }, nested: [{ a: 'b' }], blank: {}, start: '2026-12-30T14:00:00Z',
      phones: [{ label: 'mobile', value: '555' }, { label: '', value: '556' }, { label: 'gone', value: '' }],
      dates: [{ label: 'anniversary', day: { month: 1, day: 2 } }],
    });
    const by = Object.fromEntries(all.map((field) => [field.label, field.value]));

    expect(all.map((field) => field.label).slice(0, 2)).toEqual(['Start', 'Given name']);
    for (const left of ['Photo', 'Empty', 'Off', 'None', 'Blank']) expect(by).not.toHaveProperty(left);
    expect(by).toMatchObject({ On: 'Yes', Count: '2', Tags: 'a, b', Zebra: 'last' });
    expect(by.Phones).toEqual([{ label: 'Mobile', value: '555' }, { label: 'Other', value: '556' }]);
    expect(by.Born).toContain('1990');
    expect(by.Nested).toEqual([{ label: '1', value: [{ label: 'A', value: 'b' }] }]);
    expect(label('eventId')).toBe('Event ID');
    expect(label('url')).toBe('URL');
    expect(fields(null)).toEqual([]);
  });
});

describe('view', () => {
  it.each([
    ['a.jpg', 'image/jpeg', 'picture'],
    ['a.mov', 'video/quicktime', 'video'],
    ['a.ts', 'video/mp2t', 'video'],
    ['a.ts', 'application/octet-stream', 'text'],
    ['a.mp3', 'audio/mpeg', 'audio'],
    ['a.flac', 'application/octet-stream', 'audio'],
    ['a.pdf', 'application/pdf', 'pdf'],
    ['a', 'application/pdf', 'pdf'],
    ['a.txt', 'text/plain', 'text'],
    ['a.json', 'application/json', 'text'],
    ['a.csv', 'text/csv', 'text'],
    ['a.swift', 'application/octet-stream', 'text'],
    ['a.html', 'text/html', 'text'],
    ['a.svg', 'image/svg+xml', 'text'],
    ['a', 'image/svg+xml', 'text'],
    ['a.vcf', 'text/vcard', 'text'],
    ['a.rtf', 'text/rtf', null],
    ['a.docx', 'application/octet-stream', null],
    ['a.ods', 'application/vnd.oasis.opendocument.spreadsheet', null],
    ['a.zip', 'application/zip', null],
  ])('viewOf_%s_%s_Is%s', (name, contentType, view) => {
    expect(viewOf({ name, contentType })).toBe(view);
  });

  it.each([
    ['a.m4a', 'audio/x-m4a', 'audio/x-m4a'],
    ['a.opus', 'application/octet-stream', 'audio/ogg'],
    ['a.mid', 'text/html', 'audio/mpeg'],
  ])('audioType_%s_%s_IsAlwaysAudio', (name, contentType, type) => {
    expect(audioType({ name, contentType })).toBe(type);
  });

  it('asText_Utf16_IsRead', () => {
    expect(asText(new Uint8Array([0xff, 0xfe, 0x68, 0, 0x69, 0]), false)).toBe('hi');
    expect(asText(new Uint8Array([0xfe, 0xff, 0, 0x68, 0, 0x69]), false)).toBe('hi');
  });

  it('asText_CutInACharacter_LeavesItOut', () => {
    expect(asText(new Uint8Array([0x61, 0xc3]), true)).toBe('a');
  });

  it('asText_Binary_IsNull', () => {
    expect(asText(new Uint8Array([0x50, 0x4b, 0, 1]), false)).toBeNull();
  });
});

describe('the top folders', () => {
  it('keeps what photo backup makes, and what is in it, inside the Library', () => {
    expect(['2026', '2026/12', '2026/Trip', 'Undated'].every(inLibrary)).toBe(true);
    expect(['', 'Documents', 'Undated scans', '20260', 'Trips/2026'].some(inLibrary)).toBe(false);
  });

  it('refuses the names of the three folders that are always there', () => {
    expect(['Contacts', 'calendar', 'LIBRARY'].map(topNameProblem).every(Boolean)).toBe(true);
    expect(topNameProblem('Documents')).toBeNull();
  });
});

describe('canReceive', () => {
  it.each([
    ['b', null, 'a', true],
    ['', null, 'a', true],
    ['a', null, 'a', false],
    ['b', 'a/x', 'a', true],
    ['', 'a/x', 'a', true],
    ['a', 'a/x', 'a', false],
    ['', 'x', '', false],
    ['x', 'x', '', false],
    ['x/y', 'x', '', false],
    ['xy', 'x', '', true],
  ])('canReceive_%s_Dragging%s_In%s_Is%s', (target, dragged, current, can) => {
    expect(canReceive(target, dragged, current)).toBe(can);
  });
});

describe('sourceOf', () => {
  const repository = 'https://example.test/freehold';

  it.each([
    ['1.2.3', `${repository}/tree/v1.2.3`, 'Source code (version 1.2.3)'],
    ['1.2.3-pr.5', repository, 'Source code (version 1.2.3-pr.5)'],
    ['0.0.0', repository, 'Source code (version 0.0.0)'],
    ['', repository, 'Source code'],
  ])('sourceOf_%s_LinksTo%s', (version, url, label) => {
    expect(sourceOf(version, repository)).toEqual({ url, label });
  });
});
