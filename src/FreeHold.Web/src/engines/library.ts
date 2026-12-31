// How files are shown: one folder at a time, with the files that make up one thing shown as one item.
import type { LibraryFile, ServerChange } from '../models.ts';

/** Files that make up one thing: a Live Photo's picture and video, or an original and its edits. */
export interface Item {
  id: string;
  /** Originals before edits, and the photo of a Live Photo before its video. */
  files: LibraryFile[];
}

export interface Month {
  /** "2026-12", or "" for no date. */
  id: string;
  items: Item[];
}

export interface Year {
  id: string;
  months: Month[];
}

export const isVideo = (file: LibraryFile): boolean => file.contentType.startsWith('video/');
export const isImage = (file: LibraryFile): boolean => file.contentType.startsWith('image/');
export const isHeic = (file: { contentType: string; name: string }): boolean =>
  /^image\/hei[cf]/.test(file.contentType) || /\.hei[cf]$/i.test(file.name);

export function isErased(change: ServerChange): change is { id: string; erased: true } {
  return 'erased' in change;
}

export function group(files: LibraryFile[]): Item[] {
  const byId = new Map(files.map((file) => [file.id, file]));
  const groups = new Map<string, LibraryFile[]>();
  for (const file of files) {
    const main = (file.editOf && byId.get(file.editOf)) || file;
    const id = main.groupId ?? main.id;
    const group = groups.get(id);
    if (group) group.push(file);
    else groups.set(id, [file]);
  }
  const rank = (file: LibraryFile) => (file.editOf ? 2 : 0) + (isVideo(file) ? 1 : 0);
  const taken = (item: Item) => Date.parse(item.files[0].takenAt ?? '') || 0;
  return [...groups]
    .map(([id, files]) => ({ id, files: files.sort((a, b) => rank(a) - rank(b)) }))
    .sort((a, b) => taken(b) - taken(a) || (a.id < b.id ? 1 : -1));
}

/** The ids of everything "Replace" takes away: the whole item of each matched file, so both files of a Live Photo. */
export function wholeItems(matched: LibraryFile[], files: LibraryFile[]): string[] {
  const ids = new Set(matched.map((file) => file.id));
  return group(files)
    .filter((item) => item.files.some((file) => ids.has(file.id)))
    .flatMap((item) => item.files.map((file) => file.id));
}

/** The file whose picture stands for the item: the newest edit of its first file, or that file. */
export function shown(item: Item): LibraryFile {
  const main = item.files[0];
  const edits = item.files.filter((file) => file.editOf === main.id);
  return edits.sort((a, b) => Date.parse(b.uploadedAt) - Date.parse(a.uploadedAt))[0] ?? main;
}

const isNumber = (name: string): boolean => /^(\d\d|\d{4})$/.test(name);

/**
 * The folders directly in "folder" ("" for the top), worked out from the paths of folders that hold something. Named
 * ones come first, then years and months newest first, then what has no date.
 */
export function children(paths: string[], folder: string): string[] {
  const prefix = folder ? `${folder}/` : '';
  const names = new Set<string>();
  for (const path of paths) {
    if (path.startsWith(prefix) && path.length > prefix.length) names.add(path.slice(prefix.length).split('/')[0]);
  }
  const rank = (name: string) => (name === 'Undated' ? 2 : isNumber(name) ? 1 : 0);
  return [...names]
    .sort((a, b) => rank(a) - rank(b) || (rank(a) === 1 ? b.localeCompare(a) : a.localeCompare(b)))
    .map((name) => prefix + name);
}
