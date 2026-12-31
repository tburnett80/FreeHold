import type { Account, ChangePage, FilePage, RecordKind, RecordPage, StoredThumbnail } from '../models.ts';
import type { SignInAccessor } from './signIn.ts';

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
}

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

  private async call(
    method: string, path: string, headers: Record<string, string> = {}, signal?: AbortSignal,
  ): Promise<Response> {
    const send = (token: string) => this.fetch(`/api/v1/${path}`, {
      method, signal, headers: { ...headers, Authorization: `Bearer ${token}` },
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

