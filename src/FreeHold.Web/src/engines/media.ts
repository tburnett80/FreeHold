// What a chosen file is: its type, when a picture was taken, and which two files are one Live Photo.

const TYPES: Record<string, string> = {
  jpg: 'image/jpeg', jpeg: 'image/jpeg', png: 'image/png', gif: 'image/gif', webp: 'image/webp', heic: 'image/heic',
  heif: 'image/heif', avif: 'image/avif', tif: 'image/tiff', tiff: 'image/tiff', dng: 'image/x-adobe-dng',
  mov: 'video/quicktime', mp4: 'video/mp4', m4v: 'video/x-m4v', webm: 'video/webm', mp3: 'audio/mpeg',
  m4a: 'audio/mp4', wav: 'audio/wav', pdf: 'application/pdf', txt: 'text/plain', csv: 'text/csv', md: 'text/markdown',
  json: 'application/json', zip: 'application/zip', doc: 'application/msword', xls: 'application/vnd.ms-excel',
  docx: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
  xlsx: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
  pptx: 'application/vnd.openxmlformats-officedocument.presentationml.presentation',
};

const ending = (name: string): string => name.slice(name.lastIndexOf('.') + 1).toLowerCase();

/** Browsers know no type for some files, such as HEIC on Windows. */
export function typeOf(name: string, told: string): string {
  return TYPES[ending(name)] ?? (told || 'application/octet-stream');
}

/** Enough of a picture to hold what the camera wrote about it. */
export const EXIF_BYTES = 256 * 1024;

/**
 * When the camera says a JPEG or HEIC picture was taken, such as "2026-12-01T09:00:00+01:00". Null when it does not
 * say. "offset" is used where the camera left out its own.
 */
export function takenAt(start: Uint8Array, offset: (when: Date) => string = localOffset): string | null {
  for (let at = 0; at + 14 < start.length; at++) {
    // "Exif\0\0", then the TIFF block it describes.
    if (start[at] === 0x45 && start[at + 1] === 0x78 && start[at + 2] === 0x69 && start[at + 3] === 0x66
      && start[at + 4] === 0 && start[at + 5] === 0) {
      const found = fromTiff(start.subarray(at + 6), offset);
      if (found) return found;
    }
  }
  return null;
}

function localOffset(when: Date): string {
  const minutes = -when.getTimezoneOffset();
  const two = (value: number) => String(value).padStart(2, '0');
  const size = Math.abs(minutes);
  return `${minutes < 0 ? '-' : '+'}${two(Math.floor(size / 60))}:${two(size % 60)}`;
}

function fromTiff(tiff: Uint8Array, offset: (when: Date) => string): string | null {
  const little = tiff[0] === 0x49 && tiff[1] === 0x49;
  if (!little && !(tiff[0] === 0x4d && tiff[1] === 0x4d)) return null;
  const view = new DataView(tiff.buffer, tiff.byteOffset, tiff.byteLength);
  /** Where each tag of one directory has its entry. */
  const directory = (at: number): Map<number, number> => {
    const tags = new Map<number, number>();
    if (at + 2 > view.byteLength) return tags;
    const count = view.getUint16(at, little);
    for (let i = 0; i < count && at + 14 + i * 12 <= view.byteLength; i++) {
      const entry = at + 2 + i * 12;
      tags.set(view.getUint16(entry, little), entry);
    }
    return tags;
  };
  const words = (entry: number | undefined): string => {
    if (entry === undefined) return '';
    const length = view.getUint32(entry + 4, little);
    const at = length > 4 ? view.getUint32(entry + 8, little) : entry + 8;
    return String.fromCharCode(...tiff.subarray(at, at + Math.min(length, 64))).replace(/\0.*$/s, '');
  };

  if (view.byteLength < 8) return null;
  const pointer = directory(view.getUint32(4, little)).get(0x8769);
  if (pointer === undefined) return null;
  const exif = directory(view.getUint32(pointer + 8, little));
  // DateTimeOriginal, such as "2026:12:01 09:00:00".
  const match = /^(\d{4}):(\d\d):(\d\d) (\d\d:\d\d:\d\d)/.exec(words(exif.get(0x9003)));
  if (!match || match[1] === '0000') return null;
  const local = `${match[1]}-${match[2]}-${match[3]}T${match[4]}`;
  const when = new Date(local);
  if (Number.isNaN(when.getTime())) return null;
  const told = words(exif.get(0x9011));
  return local + (/^[+-]\d\d:\d\d$/.test(told) ? told : offset(when));
}

/**
 * A group for each still picture and video of the same folder and name, as a Live Photo's two files are. Gives the
 * group of each, by its place in the list.
 */
export function livePhotos(files: { folder: string; name: string }[], newId: () => string): (string | null)[] {
  const pairs = new Map<string, { still: number[]; video: number[] }>();
  files.forEach(({ folder, name }, index) => {
    const dot = name.lastIndexOf('.');
    const kind = ['heic', 'heif', 'jpg', 'jpeg'].includes(ending(name)) ? 'still'
      : ending(name) === 'mov' ? 'video' : null;
    if (dot <= 0 || !kind) return;
    const key = `${folder}/${name.slice(0, dot)}`.toLowerCase();
    const pair = pairs.get(key) ?? { still: [], video: [] };
    pair[kind].push(index);
    pairs.set(key, pair);
  });
  const groups: (string | null)[] = files.map(() => null);
  for (const { still, video } of pairs.values()) {
    if (still.length !== 1 || video.length !== 1) continue;
    const id = newId();
    groups[still[0]] = groups[video[0]] = id;
  }
  return groups;
}

/** A new id. A page served over plain HTTP has no randomUUID. */
export function newId(): string {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}
