import { afterEach, describe, expect, it, vi } from 'vitest';
import { ReloadKeyStoreAccessor } from '../src/accessors/keyStore.ts';
import { BlobOutputAccessor, gather, serve, StreamingOutputAccessor } from '../src/accessors/output.ts';
import { BrowserPictureAccessor } from '../src/accessors/pictures.ts';
import { BrowserPreferencesAccessor } from '../src/accessors/preferences.ts';
import { HttpServerAccessor, ServerError, SignedOutError } from '../src/accessors/server.ts';
import { OidcSignInAccessor, type SignInAccessor } from '../src/accessors/signIn.ts';
import { text, utf8 } from '../src/engines/bytes.ts';
import { MemoryStorage, streamOf } from './helpers.ts';

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('key store', () => {
  const identity = { secret: 'made-up', publicKey: 'age1made-up' };

  function unloaded(at: number) {
    const store = new MemoryStorage();
    const events = new EventTarget();
    const keys = new ReloadKeyStoreAccessor(store, events, false, () => at);
    keys.set(identity);
    expect(store.length).toBe(0);
    events.dispatchEvent(new Event('pagehide'));
    return store;
  }

  it('Reload_SoonAfter_KeepsTheKeyAndClearsStorage', () => {
    const store = unloaded(1000);

    const keys = new ReloadKeyStoreAccessor(store, new EventTarget(), true, () => 2000);

    expect(keys.get()).toEqual(identity);
    expect(store.length).toBe(0);
  });

  it.each([[false, 2000], [true, 60_000]])('Load_Reload%sAt%i_DropsTheKey', (reload, at) => {
    const store = unloaded(1000);

    expect(new ReloadKeyStoreAccessor(store, new EventTarget(), reload, () => at).get()).toBeNull();
    expect(store.length).toBe(0);
  });

  it('PageShownAgain_RemovesTheStoredKey', () => {
    const store = new MemoryStorage();
    const events = new EventTarget();
    const keys = new ReloadKeyStoreAccessor(store, events, false, () => 0);
    events.dispatchEvent(new Event('pagehide'));
    expect(store.length).toBe(0);
    keys.set(identity);
    events.dispatchEvent(new Event('pagehide'));

    events.dispatchEvent(new Event('pageshow'));

    expect(store.length).toBe(0);
  });
});

describe('preferences', () => {
  it('Theme_IsRemembered', () => {
    const root = { dataset: {} as Record<string, string> };
    const preferences = new BrowserPreferencesAccessor(new MemoryStorage(), root as unknown as HTMLElement);
    expect(preferences.theme()).toEqual('system');

    preferences.setTheme('dark');

    expect([preferences.theme(), root.dataset.theme]).toEqual(['dark', 'dark']);
    preferences.setTheme('system');
    expect([preferences.theme(), root.dataset.theme]).toEqual(['system', undefined]);
  });
});

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status });

describe('sign-in', () => {
  const provider = {
    authorization_endpoint: 'https://id.test/auth', token_endpoint: 'https://id.test/token',
    end_session_endpoint: 'https://id.test/out',
  };

  function make(tokens: () => Response, found: object = provider) {
    const store = new MemoryStorage();
    const page = { origin: 'https://files.test', search: '', hash: '', assign: vi.fn(), reload: vi.fn() };
    const fetcher = vi.fn(async (url: string, _init?: RequestInit) => {
      if (url === '/api/v1/web/sign-in') return json({ authority: 'https://id.test/', clientId: 'web' });
      if (url.endsWith('openid-configuration')) return json(found);
      return tokens();
    });
    vi.stubGlobal('history', { replaceState: vi.fn() });
    const signIn = new OidcSignInAccessor(store, page as unknown as Location, fetcher as unknown as typeof fetch);
    const state = () => new URL(page.assign.mock.calls[0][0]).searchParams.get('state');
    return { signIn, store, page, fetcher, state };
  }

  it('signInThenFinish_GoodAnswer_HoldsTheTokens', async () => {
    const { signIn, store, page, fetcher, state } = make(
      () => json({ access_token: 'a', refresh_token: 'r', id_token: 'i' }));
    await signIn.signIn();
    const sent = new URL(page.assign.mock.calls[0][0]);
    expect(sent.searchParams.get('redirect_uri')).toBe('https://files.test/app/');
    expect(sent.searchParams.get('code_challenge_method')).toBe('S256');

    page.search = `?code=c&state=${state()}`;
    await signIn.finish();

    expect(signIn.signedIn()).toBe(true);
    expect(await signIn.token()).toBe('a');
    expect(store.getItem('web-verifier')).toBeNull();
    expect(String(fetcher.mock.calls.at(-1)![1]!.body)).toContain('grant_type=authorization_code');
  });

  it('finish_NoAnswer_DoesNothing', async () => {
    const { signIn, fetcher } = make(() => json({}));

    await signIn.finish();

    expect(fetcher).not.toHaveBeenCalled();
  });

  it.each(['?error=denied', '?code=c&state=wrong'])('finish_%s_Fails', async (search) => {
    const { signIn, page } = make(() => json({}));
    await signIn.signIn();
    page.search = search;

    await expect(signIn.finish()).rejects.toThrow('did not finish');
  });

  it('finish_ProviderRefusesTheCode_Fails', async () => {
    const { signIn, page, state } = make(() => json({}, 400));
    await signIn.signIn();
    page.search = `?code=c&state=${state()}`;

    await expect(signIn.finish()).rejects.toThrow('did not give a token');
  });

  it('token_Stale_RenewsOnceForAll', async () => {
    const { signIn, store, fetcher } = make(() => json({ access_token: 'new' }));
    store.setItem('web-access', 'old');
    store.setItem('web-refresh', 'r');

    const both = await Promise.all([signIn.token('old'), signIn.token('old')]);

    expect(both).toEqual(['new', 'new']);
    expect(fetcher.mock.calls.filter((call) => call[0] === provider.token_endpoint)).toHaveLength(1);
    expect(await signIn.token('older')).toBe('new');
  });

  it('token_CannotRenew_SignsOut', async () => {
    const { signIn, store } = make(() => json({}));
    store.setItem('web-access', 'old');

    expect(await signIn.token('old')).toBeNull();
    expect(signIn.signedIn()).toBe(false);
  });

  it('signOut_WithIdToken_GoesToTheProvider', async () => {
    const { signIn, store, page } = make(() => json({}));
    store.setItem('web-access', 'a');
    store.setItem('web-id', 'i');

    await signIn.signOut();

    expect(signIn.signedIn()).toBe(false);
    expect(page.assign.mock.calls[0][0]).toContain('id_token_hint=i');
  });

  it('signOut_NoEndSession_Reloads', async () => {
    const { signIn, page } = make(() => json({}), {});

    await signIn.signOut();

    expect(page.reload).toHaveBeenCalled();
  });

  it('signIn_ServerUnreachable_AsksAgainNextTime', async () => {
    const fetcher = vi.fn().mockRejectedValue(new Error('offline'));
    const page = { origin: 'https://files.test' } as Location;
    const signIn = new OidcSignInAccessor(new MemoryStorage(), page, fetcher);

    await expect(signIn.signIn()).rejects.toThrow('offline');
    await expect(signIn.signIn()).rejects.toThrow('offline');

    expect(fetcher).toHaveBeenCalledTimes(2);
  });
});

describe('server', () => {
  function make(answer: () => Response, tokens: (string | null)[] = ['t']) {
    const fetcher = vi.fn(async (_url: string, _init: RequestInit) => answer());
    let asked = 0;
    const signIn = { token: async () => tokens[Math.min(asked++, tokens.length - 1)] } as unknown as SignInAccessor;
    return { server: new HttpServerAccessor(signIn, fetcher as unknown as typeof fetch), fetcher };
  }

  it('Calls_GoToTheirAddressesWithTheToken', async () => {
    const { server, fetcher } = make(() => json({ ok: true }));

    await server.account();
    await server.changes(null, 0);
    await server.changes('L', 4);
    await server.download('f');
    await server.remove('f');
    await server.restore('f');
    await server.erase('f');
    await server.emptyBin();
    await server.records('events', null, 0, 1);
    await server.records('contacts', 'L', 2, 500);
    await server.list('Family/Scans', null);
    await server.list('2026/12', 'f');
    await server.deleted(null);
    await server.deleted('f');

    expect(fetcher.mock.calls.map((call) => `${call[1].method} ${call[0].replace('/api/v1/', '')}`)).toEqual([
      'GET account', 'GET files/changes?after=0', 'GET files/changes?after=4&list=L', 'GET files/f', 'DELETE files/f',
      'POST files/f/restore', 'DELETE files/deleted/f', 'DELETE files/deleted', 'GET sync/events?after=0&limit=1',
      'GET sync/contacts?after=2&limit=500&list=L', 'GET files?folder=Family%2FScans&limit=500',
      'GET files?folder=2026%2F12&limit=500&after=f', 'GET files/deleted?limit=500',
      'GET files/deleted?limit=500&after=f',
    ]);
    expect(fetcher.mock.calls[0][1].headers).toEqual({ Authorization: 'Bearer t' });
  });

  it('folders_Listed', async () => {
    const { server } = make(() => json({ folders: ['2026'] }));

    expect(await server.folders()).toEqual(['2026']);
  });

  it('download_Range_NeedsAPartialAnswer', async () => {
    const good = make(() => new Response('ab', { status: 206 }));
    await good.server.download('f', { start: 0, end: 1 });
    expect(good.fetcher.mock.calls[0][1].headers).toMatchObject({ Range: 'bytes=0-1' });

    const whole = make(() => new Response('abcd'));

    await expect(whole.server.download('f', { start: 0, end: 1 })).rejects.toThrow('part of a file');
  });

  it('thumbnail_Found_ComesWithItsCode_AndNoneIsNull', async () => {
    const found = make(() => new Response('x', { headers: { 'FreeHold-Key': 'k', 'FreeHold-Code': 'c' } }));

    expect(await found.server.thumbnail('f')).toEqual({ content: utf8('x'), key: 'k', code: 'c' });
    expect(await make(() => json({}, 404)).server.thumbnail('f')).toBeNull();
    await expect(make(() => json({}, 500)).server.thumbnail('f')).rejects.toThrow(ServerError);
  });

  it('Refusal_CarriesTheCodeAndDetail', async () => {
    const { server } = make(() => json({ code: 'no_room', detail: 'Full.' }, 507));

    await expect(server.account()).rejects.toMatchObject({ status: 507, code: 'no_room', message: 'Full.' });
    await expect(make(() => new Response('oops', { status: 502 })).server.account()).rejects.toThrow('502');
  });

  it('Unauthorized_RenewsTheTokenOnce', async () => {
    let calls = 0;
    const { server, fetcher } = make(() => (calls++ ? json({ usedBytes: 1 }) : json({}, 401)), ['old', 'new']);

    expect(await server.account()).toEqual({ usedBytes: 1 });
    expect(fetcher.mock.calls[1][1].headers).toEqual({ Authorization: 'Bearer new' });
  });

  it.each([{ tokens: [null] }, { tokens: ['old', null] }, { tokens: ['old', 'new'] }])(
    'Unauthorized_$tokens_IsSignedOut', async ({ tokens }) => {
      const { server } = make(() => json({}, 401), tokens);

      await expect(server.account()).rejects.toThrow(SignedOutError);
    });
});

function fakePage() {
  const link = { href: '', download: '', click: vi.fn() };
  const frame = { hidden: false, src: '', remove: vi.fn() };
  const page = { createElement: (name: string) => (name === 'a' ? link : frame), body: { append: vi.fn() } };
  return { page: page as unknown as Document, link, frame };
}

describe('gathered output', () => {
  it('gather_LargeStream_KeepsEveryByte', async () => {
    const piece = new Uint8Array(5 * 1024 * 1024).fill(1);

    const blob = await gather(streamOf(piece, piece, piece), 'video/mp4');

    expect([blob.size, blob.type]).toEqual([3 * piece.length, 'video/mp4']);
  });

  it('saveAndOpen_UseAnAddressThatIsFreedLater', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout'] });
    const revoke = vi.spyOn(URL, 'revokeObjectURL');
    const { page, link } = fakePage();
    const output = new BlobOutputAccessor(page);

    await output.save('a.txt', 'text/plain', 1, () => streamOf(utf8('a')));
    const opened = await output.open({ name: 'v', contentType: 'video/mp4', size: 1, read: () => streamOf(utf8('v')) });

    expect([link.download, link.click.mock.calls.length, output.streams]).toEqual(['a.txt', 1, false]);
    opened.close();
    vi.advanceTimersByTime(60_000);
    expect(revoke).toHaveBeenCalledTimes(2);
    revoke.mockRestore();
  });
});

interface Answer {
  chunk?: Uint8Array;
  done?: boolean;
  error?: string;
}

/** Asks a port for one piece and waits for the answer. */
function pull(port: MessagePort): Promise<Answer> {
  return new Promise((resolve) => {
    port.onmessage = ({ data }) => resolve(data as Answer);
    port.postMessage('pull');
  });
}

const broken = () => new ReadableStream<Uint8Array>({ start: (c) => c.error(new Error('broken')) });

describe('streamed output', () => {
  const job = (read: () => ReadableStream<Uint8Array>, done = vi.fn()) =>
    ({ name: 'a', contentType: 'text/plain', size: 1, attachment: true, read, done });

  it('serve_HandsOutPiecesAndSaysWhenDone', async () => {
    const channel = new MessageChannel();
    const one = job(() => streamOf(utf8('hi')));
    serve(one, channel.port2);

    expect(text((await pull(channel.port1)).chunk!)).toBe('hi');
    expect(await pull(channel.port1)).toEqual({ done: true });
    expect(one.done).toHaveBeenCalledWith();
    channel.port1.close();
  });

  it('serve_ReadFails_SaysSo', async () => {
    const channel = new MessageChannel();
    const one = job(broken);
    serve(one, channel.port2);

    expect((await pull(channel.port1)).error).toContain('broken');
    expect(one.done).toHaveBeenCalled();
    channel.port1.close();
  });

  it('serve_Cancel_StopsReading', async () => {
    const channel = new MessageChannel();
    const cancel = vi.fn();
    let told!: (error: Error) => void;
    const finished = new Promise<Error>((resolve) => (told = resolve));
    serve(job(() => new ReadableStream({ cancel }), vi.fn(told)), channel.port2);

    channel.port1.postMessage('cancel');

    expect((await finished).message).toContain('cancelled');
    expect(cancel).toHaveBeenCalled();
    channel.port1.close();
  });

  function make() {
    const sent: { type: string; id: string; [more: string]: unknown }[] = [];
    let listener!: (event: unknown) => void;
    const active = {
      postMessage: (message: (typeof sent)[number], ports: MessagePort[]) => {
        sent.push(message);
        ports[0].postMessage('ok');
      },
    };
    const workers = {
      ready: Promise.resolve({ active }),
      addEventListener: (_: string, heard: (event: unknown) => void) => (listener = heard),
      startMessages: () => {},
    };
    const { page, frame } = fakePage();
    const output = new StreamingOutputAccessor(workers as unknown as ServiceWorkerContainer, page);
    const ask = (id: string, range?: object) => {
      const channel = new MessageChannel();
      listener({ data: { type: 'open', id, range }, ports: [channel.port2] });
      return channel.port1;
    };
    return { output, sent, frame, ask, hear: (event: unknown) => listener(event) };
  }

  it('open_PlayerAsksForAPart_ReadsThatPart', async () => {
    const { output, sent, ask } = make();
    const read = vi.fn((_range?: object) => streamOf(utf8('v')));
    const opened = await output.open({ name: 'a b.mp4', contentType: 'video/mp4', size: 10, read });

    const port = ask(sent[0].id, { start: 2, end: 3 });
    await pull(port);
    const whole = ask(sent[0].id);
    await pull(whole);
    opened.close();

    expect(opened.url).toBe(`/app/stream/${sent[0].id}/a%20b.mp4`);
    expect(read.mock.calls).toEqual([[{ start: 2, end: 3 }], [{ start: 0, end: 9 }]]);
    await vi.waitFor(() => expect(sent.at(-1)).toMatchObject({ type: 'forget' }));
    const late = ask(sent[0].id);
    expect((await pull(late)).error).toBe('gone');
    for (const each of [port, whole, late]) each.close();
  });

  it('save_FinishesWhenTheDownloadHasReadItAll', async () => {
    const { output, sent, frame, ask, hear } = make();
    hear({ data: { type: 'other' }, ports: [] });
    const saved = output.save('a.zip', 'application/zip', null, () => streamOf(utf8('z')));
    await vi.waitFor(() => expect(frame.src).toContain('/app/stream/'));

    const port = ask(sent[0].id);
    await pull(port);
    await pull(port);

    await expect(saved).resolves.toBeUndefined();
    expect(sent[0]).toMatchObject({ type: 'job', attachment: true, size: null });
    port.close();
  });

  it('save_ReadFails_Rejects', async () => {
    const { output, sent, frame, ask } = make();
    const failed = expect(output.save('a', 'x/y', 1, broken)).rejects.toThrow('broken');
    await vi.waitFor(() => expect(frame.src).not.toBe(''));

    const port = ask(sent[0].id);
    await pull(port);

    await failed;
    port.close();
  });
});

describe('pictures', () => {
  const picture = new Blob(['heic'], { type: 'image/heic' });
  const unreadable = async () => {
    throw new Error();
  };

  function worker(answer: object | 'fail') {
    const terminate = vi.fn();
    vi.stubGlobal('Worker', class {
      onmessage?: (event: { data: object }) => void;
      onerror?: () => void;
      terminate = terminate;
      postMessage() {
        queueMicrotask(() => (answer === 'fail' ? this.onerror!() : this.onmessage!({ data: answer })));
      }
    });
    return terminate;
  }

  it('viewable_TheBrowserReadsIt_IsUnchanged', async () => {
    vi.stubGlobal('createImageBitmap', async () => ({ close: () => {} }));

    expect(await new BrowserPictureAccessor().viewable(picture)).toBe(picture);
  });

  it('viewable_TheBrowserCannot_DecodesInAWorker', async () => {
    vi.stubGlobal('createImageBitmap', unreadable);
    const decoded = new Blob(['jpeg']);
    const terminate = worker({ picture: decoded });

    expect(await new BrowserPictureAccessor().viewable(picture)).toBe(decoded);
    expect(terminate).toHaveBeenCalled();
  });

  it.each([{ error: 'x' }, 'fail' as const])('viewable_DecodingFails_%j_SaysDownload', async (answer) => {
    vi.stubGlobal('createImageBitmap', unreadable);
    worker(answer);

    await expect(new BrowserPictureAccessor().viewable(picture)).rejects.toThrow('Download it');
  });
});

describe('admin sign-in', () => {
  const provider = { authorization_endpoint: 'https://id.test/auth', token_endpoint: 'https://id.test/token',
    end_session_endpoint: 'https://id.test/out' };

  function make(hash: string, store = new MemoryStorage()) {
    const page = { origin: 'https://files.test', search: '', hash, assign: vi.fn(), reload: vi.fn() };
    const fetcher = vi.fn(async (url: string, _?: RequestInit) => {
      if (url === '/api/v1/web/sign-in') return json({ authority: 'https://id.test', clientId: 'web' });
      if (url === '/api/v1/admin/sign-in') return json({ authority: 'https://id.test', clientId: 'admin' });
      return url.endsWith('openid-configuration') ? json(provider) : json({ access_token: 'a', id_token: 'i' });
    });
    const signIn = new OidcSignInAccessor(store, page as unknown as Location, fetcher as unknown as typeof fetch);
    const sent = () => new URL(page.assign.mock.calls[0][0]).searchParams;
    return { signIn, store, page, fetcher, sent };
  }

  it.each([
    ['#admin', 'admin', 'https://files.test/admin/'],
    ['#library', 'web', 'https://files.test/app/'],
    ['', 'web', 'https://files.test/app/'],
  ])('signIn_From%s_UsesThatPagesClientAndReturnAddress', async (hash, client, address) => {
    const { signIn, sent } = make(hash);

    await signIn.signIn();

    expect(sent().get('client_id')).toBe(client);
    expect(sent().get('redirect_uri')).toBe(address);
  });

  it('finishAndSignOut_AfterAdminSignIn_KeepToTheAdminClientAcrossPages', async () => {
    const visited = vi.fn();
    vi.stubGlobal('history', { replaceState: visited });
    const first = make('#admin');
    await first.signIn.signIn();

    // The provider returns to /admin/, and the server sends that on to /app/ as a new page.
    const second = make('#admin', first.store);
    second.page.search = `?code=c&state=${first.sent().get('state')}`;
    await second.signIn.finish();

    const request = String(second.fetcher.mock.calls.at(-1)![1]!.body);
    expect(request).toContain('client_id=admin');
    expect(request).toContain(`redirect_uri=${encodeURIComponent('https://files.test/admin/')}`);
    expect(visited).toHaveBeenCalledWith(null, '', 'https://files.test/app/#admin');

    await second.signIn.signOut();
    expect(second.sent().get('post_logout_redirect_uri')).toBe('https://files.test/admin/');
    vi.unstubAllGlobals();
  });

  it('signIn_ForFilesAfterAdmin_GoesBackToTheWebClient', async () => {
    const store = new MemoryStorage();
    store.setItem('web-admin', '1');
    const { signIn, sent } = make('', store);

    await signIn.signIn();

    expect(sent().get('client_id')).toBe('web');
    expect(store.getItem('web-admin')).toBeNull();
  });
});

describe('server accessor, admin calls', () => {
  it('adminCalls_EachOne_AsksTheAdminAddress', async () => {
    const fetcher = vi.fn(async (_: string, init?: RequestInit) =>
      init?.method === 'GET' ? json({}) : new Response(null, { status: 204 }));
    const signIn = { token: async () => 'a' } as unknown as SignInAccessor;
    const server = new HttpServerAccessor(signIn, fetcher as unknown as typeof fetch);
    const limits = { storageLimitBytes: -1, fileLimitBytes: null };

    await server.overview();
    await server.users();
    await server.setUser('u1', 'remove');
    await server.setLimits('u1', limits);
    await server.setLimits(null, limits);

    expect(fetcher.mock.calls.map(([url, init]) => `${init!.method} ${url}`)).toEqual([
      'GET /api/v1/admin/overview',
      'GET /api/v1/admin/users',
      'POST /api/v1/admin/users/u1/remove',
      'PUT /api/v1/admin/users/u1/limits',
      'PUT /api/v1/admin/limits',
    ]);
    expect(fetcher.mock.calls[4][1]!.body).toBe(JSON.stringify(limits));
  });

  it('users_NotAnAdmin_SaysWhatTheServerSaid', async () => {
    const signIn = { token: async () => 'a' } as unknown as SignInAccessor;
    const server = new HttpServerAccessor(
      signIn, (async () => json({ code: 'admin_required', detail: 'Only an admin can do this.' }, 403)) as typeof fetch);

    await expect(server.users()).rejects.toThrow('Only an admin can do this.');
  });
});

