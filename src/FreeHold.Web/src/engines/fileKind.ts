// What sort of file one is, for the icon of those that have no picture. Told from its name and type alone.

export type FileKind =
  | 'image' | 'video' | 'audio' | 'pdf' | 'word' | 'sheet' | 'slides' | 'archive' | 'code' | 'text' | 'other';

const ENDINGS: Partial<Record<FileKind, string>> = {
  image: 'jpg jpeg png gif webp heic heif avif tif tiff dng bmp svg raw cr2 cr3 nef arw psd',
  video: 'mov mp4 m4v webm mkv avi wmv mpg mpeg 3gp',
  audio: 'mp3 m4a wav aac flac ogg oga opus wma aiff mid midi',
  pdf: 'pdf',
  word: 'doc docx docm dot dotx odt rtf pages wpd',
  sheet: 'xls xlsx xlsm xlsb ods csv tsv numbers',
  slides: 'ppt pptx pptm pps ppsx odp key',
  archive: 'zip 7z rar tar gz tgz bz2 xz zst iso jar',
  code: 'js mjs cjs ts tsx jsx json html htm css scss xml yaml yml toml ini sh bash ps1 bat py rb php java kt swift c h cc cpp hpp cs go rs sql svelte vue',
  text: 'txt md markdown log text',
};

const BY_ENDING = new Map(Object.entries(ENDINGS).flatMap(([kind, list]) =>
  list.split(' ').map((ending): [string, FileKind] => [ending, kind as FileKind])));

// For a name that says nothing. The first that fits is taken.
const BY_TYPE: [RegExp, FileKind][] = [
  [/^image\//, 'image'],
  [/^video\//, 'video'],
  [/^audio\//, 'audio'],
  [/^application\/pdf$/, 'pdf'],
  [/wordprocessing|msword|opendocument\.text|\/rtf$/, 'word'],
  [/spreadsheet|ms-excel|\/csv$/, 'sheet'],
  [/presentation|ms-powerpoint/, 'slides'],
  [/zip|compressed|x-tar/, 'archive'],
  [/json|xml|javascript|^text\/(html|css|x-)/, 'code'],
  [/^text\//, 'text'],
];

export function kindOf(name: string, contentType: string): FileKind {
  const dot = name.lastIndexOf('.');
  const known = dot < 0 ? undefined : BY_ENDING.get(name.slice(dot + 1).toLowerCase());
  return known ?? BY_TYPE.find(([type]) => type.test(contentType))?.[1] ?? 'other';
}
