export type Theme = 'system' | 'light' | 'dark';

/** What the browser remembers about how the user likes the pages. Never anything about their data's content. */
export interface PreferencesAccessor {
  theme(): Theme;
  setTheme(theme: Theme): void;
}

export class BrowserPreferencesAccessor implements PreferencesAccessor {
  private readonly store: Storage;
  private readonly root: HTMLElement;

  constructor(store: Storage, root: HTMLElement) {
    this.store = store;
    this.root = root;
  }

  theme(): Theme {
    const saved = this.store.getItem('freehold-theme');
    return saved === 'light' || saved === 'dark' ? saved : 'system';
  }

  setTheme(theme: Theme): void {
    if (theme === 'system') {
      this.store.removeItem('freehold-theme');
      delete this.root.dataset.theme;
    } else {
      this.store.setItem('freehold-theme', theme);
      this.root.dataset.theme = theme;
    }
  }
}
