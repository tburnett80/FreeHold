// What goes into a zip: names that keep their folders and never clash, split where one zip would be too large.
import type { LibraryFile } from '../models.ts';

export interface Entry {
  file: LibraryFile;
  path: string;
}

export function entries(files: LibraryFile[]): Entry[] {
  const taken = new Set<string>();
  return files.map((file) => {
    const dot = file.name.lastIndexOf('.');
    const [stem, ending] = dot > 0 ? [file.name.slice(0, dot), file.name.slice(dot)] : [file.name, ''];
    let path = `${file.folder}/${file.name}`;
    for (let n = 2; taken.has(path.toLowerCase()); n++) path = `${file.folder}/${stem} (${n})${ending}`;
    taken.add(path.toLowerCase());
    return { file, path };
  });
}

/** Groups of no more than "maxBytes" each. A file larger than that is alone in its group. */
export function split(all: Entry[], maxBytes: number): Entry[][] {
  const parts: Entry[][] = [];
  let size = Infinity;
  for (const entry of all) {
    if (size + entry.file.sizeBytes > maxBytes) {
      parts.push([]);
      size = 0;
    }
    parts[parts.length - 1].push(entry);
    size += entry.file.sizeBytes;
  }
  return parts;
}
