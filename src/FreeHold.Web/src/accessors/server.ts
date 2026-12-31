import type {
  Account, AdminAction, AdminUser, ChangePage, FilePage, Limits, RecordKind, RecordPage, ServerFile, ServerFolder,
  ServerOverview, ServerRecord, StoredThumbnail,
} from '../models.ts';
import type { SignInAccessor } from './signIn.ts';
import { base64 } from '../engines/bytes.ts';

export class ServerError extends Error {
  readonly status: number;
  readonly code: string;

  constructor(status: number, code: string, message: string) {
    super(message);
    this.status = status;
    this.code = code;
  }
}

export class SignedOutError extends Error {
  constructor() {
    super('Your sign-in ran out. Sign in again.');
  }
}

/** What is said about a file with each piece of it. An encrypted one has no name, type, date or folder here. */
export interface UploadDetails {
  /** Of the whole file as it is sent. */
  sizeBytes: number;
  sha256: Uint8Array;
  groupId: string | null;
  plain: { name: string; contentType: string; folder: string; takenAt: string | null } | null;
  sealed: { key: string; info: Uint8Array; contentTag: string } | null;
}

export interface RecordChange {
  content: Uint8Array;
  editedAt: string;
  key?: string;
  code?: string;
  contentSha256?: string;
}

export interface ServerAccessor {
  account(): Promise<Account>;
  changes(list: string | null, after: number): Promise<ChangePage>;
  /** Every folder that holds a file, and those above them. Encrypted files are in none. */
  folders(): Promise<string[]>;
  /** The files directly in a folder. */
  list(folder: string, after: string | null): Promise<FilePage>;
  /** The files in Recently deleted. */
  deleted(after: string | null): Promise<FilePage>;
  /** A file as it is stored, or the part from start to end, end included. */
  download(id: string, range?: { start: number; end: number }, signal?: AbortSignal): Promise<Response>;
  thumbnail(id: string): Promise<StoredThumbnail | null>;
  remove(id: string): Promise<void>;
  restore(id: string): Promise<void>;
  erase(id: string): Promise<void>;
  emptyBin(): Promise<void>;
  records(kind: RecordKind, list: string | null, after: number, limit: number): Promise<RecordPage>;
  /** How many bytes of a file the server has. */
  uploadOffset(id: string): Promise<number>;
  /** Sends the bytes from "offset". Gives the offset to go on from, or null once the file is stored. */
  upload(id: string, offset: number, piece: Blob, details: UploadDetails, signal?: AbortSignal): Promise<number | null>;
  putThumbnail(
    id: string, content: Uint8Array, sha256: Uint8Array, signed: { key: string; code: string } | null,
  ): Promise<void>;
  setDetails(id: string, change: { name?: string; folder?: string; key?: string; info?: string }): Promise<ServerFile>;
  storedFolders(): Promise<ServerFolder[]>;
  saveFolder(id: string, folder: { path?: string; key?: string; info?: string }): Promise<void>;
  deleteFolder(id: string): Promise<void>;
  putRecord(kind: RecordKind, id: string, change: RecordChange): Promise<ServerRecord>;
  /** The admin calls. The server refuses them to anyone else. */
  overview(): Promise<ServerOverview>;
  users(): Promise<AdminUser[]>;
  setUser(id: string, action: AdminAction): Promise<void>;
  /** Of one user, or without an id those of everyone who has none of their own. */
  setLimits(id: string | null, limits: Limits): Promise<void>;
}

const digest = (sha256: Uint8Array): string => `sha-256=:${base64(sha256)}:`;

/** A file name as RFC 8187 writes it: encodeURIComponent leaves four characters the server refuses. */
const headerName = (name: string) => encodeURIComponent(name)
  .replace(/['()*]/g, (each) => `%${each.charCodeAt(0).toString(16).toUpperCase()}`);

export class HttpServerAccessor implements ServerAccessor {
  private readonly signIn: SignInAccessor;
  private readonly fetch: typeof fetch;

  constructor(signIn: SignInAccessor, fetcher: typeof fetch) {
    this.signIn = signIn;
    this.fetch = fetcher;
  }

  async account(): Promise<Account> {
    return (await this.call('GET', 'account')).json() as Promise<Account>;
  }

  async changes(list: string | null, after: number): Promise<ChangePage> {
    const query = new URLSearchParams({ after: String(after), ...(list ? { list } : {}) });
    return (await this.call('GET', `files/changes?${query}`)).json() as Promise<ChangePage>;
  }

  async folders(): Promise<string[]> {
    return ((await (await this.call('GET', 'files/folders')).json()) as { folders: string[] }).folders;
  }

  async list(folder: string, after: string | null): Promise<FilePage> {
    const query = new URLSearchParams({ folder, limit: '500', ...(after ? { after } : {}) });
    return (await this.call('GET', `files?${query}`)).json() as Promise<FilePage>;
  }

  async deleted(after: string | null): Promise<FilePage> {
    const query = new URLSearchParams({ limit: '500', ...(after ? { after } : {}) });
    return (await this.call('GET', `files/deleted?${query}`)).json() as Promise<FilePage>;
  }

  async download(id: string, range?: { start: number; end: number }, signal?: AbortSignal): Promise<Response> {
    const headers: Record<string, string> = range ? { Range: `bytes=${range.start}-${range.end}` } : {};
    const response = await this.call('GET', `files/${id}`, headers, signal);
    if (range && response.status !== 206) {
      void response.body?.cancel();
      throw new ServerError(response.status, 'no_ranges', 'This server cannot send part of a file. Update it.');
    }
    return response;
  }

  async thumbnail(id: string): Promise<StoredThumbnail | null> {
    try {
      const response = await this.call('GET', `files/${id}/thumbnail`);
      return {
        content: new Uint8Array(await response.arrayBuffer()),
        key: response.headers.get('FreeHold-Key'),
        code: response.headers.get('FreeHold-Code'),
      };
    } catch (error) {
      if (error instanceof ServerError && error.status === 404) return null;
      throw error;
    }
  }

  async remove(id: string): Promise<void> {
    await this.call('DELETE', `files/${id}`);
  }

  async restore(id: string): Promise<void> {
    await this.call('POST', `files/${id}/restore`);
  }

  async erase(id: string): Promise<void> {
    await this.call('DELETE', `files/deleted/${id}`);
  }

  async emptyBin(): Promise<void> {
    await this.call('DELETE', 'files/deleted');
  }

  async records(kind: RecordKind, list: string | null, after: number, limit: number): Promise<RecordPage> {
    const query = new URLSearchParams({ after: String(after), limit: String(limit), ...(list ? { list } : {}) });
    return (await this.call('GET', `sync/${kind}?${query}`)).json() as Promise<RecordPage>;
  }

  async uploadOffset(id: string): Promise<number> {
    const response = await this.call('HEAD', `files/${id}/upload`);
    return Number(response.headers.get('Upload-Offset') ?? 0);
  }

  async upload(
    id: string, offset: number, piece: Blob, details: UploadDetails, signal?: AbortSignal,
  ): Promise<number | null> {
    const headers: Record<string, string> = {
      'Content-Type': details.plain?.contentType ?? 'application/octet-stream',
      'Content-Digest': digest(details.sha256),
      'Upload-Offset': String(offset),
      'Upload-Length': String(details.sizeBytes),
    };
    if (details.groupId) headers['FreeHold-Group'] = details.groupId;
    if (details.plain) {
      const { name, folder, takenAt } = details.plain;
      headers['Content-Disposition'] = `attachment; filename*=UTF-8''${headerName(name)}`;
      headers['FreeHold-Folder'] = encodeURIComponent(folder || '/').replace(/%2F/g, '/');
      if (takenAt) headers['FreeHold-Taken-At'] = takenAt;
    }
    if (details.sealed) {
      headers['FreeHold-Key'] = details.sealed.key;
      headers['FreeHold-Info'] = base64(details.sealed.info);
      headers['FreeHold-Content-Tag'] = details.sealed.contentTag;
    }
    const response = await this.call('PUT', `files/${id}`, headers, signal, piece);
    if (response.status === 204) return Number(response.headers.get('Upload-Offset'));
    void response.body?.cancel();
    return null;
  }

  async putThumbnail(
    id: string, content: Uint8Array, sha256: Uint8Array, signed: { key: string; code: string } | null,
  ): Promise<void> {
    const headers: Record<string, string> = {
      'Content-Type': signed ? 'application/octet-stream' : 'image/jpeg',
      'Content-Digest': digest(sha256),
      ...(signed ? { 'FreeHold-Key': signed.key, 'FreeHold-Code': signed.code } : {}),
    };
    await this.call('PUT', `files/${id}/thumbnail`, headers, undefined, new Blob([new Uint8Array(content)]));
  }

  async setDetails(
    id: string, change: { name?: string; folder?: string; key?: string; info?: string },
  ): Promise<ServerFile> {
    return (await this.json('PUT', `files/${id}/details`, change)).json() as Promise<ServerFile>;
  }

  async storedFolders(): Promise<ServerFolder[]> {
    return ((await (await this.call('GET', 'folders')).json()) as { folders: ServerFolder[] }).folders;
  }

  async saveFolder(id: string, folder: { path?: string; key?: string; info?: string }): Promise<void> {
    await this.json('PUT', `folders/${id}`, folder);
  }

  async deleteFolder(id: string): Promise<void> {
    await this.call('DELETE', `folders/${id}`);
  }

  async putRecord(kind: RecordKind, id: string, change: RecordChange): Promise<ServerRecord> {
    const body = { ...change, content: base64(change.content) };
    return (await this.json('PUT', `sync/${kind}/${id}`, body)).json() as Promise<ServerRecord>;
  }

  async overview(): Promise<ServerOverview> {
    return (await this.call('GET', 'admin/overview')).json() as Promise<ServerOverview>;
  }

  async users(): Promise<AdminUser[]> {
    return (await this.call('GET', 'admin/users')).json() as Promise<AdminUser[]>;
  }

  async setUser(id: string, action: AdminAction): Promise<void> {
    await this.call('POST', `admin/users/${id}/${action}`);
  }

  async setLimits(id: string | null, limits: Limits): Promise<void> {
    await this.json('PUT', id === null ? 'admin/limits' : `admin/users/${id}/limits`, limits);
  }

  private json(method: string, path: string, body: object): Promise<Response> {
    return this.call(method, path, { 'Content-Type': 'application/json' }, undefined, JSON.stringify(body));
  }

  private async call(
    method: string, path: string, headers: Record<string, string> = {}, signal?: AbortSignal, body?: BodyInit,
  ): Promise<Response> {
    const send = (token: string) => this.fetch(`/api/v1/${path}`, {
      method, signal, body, headers: { ...headers, Authorization: `Bearer ${token}` },
    });
    let token = await this.signIn.token();
    if (!token) throw new SignedOutError();
    let response = await send(token);
    if (response.status === 401) {
      token = await this.signIn.token(token);
      if (!token) throw new SignedOutError();
      response = await send(token);
      if (response.status === 401) throw new SignedOutError();
    }
    if (!response.ok) {
      const problem = (await response.json().catch(() => ({}))) as { code?: string; detail?: string };
      throw new ServerError(
        response.status, problem.code ?? '', problem.detail ?? `The server answered ${response.status}.`);
    }
    return response;
  }
}

