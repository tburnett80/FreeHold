// Who is signed in, and whether their key is open.
import type { KeyStoreAccessor } from '../accessors/keyStore.ts';
import { ServerError, type ServerAccessor } from '../accessors/server.ts';
import type { SignInAccessor } from '../accessors/signIn.ts';
import { KeyError, readIdentity } from '../engines/keyFile.ts';
import { Vault } from '../engines/vault.ts';
import type { Account } from '../models.ts';

export type Session =
  | { state: 'signed-out' }
  | { state: 'refused'; account: Account }
  /** Encrypted, and the key is not open in this tab. */
  | { state: 'locked'; account: Account }
  | { state: 'ready'; account: Account; vault: Vault };

export interface SessionManager {
  start(): Promise<Session>;
  signIn(): Promise<void>;
  signOut(): Promise<void>;
  unlock(backup: Uint8Array, password: string): Promise<Session>;
}

export class DefaultSessionManager implements SessionManager {
  private readonly signInAccessor: SignInAccessor;
  private readonly server: ServerAccessor;
  private readonly keys: KeyStoreAccessor;

  constructor(signIn: SignInAccessor, server: ServerAccessor, keys: KeyStoreAccessor) {
    this.signInAccessor = signIn;
    this.server = server;
    this.keys = keys;
  }

  async start(): Promise<Session> {
    await this.signInAccessor.finish();
    if (!this.signInAccessor.signedIn()) {
      this.keys.set(null);
      return { state: 'signed-out' };
    }
    return this.session();
  }

  signIn(): Promise<void> {
    return this.signInAccessor.signIn();
  }

  signOut(): Promise<void> {
    this.keys.set(null);
    return this.signInAccessor.signOut();
  }

  async unlock(backup: Uint8Array, password: string): Promise<Session> {
    const identity = await readIdentity(backup, password);
    const account = await this.server.account();
    // The server's word is not enough to open anything: the key held has to give the same public key.
    if (identity.publicKey !== account.publicKey) {
      throw new KeyError('This is not the key of this account.');
    }
    this.keys.set(identity);
    return { state: 'ready', account, vault: new Vault(identity) };
  }

  private async session(): Promise<Session> {
    let account: Account;
    try {
      account = await this.server.account();
    } catch (error) {
      if (error instanceof ServerError && error.status === 401) return { state: 'signed-out' };
      throw error;
    }
    if (account.status !== 'approved') return { state: 'refused', account };
    if (!account.publicKey) {
      this.keys.set(null);
      return { state: 'ready', account, vault: new Vault(null) };
    }
    const identity = this.keys.get();
    if (identity?.publicKey !== account.publicKey) return { state: 'locked', account };
    return { state: 'ready', account, vault: new Vault(identity) };
  }
}
