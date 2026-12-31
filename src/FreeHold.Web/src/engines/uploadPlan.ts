// What uploading a choice of files will do: where each goes, under which name, and what it takes the place of.
import type { LibraryFile } from '../models.ts';
import { wholeItems } from './library.ts';
import { folderProblem, freeName, join, nameProblem, sameName } from './naming.ts';

/** A chosen file and the folder it came in, relative to the choice. */
export interface Picked {
  file: File;
  folder: string;
}

export interface Planned {
  file: File;
  name: string;
  /** Where it goes, from the top. */
  folder: string;
  /** A file there has this name already. */
  taken: boolean;
  problem: string | null;
}

export type Choice = 'replace' | 'both';

export interface Final {
  file: File;
  name: string;
  folder: string;
  replaces: string[];
}

/** "existing" holds the files now in each folder that is uploaded to, by the folder as "sameName" gives it. */
export function plan(
  picked: Picked[], names: string[], destination: string, existing: Map<string, LibraryFile[]>,
): Planned[] {
  return picked.map(({ file, folder }, index) => {
    const name = names[index];
    const target = [destination, folder].filter(Boolean).join('/');
    return {
      file,
      name,
      folder: target,
      taken: (existing.get(sameName(target)) ?? []).some((each) => sameName(each.name) === sameName(name)),
      problem: nameProblem(name) ?? (target ? folderProblem(target) : null),
    };
  });
}

/** The names to send under. "replace" takes the old file's place; "both" numbers the new one. */
export function settle(
  planned: Planned[], choices: Choice[], existing: Map<string, LibraryFile[]>,
): Final[] {
  const used = new Map<string, Set<string>>();
  const gone = new Set<string>();
  return planned.map(({ file, name, folder, taken }, index) => {
    const key = sameName(folder);
    let names = used.get(key);
    if (!names) {
      names = new Set((existing.get(key) ?? []).map((each) => sameName(each.name)));
      used.set(key, names);
    }
    const path = sameName(join(folder, name));
    // Two of the chosen files may have one name. Only the first takes the old one's place.
    if (taken && choices[index] === 'replace' && !gone.has(path)) {
      gone.add(path);
      const there = existing.get(key) ?? [];
      const replaces = wholeItems(there.filter((each) => sameName(each.name) === sameName(name)), there);
      return { file, name, folder, replaces };
    }
    const free = freeName(name, names);
    names.add(sameName(free));
    return { file, name: free, folder, replaces: [] };
  });
}
