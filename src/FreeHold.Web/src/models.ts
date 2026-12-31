/** A stored file as the server lists it. For an encrypted one, name, type, date and folder are null. */
export interface ServerFile {
  id: string;
  name: string | null;
  contentType: string | null;
  sizeBytes: number;
  sha256: string;
  uploadedAt: string;
  takenAt: string | null;
  groupId: string | null;
  deletedAt: string | null;
  eraseAt: string | null;
  hasThumbnail: boolean;
  folder: string | null;
  contentTag: string | null;
  editOf: string | null;
  key: string | null;
  info: string | null;
}

export type ServerChange = ServerFile | { id: string; erased: true };

export interface FilePage {
  files: ServerFile[];
  /** Pass as "after" for the next page. Null on the last one. */
  next: string | null;
}

/** A folder the user made, which stays while empty. */
export interface ServerFolder {
  id: string;
  path: string | null;
  key: string | null;
  info: string | null;
}

/** What is in one place: the folders in it, as whole paths, and the files directly in it. */
export interface Listing {
  folders: string[];
  files: LibraryFile[];
  /** Set while an encrypted account's list is still being read for the first time, so there may be more. */
  reading?: { done: number; total: number };
}

export interface ChangePage {
  list: string;
  files: ServerChange[];
  next: number;
  more: boolean;
  liveCount: number;
}

/** A file with what only the user's key can tell filled in. */
export interface LibraryFile {
  id: string;
  name: string;
  contentType: string;
  /** Of the stored bytes. */
  storedBytes: number;
  storedSha256: string;
  /** Of the original. The same as the stored ones when the file is not encrypted. */
  sizeBytes: number;
  sha256: string;
  takenAt: string | null;
  /** Such as "2026-12", where the photo was taken. Empty when that is not known. */
  month: string;
  folder: string;
  groupId: string | null;
  editOf: string | null;
  uploadedAt: string;
  deletedAt: string | null;
  eraseAt: string | null;
  hasThumbnail: boolean;
  contentTag: string | null;
  /** The public key it is encrypted to, or null. */
  key: string | null;
  /** Encrypted, and it cannot be opened with the key held. It can still be deleted. */
  unreadable: boolean;
}

export interface Account {
  status: 'approved' | 'pending' | 'declined' | 'removed';
  /** Named in the server's settings. The server checks every admin call; this only says what to show. */
  isAdmin: boolean;
  usedBytes: number;
  limitBytes: number | null;
  deletedRetentionDays: number;
  publicKey: string | null;
  encryption?: { state: string; previousKey: string | null } | null;
}

export type RecordKind = 'contacts' | 'events';

export interface ServerRecord {
  id: string;
  version: number;
  editedAt: string;
  contentEditedAt: string;
  content: string | null;
  deletedAt: string | null;
  key: string | null;
  code: string | null;
  deleteCode: string | null;
  contentSha256: string | null;
  contentMissing: boolean;
}

export interface RecordPage {
  list: string;
  records: ServerRecord[];
  next: number;
  more: boolean;
}

/** A thumbnail as the server keeps it. */
export interface StoredThumbnail {
  content: Uint8Array;
  key: string | null;
  code: string | null;
}

/** Something whose bytes can be read from any position, such as a file to play or to save. */
export interface ByteSource {
  name: string;
  contentType: string;
  size: number;
  /** The bytes from start to end, end included. Without a range, the whole file, checked. */
  read(range?: { start: number; end: number }): ReadableStream<Uint8Array>;
}

/** What an admin sets: null for the default, -1 for no limit. */
export interface Limits {
  storageLimitBytes: number | null;
  fileLimitBytes: number | null;
}

export interface AdminUser extends Limits {
  id: string;
  name: string | null;
  email: string | null;
  status: 'approved' | 'pending' | 'declined' | 'removed';
  isAdmin: boolean;
  encrypted: boolean;
  files: number;
  usedBytes: number;
  eraseAt: string | null;
}

export interface ServerOverview extends Limits {
  version: string;
  diskTotalBytes: number;
  diskFreeBytes: number;
  diskFull: boolean;
  files: number;
  usedBytes: number;
  users: number;
  pendingUsers: number;
  usersAtLimit: number;
  /** What an admin has set for everyone, which may differ from what is in effect. */
  setLimits: Limits;
  removedRetentionDays: number;
}

export type AdminAction = 'approve' | 'decline' | 'remove';
