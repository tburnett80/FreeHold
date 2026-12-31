// Contacts and calendar entries as something to read: a name for the list, and the fields for the page.
import type { RecordKind } from '../models.ts';

export type Entry = Record<string, unknown>;

export function title(kind: RecordKind, entry: Entry): string {
  const value = (name: string) => (typeof entry[name] === 'string' ? (entry[name] as string).trim() : '');
  if (kind === 'events') return value('title') || 'Untitled event';
  const person = [value('namePrefix'), value('givenName'), value('middleName'), value('familyName'), value('nameSuffix')]
    .filter(Boolean)
    .join(' ');
  const first = (name: string) => (entry[name] as { value?: string }[] | undefined)?.[0]?.value ?? '';
  return person || value('organization') || value('nickname') || first('emails') || first('phones') || 'No name';
}

/** "givenName" as "Given name". */
export function label(name: string): string {
  const words = name.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase().replace(/\bid\b/, 'ID').replace(/\burl/, 'URL');
  return words.charAt(0).toUpperCase() + words.slice(1);
}

export interface Field {
  label: string;
  /** Text, or fields of its own. */
  value: string | Field[];
}

/** What a person looks for first. The rest follow as the file has them. */
const FIRST = ['title', 'start', 'end', 'location', 'namePrefix', 'givenName', 'middleName', 'familyName', 'nameSuffix',
  'nickname', 'organization', 'jobTitle', 'department', 'phones', 'emails', 'addresses', 'birthday'];

const rank = (name: string): number => (FIRST.indexOf(name) + 1 || FIRST.length + 1);

/** Every field that says something. Empty text, empty lists and false are left out, as is the picture. */
export function fields(entry: unknown): Field[] {
  return Object.entries((entry ?? {}) as Entry)
    .sort(([a], [b]) => rank(a) - rank(b))
    .flatMap(([name, value]) => {
      if (name === 'photo') return [];
      const shown = show(value);
      return shown === null ? [] : [{ label: label(name), value: shown }];
    });
}

/**
 * A phone number, address or relation, which the app keeps with its own label. Null when that says nothing, and
 * undefined when this is not one.
 */
function labelled(value: unknown): Field | null | undefined {
  const item = value as { label?: unknown; value?: unknown; day?: unknown } | null;
  if (!item || typeof item !== 'object' || typeof item.label !== 'string') return undefined;
  const { label: name, ...rest } = item as Entry & { label: string };
  const only = Object.keys(rest).length === 1 ? (item.value ?? item.day) : rest;
  const shown = show(only);
  return shown === null ? null : { label: name ? label(name) : 'Other', value: shown };
}

/** A birthday or other date, whose year may not be known. */
function day(value: object): string | null {
  const { year, month, day, calendar } = value as { year?: number; month?: number; day?: number; calendar?: string };
  if (typeof month !== 'number' || typeof day !== 'number' || calendar) return null;
  const date = new Date(2000, month - 1, day);
  date.setFullYear(year ?? 2000);
  return date.toLocaleDateString(undefined, { month: 'long', day: 'numeric', ...(year ? { year: 'numeric' } : {}) });
}

function show(value: unknown): string | Field[] | null {
  if (value === null || value === undefined || value === '' || value === false) return null;
  if (value === true) return 'Yes';
  if (typeof value === 'string') {
    // Such as "2026-12-30T14:00:00Z".
    return /^\d{4}-\d\d-\d\dT[\d:.]+(Z|[+-]\d\d:\d\d)$/.test(value) ? new Date(value).toLocaleString() : value;
  }
  if (typeof value !== 'object') return String(value);
  if (!Array.isArray(value)) {
    const date = day(value);
    if (date) return date;
    const parts = fields(value);
    return parts.length ? parts : null;
  }
  if (value.length && value.every((each) => typeof each !== 'object')) return value.join(', ');
  const parts = value.flatMap((each, index) => {
    const named = labelled(each);
    if (named !== undefined) return named ? [named] : [];
    const shown = show(each);
    return shown === null ? [] : [{ label: String(index + 1), value: shown }];
  });
  return parts.length ? parts : null;
}
