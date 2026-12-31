// Builds everything the app uses. Only this file names the concrete classes.
import { IndexedDbCacheAccessor } from './accessors/cache.ts';
import { ReloadKeyStoreAccessor } from './accessors/keyStore.ts';
import { BlobOutputAccessor, StreamingOutputAccessor, type OutputAccessor } from './accessors/output.ts';
import { BrowserPictureAccessor } from './accessors/pictures.ts';
import { BrowserPreferencesAccessor, type PreferencesAccessor } from './accessors/preferences.ts';
import { WorkerRevealAccessor } from './accessors/reveal.ts';
import { HttpServerAccessor } from './accessors/server.ts';
import { OidcSignInAccessor } from './accessors/signIn.ts';
import type { Vault } from './engines/vault.ts';
import { DefaultAdminManager, type AdminManager } from './managers/admin.ts';
import { DefaultLibraryManager, type LibraryManager } from './managers/library.ts';
import { DefaultRecordsManager, type RecordsManager } from './managers/records.ts';
import { DefaultSessionManager, type SessionManager } from './managers/session.ts';
import { DefaultTransferManager, type TransferManager } from './managers/transfer.ts';
import { DefaultUploadManager, type UploadManager } from './managers/upload.ts';

/** What works with one account's data, once it is known how to open it. */
export interface Managers {
  library: LibraryManager;
  transfer: TransferManager;
  records: RecordsManager;
  upload: UploadManager;
}

export interface App {
  session: SessionManager;
  /** Needs no key: an admin who only runs the server never has to give one. */
  admin: AdminManager;
  preferences: PreferencesAccessor;
  /** Whether saving goes to disk as it arrives. */
  streams: boolean;
  managers(vault: Vault): Managers;
}

/** A service worker streams to disk. Browsers allow one only on a secure page, so elsewhere files are gathered. */
async function output(): Promise<OutputAccessor> {
  if (window.isSecureContext && 'serviceWorker' in navigator) {
    try {
      await navigator.serviceWorker.register('/app/sw.js', { scope: '/app/' });
      return new StreamingOutputAccessor(navigator.serviceWorker, document);
    } catch {
      // A browser that refuses it, such as in a private window, can still gather.
    }
  }
  return new BlobOutputAccessor(document);
}

export async function setUp(): Promise<App> {
  const fetcher = window.fetch.bind(window);
  const signIn = new OidcSignInAccessor(sessionStorage, location, fetcher);
  const server = new HttpServerAccessor(signIn, fetcher);
  const navigation = performance.getEntriesByType('navigation')[0] as PerformanceNavigationTiming | undefined;
  const keys = new ReloadKeyStoreAccessor(sessionStorage, window, navigation?.type === 'reload', Date.now);
  const saving = await output();
  const cache = 'indexedDB' in window ? new IndexedDbCacheAccessor(indexedDB) : null;
  // One core is left for the page.
  const workers = Math.min(8, Math.max(1, (navigator.hardwareConcurrency || 2) - 1));
  const worker = () => new Worker(new URL('./reveal.worker.ts', import.meta.url), { type: 'module' });
  return {
    session: new DefaultSessionManager(signIn, server, keys),
    admin: new DefaultAdminManager(server),
    preferences: new BrowserPreferencesAccessor(localStorage, document.documentElement),
    streams: saving.streams,
    managers: (vault) => {
      const pictures = new BrowserPictureAccessor();
      return {
        library: new DefaultLibraryManager(
          server, vault, vault.identity && new WorkerRevealAccessor(vault.identity, worker, workers), cache),
        transfer: new DefaultTransferManager(server, vault, saving, pictures),
        records: new DefaultRecordsManager(server, vault, saving),
        upload: new DefaultUploadManager(server, vault, pictures),
      };
    },
  };
}
