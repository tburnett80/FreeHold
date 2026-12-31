// A changed contact file. The iPhone app reads a contact only when every field it expects is there and of its kind
// (ContactCard in Sync.swift), so a file that would be lost on the phone is refused here.
import { text, utf8 } from './bytes.ts';

const TEXTS = ['namePrefix', 'givenName', 'middleName', 'familyName', 'previousFamilyName', 'nameSuffix', 'nickname',
  'phoneticGivenName', 'phoneticMiddleName', 'phoneticFamilyName', 'organization', 'phoneticOrganization',
  'department', 'jobTitle'];

/** The most the server takes for one entry. */
const MAX_BYTES = 10 * 1024 * 1024;

type Value = Record<string, unknown>;

const isObject = (value: unknown): value is Value =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

const hasTexts = (value: unknown, names: string[]): boolean =>
  isObject(value) && names.every((name) => typeof value[name] === 'string');

const absent = (value: unknown): boolean => value === undefined || value === null;

const isDay = (value: unknown): boolean => isObject(value)
  && Number.isInteger(value.month) && Number.isInteger(value.day)
  && (absent(value.year) || Number.isInteger(value.year))
  && (absent(value.era) || Number.isInteger(value.era))
  && (absent(value.calendar) || typeof value.calendar === 'string')
  && (absent(value.isLeapMonth) || typeof value.isLeapMonth === 'boolean');

const LISTS: Record<string, (item: unknown) => boolean> = {
  phones: (item) => hasTexts(item, ['label', 'value']),
  emails: (item) => hasTexts(item, ['label', 'value']),
  urls: (item) => hasTexts(item, ['label', 'value']),
  relations: (item) => hasTexts(item, ['label', 'value']),
  addresses: (item) => hasTexts(item, ['label', 'street', 'subLocality', 'city', 'subAdministrativeArea', 'state',
    'postalCode', 'country', 'countryCode']),
  dates: (item) => isObject(item) && typeof item.label === 'string' && isDay(item.day),
  socialProfiles: (item) => hasTexts(item, ['label', 'service', 'username', 'userID', 'url']),
  messaging: (item) => hasTexts(item, ['label', 'service', 'username', 'userID', 'url']),
  groups: (item) => typeof item === 'string',
};

/** The content to store for a contact's file. */
export function contactFile(file: Uint8Array): Uint8Array<ArrayBuffer> {
  if (file.length > MAX_BYTES) throw new Error('This file is too large for a contact.');
  let contact: unknown;
  try {
    contact = JSON.parse(text(file));
  } catch {
    throw new Error('This is not a contact file: it is not valid JSON.');
  }
  if (!isObject(contact)) throw new Error('This is not a contact file.');
  const wrong = [
    ...(typeof contact.isOrganization === 'boolean' ? [] : ['isOrganization']),
    ...TEXTS.filter((name) => typeof contact[name] !== 'string'),
    ...Object.entries(LISTS)
      .filter(([name, fits]) => !(Array.isArray(contact[name]) && (contact[name] as unknown[]).every(fits)))
      .map(([name]) => name),
    ...['birthday', 'otherBirthday'].filter((name) => !absent(contact[name]) && !isDay(contact[name])),
    ...(absent(contact.photo) || (typeof contact.photo === 'string' && /^[A-Za-z0-9+/]*={0,2}$/.test(contact.photo))
      ? [] : ['photo']),
  ];
  if (wrong.length) {
    throw new Error(`This is not a contact file the phone can read. Check: ${wrong.join(', ')}.`);
  }
  return utf8(JSON.stringify(contact));
}
