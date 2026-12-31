// What the app can show a file as, with the browser's own tools. Told from its name and type alone.
//
// Anything that could run script, such as HTML or SVG, is only ever shown as text: the page it would run in holds the
// user's key.
import { kindOf } from './fileKind.ts';

export type View = 'picture' | 'video' | 'audio' | 'pdf' | 'text';

/** The most of a text file that is shown. */
export const TEXT_BYTES = 1024 * 1024;

const AUDIO: Record<string, string> = {
  mp3: 'audio/mpeg', m4a: 'audio/mp4', wav: 'audio/wav', aac: 'audio/aac', flac: 'audio/flac', ogg: 'audio/ogg',
  oga: 'audio/ogg', opus: 'audio/ogg',
};

const ending = (name: string): string => name.slice(name.lastIndexOf('.') + 1).toLowerCase();

/** Null for a file that can only be downloaded. */
export function viewOf({ name, contentType }: { name: string; contentType: string }): View | null {
  if (ending(name) === 'svg' || contentType.startsWith('image/svg')) return 'text';
  if (contentType.startsWith('image/')) return 'picture';
  if (contentType.startsWith('video/')) return 'video';
  const kind = kindOf(name, contentType);
  if (kind === 'audio') return 'audio';
  if (kind === 'pdf') return 'pdf';
  if (kind === 'code' || kind === 'text' || ['csv', 'tsv'].includes(ending(name))) return 'text';
  return contentType.startsWith('text/') && !contentType.endsWith('/rtf') ? 'text' : null;
}

/** The type an audio file is played as. It is always an audio one, whatever the file was said to be. */
export function audioType({ name, contentType }: { name: string; contentType: string }): string {
  if (contentType.startsWith('audio/')) return contentType;
  return AUDIO[ending(name)] ?? 'audio/mpeg';
}

/** The text of a file's first bytes, or null when they are not text. "cut" says the file goes on after them. */
export function asText(bytes: Uint8Array, cut: boolean): string | null {
  const encoding = bytes[0] === 0xff && bytes[1] === 0xfe ? 'utf-16le'
    : bytes[0] === 0xfe && bytes[1] === 0xff ? 'utf-16be' : 'utf-8';
  // "stream" leaves out a character that the cut fell in the middle of.
  const text = new TextDecoder(encoding).decode(bytes, { stream: cut });
  return text.includes('\0') ? null : text;
}
