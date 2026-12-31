// The files and folders the user picked or dropped.
import type { Picked } from '../engines/uploadPlan.ts';

export interface Chosen {
  files: Picked[];
  /** Folders with nothing in them, which no file would make. */
  emptyFolders: string[];
}

/** From a file input. One that takes a folder says where in it each file was. */
export function picked(files: Iterable<File>): Chosen {
  return {
    files: [...files].map((file) => ({
      file,
      folder: file.webkitRelativePath.slice(0, Math.max(0, file.webkitRelativePath.lastIndexOf('/'))),
    })),
    emptyFolders: [],
  };
}

/** From a drop. Has to be called while the drop is being handled, as the browser forgets it afterwards. */
export function dropped(data: DataTransfer): Promise<Chosen> {
  const entries = [...data.items]
    .filter((item) => item.kind === 'file')
    .map((item) => item.webkitGetAsEntry?.() ?? item.getAsFile());
  return walk(entries);
}

async function walk(entries: (FileSystemEntry | File | null)[]): Promise<Chosen> {
  const chosen: Chosen = { files: [], emptyFolders: [] };
  const take = async (entry: FileSystemEntry, folder: string): Promise<void> => {
    if (entry.isFile) {
      const file = await new Promise<File>((resolve, reject) => (entry as FileSystemFileEntry).file(resolve, reject));
      chosen.files.push({ file, folder });
      return;
    }
    const path = folder ? `${folder}/${entry.name}` : entry.name;
    const reader = (entry as FileSystemDirectoryEntry).createReader();
    let any = false;
    // Given a part at a time, until there is no more.
    for (;;) {
      const part = await new Promise<FileSystemEntry[]>((resolve, reject) => reader.readEntries(resolve, reject));
      if (!part.length) break;
      any = true;
      for (const each of part) await take(each, path);
    }
    if (!any) chosen.emptyFolders.push(path);
  };
  for (const entry of entries) {
    if (entry instanceof File) chosen.files.push({ file: entry, folder: '' });
    else if (entry) await take(entry, '');
  }
  return chosen;
}
