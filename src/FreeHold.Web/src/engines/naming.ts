// Names of files and folders: what the server accepts, and what to call a file whose name is taken.

/** The same name, however it is written, so that two that would clash on a disk are seen as one. */
export const sameName = (name: string): string => name.normalize('NFC').toLowerCase();

/** "name (1).ext", or the next number that is free. "taken" holds names as "sameName" gives them. */
export function freeName(name: string, taken: Set<string>): string {
  if (!taken.has(sameName(name))) return name;
  const dot = name.lastIndexOf('.');
  const [stem, ending] = dot > 0 ? [name.slice(0, dot), name.slice(dot)] : [name, ''];
  for (let number = 1; ; number++) {
    const next = `${stem} (${number})${ending}`;
    if (!taken.has(sameName(next))) return next;
  }
}

export function nameProblem(name: string): string | null {
  if (!name.trim()) return 'Enter a name.';
  if (name.length > 255) return 'That name is too long.';
  // eslint-disable-next-line no-control-regex
  if (/[/\\\u0000-\u001f\u007f-\u009f]/.test(name)) return 'A name cannot have / or \\ in it.';
  return null;
}

const DEVICE = /^(con|prn|aux|nul|com\d|lpt\d)(\.|$)/i;

/** Why one part of a folder's path would be refused. The server's rules, told before anything is sent. */
export function folderNameProblem(name: string): string | null {
  if (!name) return 'Enter a name.';
  if (/^[. ]|[. ]$/.test(name)) return 'A folder name cannot start or end with a dot or a space.';
  // eslint-disable-next-line no-control-regex
  if (/[<>:"/\\|?*\u0000-\u001f\u007f-\u009f]/.test(name)) return 'A folder name cannot have < > : " / \\ | ? * in it.';
  if (DEVICE.test(name)) return `"${name}" cannot be used as a folder name.`;
  if (new TextEncoder().encode(name).length > 200) return 'That name is too long.';
  return null;
}

/** Whether a folder is shown inside "Library": one photo backup makes at the top, a year's or "Undated", or one below it. */
export const inLibrary = (path: string): boolean => /^(\d{4}|Undated)(\/|$)/.test(path);

/** Why a folder at the top cannot take a name: it is that of one of the three always there. */
export const topNameProblem = (name: string): string | null =>
  ['contacts', 'calendar', 'library'].includes(sameName(name)) ? `"${name}" is already there.` : null;

export function folderProblem(path: string): string | null {
  const parts = path.split('/');
  if (parts.length > 10 || path.length > 500) return 'That folder is too deep or its path too long.';
  return parts.map(folderNameProblem).find((problem) => problem !== null) ?? null;
}

export const join = (folder: string, name: string): string => (folder ? `${folder}/${name}` : name);

export const lastPart = (path: string): string => path.slice(path.lastIndexOf('/') + 1);

export const parentOf = (path: string): string => path.slice(0, Math.max(0, path.lastIndexOf('/')));

export const isWithin = (path: string, folder: string): boolean => path === folder || path.startsWith(`${folder}/`);

/**
 * Whether something dragged would move by being dropped on "target". "dragged" is the folder being dragged, or null for
 * files, which are all in "current".
 */
export const canReceive = (target: string, dragged: string | null, current: string): boolean =>
  dragged === null ? target !== current : target !== parentOf(dragged) && !isWithin(target, dragged);

/** The folder a file taken then is filed in when none is chosen. */
export function dateFolder(takenAt: string | null): string {
  return takenAt ? takenAt.slice(0, 7).replace('-', '/') : 'Undated';
}

export const isDateFolder = (folder: string): boolean => /^(\d{4}(\/(0[1-9]|1[0-2]))?|undated)$/i.test(folder);
