// Where the opened key is held. It stays in memory. Only as the page unloads is it written to the tab's storage, and
// it is taken out again at once by the next page, which accepts it only for a reload. A browser that brings a closed
// tab back brings its storage too, so anything older or reached another way is dropped.
import type { Identity } from '../engines/keyFile.ts';

export interface KeyStoreAccessor {
  get(): Identity | null;
  set(identity: Identity | null): void;
}

const NAME = 'freehold-key';
const RELOAD_MS = 10_000;

export class ReloadKeyStoreAccessor implements KeyStoreAccessor {
  private identity: Identity | null = null;

  constructor(store: Storage, events: EventTarget, wasReload: boolean, now: () => number) {
    const left = store.getItem(NAME);
    store.removeItem(NAME);
    if (left && wasReload) {
      const { identity, at } = JSON.parse(left) as { identity: Identity; at: number };
      if (now() - at < RELOAD_MS) this.identity = identity;
    }
    events.addEventListener('pagehide', () => {
      if (this.identity) store.setItem(NAME, JSON.stringify({ identity: this.identity, at: now() }));
    });
    // The page came back without being loaded again, so it still has the key in memory.
    events.addEventListener('pageshow', () => store.removeItem(NAME));
  }

  get(): Identity | null {
    return this.identity;
  }

  set(identity: Identity | null): void {
    this.identity = identity;
  }
}
