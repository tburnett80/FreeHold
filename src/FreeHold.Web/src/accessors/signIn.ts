// Signs in at the server's OpenID Connect provider (authorization code with PKCE).
//
// Signing in from the Admin page uses the admin client and the return address /admin/, which providers set up before
// the Admin page was part of this app already allow. The server sends /admin/ on to /app/ with the provider's answer.
import { sha256 } from '@noble/hashes/sha2.js';
import { utf8 } from '../engines/bytes.ts';

export interface SignInAccessor {
  /** Takes in the provider's answer when the page was just returned to. */
  finish(): Promise<void>;
  signedIn(): boolean;
  signIn(): Promise<void>;
  signOut(): Promise<void>;
  /** The access token, renewed when "stale" is the one that was refused. Null when signed out. */
  token(stale?: string): Promise<string | null>;
}

interface Settings {
  authority: string;
  clientId: string;
}

interface Provider {
  authorization_endpoint: string;
  token_endpoint: string;
  end_session_endpoint?: string;
}

export class OidcSignInAccessor implements SignInAccessor {
  private readonly found = new Map<boolean, Promise<[Settings, Provider]>>();
  private renewing: Promise<boolean> | null = null;
  private readonly store: Storage;
  private readonly page: Location;
  private readonly fetch: typeof fetch;

  constructor(store: Storage, page: Location, fetcher: typeof fetch) {
    this.store = store;
    this.page = page;
    this.fetch = fetcher;
  }

  /** Whether this tab signed in, or is signing in, as the admin page does. */
  private get asAdmin(): boolean {
    return this.store.getItem('web-admin') !== null;
  }

  private redirectUri(asAdmin: boolean): string {
    return `${this.page.origin}/${asAdmin ? 'admin' : 'app'}/`;
  }

  signedIn(): boolean {
    return this.store.getItem('web-access') !== null;
  }

  async signIn(): Promise<void> {
    const asAdmin = this.page.hash === '#admin';
    const [settings, provider] = await this.discover(asAdmin);
    if (asAdmin) this.store.setItem('web-admin', '1');
    else this.store.removeItem('web-admin');
    const verifier = random();
    const state = random();
    this.store.setItem('web-verifier', verifier);
    this.store.setItem('web-state', state);
    const query = new URLSearchParams({
      response_type: 'code',
      client_id: settings.clientId,
      redirect_uri: this.redirectUri(asAdmin),
      scope: 'openid profile email',
      state,
      code_challenge: base64Url(sha256(utf8(verifier))),
      code_challenge_method: 'S256',
    });
    this.page.assign(`${provider.authorization_endpoint}?${query}`);
  }

  async finish(): Promise<void> {
    const query = new URLSearchParams(this.page.search);
    if (!query.has('code') && !query.has('error')) return;
    history.replaceState(null, '', this.redirectUri(false) + this.page.hash);
    const expected = this.store.getItem('web-state');
    const verifier = this.store.getItem('web-verifier');
    this.store.removeItem('web-state');
    this.store.removeItem('web-verifier');
    if (!query.has('code') || !expected || !verifier || query.get('state') !== expected) {
      throw new Error('Sign-in did not finish. Try again.');
    }
    const done = await this.request({
      grant_type: 'authorization_code',
      code: query.get('code')!,
      redirect_uri: this.redirectUri(this.asAdmin),
      code_verifier: verifier,
    });
    if (!done) throw new Error('The sign-in provider did not give a token.');
  }

  async token(stale?: string): Promise<string | null> {
    const held = this.store.getItem('web-access');
    if (!stale || held !== stale) return held;
    const refresh = this.store.getItem('web-refresh');
    // Many calls can find the token stale at once. One renewal serves them all.
    this.renewing ??= (refresh
      ? this.request({ grant_type: 'refresh_token', refresh_token: refresh })
      : Promise.resolve(false)
    ).finally(() => (this.renewing = null));
    if (await this.renewing) return this.store.getItem('web-access');
    this.clear();
    return null;
  }

  async signOut(): Promise<void> {
    const idToken = this.store.getItem('web-id');
    const asAdmin = this.asAdmin;
    this.clear();
    const [, provider] = await this.discover(asAdmin);
    if (provider.end_session_endpoint && idToken) {
      const query = new URLSearchParams({ id_token_hint: idToken, post_logout_redirect_uri: this.redirectUri(asAdmin) });
      this.page.assign(`${provider.end_session_endpoint}?${query}`);
    } else {
      this.page.reload();
    }
  }

  private clear(): void {
    for (const name of ['web-access', 'web-refresh', 'web-id']) this.store.removeItem(name);
  }

  private discover(asAdmin: boolean): Promise<[Settings, Provider]> {
    let found = this.found.get(asAdmin);
    if (!found) {
      found = (async (): Promise<[Settings, Provider]> => {
        const api = `/api/v1/${asAdmin ? 'admin' : 'web'}/sign-in`;
        const settings = (await (await this.fetch(api)).json()) as Settings;
        const address = `${settings.authority.replace(/\/$/, '')}/.well-known/openid-configuration`;
        return [settings, (await (await this.fetch(address)).json()) as Provider];
      })().catch((error: unknown) => {
        this.found.delete(asAdmin);
        throw error;
      });
      this.found.set(asAdmin, found);
    }
    return found;
  }

  private async request(values: Record<string, string>): Promise<boolean> {
    const [settings, provider] = await this.discover(this.asAdmin);
    const response = await this.fetch(provider.token_endpoint, {
      method: 'POST',
      body: new URLSearchParams({ client_id: settings.clientId, ...values }),
    });
    if (!response.ok) return false;
    const tokens = (await response.json()) as Record<string, string>;
    this.store.setItem('web-access', tokens.access_token);
    if (tokens.refresh_token) this.store.setItem('web-refresh', tokens.refresh_token);
    if (tokens.id_token) this.store.setItem('web-id', tokens.id_token);
    return true;
  }
}

function base64Url(bytes: Uint8Array): string {
  return btoa(String.fromCharCode(...bytes)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

const random = (): string => base64Url(crypto.getRandomValues(new Uint8Array(32)));
