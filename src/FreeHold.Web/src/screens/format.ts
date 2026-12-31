export function bytes(value: number): string {
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit++;
  }
  return `${unit === 0 ? value : value.toFixed(1)} ${units[unit]}`;
}

/** A folder's name. A month's folder, such as "2026/12", is shown as the month. */
export function folderName(path: string): string {
  const parts = path.split('/');
  const last = parts[parts.length - 1];
  if (parts.length !== 2 || !/^\d{4}$/.test(parts[0]) || !/^(0[1-9]|1[0-2])$/.test(last)) return last;
  return new Date(2000, Number(last) - 1, 1).toLocaleDateString(undefined, { month: 'long' });
}

/** The address of a folder's page. */
export const folderLink = (path: string): string =>
  `#library${path ? `/${path.split('/').map(encodeURIComponent).join('/')}` : ''}`;

/** The day and time where the photo was taken, which is what its text starts with. */
export function when(takenAt: string | null): string {
  return takenAt ? new Date(takenAt.slice(0, 19)).toLocaleString() : 'Not known';
}

export const many = (count: number, one: string): string => `${count} ${one}${count === 1 ? '' : 's'}`;
