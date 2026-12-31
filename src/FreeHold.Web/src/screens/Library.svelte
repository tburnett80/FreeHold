<script lang="ts">
  import { onDestroy } from 'svelte';
  import { SvelteSet } from 'svelte/reactivity';
  import { group, isVideo, shown, type Item } from '../engines/library.ts';
  import type { Account, LibraryFile, Listing } from '../models.ts';
  import type { App, Managers } from '../setup.ts';
  import { folderLink, folderName, many } from './format.ts';
  import Thumbnail from './Thumbnail.svelte';
  import Viewer from './Viewer.svelte';

  let { app, managers, folder, account, bin, busy, run, report }: {
    app: App;
    managers: Managers;
    folder: string;
    account: Account;
    bin: boolean;
    busy: boolean;
    run: (doing: string, action: () => Promise<void>) => Promise<void>;
    report: (error: unknown) => void;
  } = $props();

  /** Tiles drawn at first, and added each time the end comes near. */
  const BATCH = 200;

  let listing = $state.raw<Listing>({ folders: [], files: [] });
  let loading = $state(false);
  let open = $state<string | null>(null);
  let drawn = $state(BATCH);
  let gone = false;
  const selection = new SvelteSet<string>();

  const items = $derived(group(listing.files));
  const selected = $derived(items.filter((item) => selection.has(item.id)));
  const chosen = $derived(selected.flatMap((item) => item.files));
  const current = $derived(items.findIndex((item) => item.id === open));
  const path = $derived(folder ? folder.split('/').map((_, i, parts) => parts.slice(0, i + 1).join('/')) : []);

  async function load(): Promise<void> {
    loading = true;
    const show = (next: Listing) => {
      if (!gone) listing = next;
      return !gone;
    };
    try {
      await (bin ? managers.library.openDeleted(show) : managers.library.open(folder, show));
    } catch (error) {
      report(error);
    } finally {
      loading = false;
    }
  }

  /** Changes something on the server, then shows the folder as it now is. */
  const change = (doing: string, action: () => Promise<void>) =>
    run(doing, async () => {
      try {
        await action();
      } finally {
        await load();
      }
    });

  // Watched afresh after each batch, so it goes on while the end is still near.
  function more(node: HTMLElement) {
    void drawn;
    const observer = new IntersectionObserver(
      ([entry]) => {
        if (!entry.isIntersecting) return;
        observer.disconnect();
        drawn += BATCH;
      },
      { rootMargin: '600px' },
    );
    observer.observe(node);
    return () => observer.disconnect();
  }

  onDestroy(() => (gone = true));
  void load();

  function toggle(id: string): void {
    if (!selection.delete(id)) selection.add(id);
  }

  function selectAll(): void {
    for (const item of items) selection.add(item.id);
  }

  function download(what: LibraryFile[]): Promise<void> {
    return run('Downloading…', () =>
      what.length === 1 ? managers.transfer.save(what[0]) : managers.transfer.saveZip(what, 'FreeHold'));
  }

  async function remove(what: Item[]): Promise<void> {
    if (!confirm(`Move ${many(what.length, 'item')} to Recently deleted?\n\nYou can recover them for ${account.deletedRetentionDays} days.`)) return;
    open = null;
    selection.clear();
    await change('Deleting…', () => managers.library.remove(what.flatMap((item) => item.files)));
  }

  async function recover(what: Item[]): Promise<void> {
    open = null;
    selection.clear();
    await change('Recovering…', () => managers.library.restore(what.flatMap((item) => item.files)));
  }

  async function erase(what: Item[]): Promise<void> {
    if (!confirm(`Erase ${many(what.length, 'item')} for good?\n\nThis cannot be undone.`)) return;
    open = null;
    selection.clear();
    await change('Erasing…', () => managers.library.erase(what.flatMap((item) => item.files)));
  }

  async function empty(): Promise<void> {
    if (!confirm(`Erase everything in Recently deleted for good?\n\nThis cannot be undone.`)) return;
    selection.clear();
    await change('Erasing…', () => managers.library.emptyBin());
  }
</script>

{#if !bin}
  <nav class="path" aria-label="Folder">
    <a href={folderLink('')} aria-current={folder ? undefined : 'page'}>Library</a>
    {#each path as part (part)}
      <span aria-hidden="true">›</span>
      <a href={folderLink(part)} aria-current={part === folder ? 'page' : undefined}>{folderName(part)}</a>
    {/each}
  </nav>
{/if}

<div class="row spread bar">
  <span class="muted" role="status">
    {#if loading && listing.reading?.total}
      Reading your files: {listing.reading.done.toLocaleString()} of {listing.reading.total.toLocaleString()}…
    {:else if loading}
      Loading…
    {:else if items.length || !listing.folders.length}
      {many(items.length, 'item')}
    {/if}
  </span>
  <span class="row">
    {#if items.length}<button onclick={selectAll}>Select all</button>{/if}
    {#if bin && items.length}<button class="danger" disabled={busy} onclick={empty}>Erase all</button>{/if}
    <button disabled={loading} onclick={load}>Refresh</button>
  </span>
</div>

{#if selected.length}
  <div class="row selection">
    <strong>{many(selected.length, 'item')} selected</strong>
    {#if bin}
      <button class="primary" disabled={busy} onclick={() => recover(selected)}>Recover</button>
      <button class="danger" disabled={busy} onclick={() => erase(selected)}>Erase for good</button>
    {:else}
      <button class="primary" disabled={busy} onclick={() => download(chosen)}>
        {chosen.length === 1 ? 'Download' : 'Download as zip'}
      </button>
      <button class="danger" disabled={busy} onclick={() => remove(selected)}>Delete</button>
    {/if}
    <button onclick={() => selection.clear()}>Clear</button>
  </div>
{/if}

{#if !bin && (listing.folders.length || !folder)}
  <ul class="folders">
    {#each listing.folders as name (name)}
      <li><a href={folderLink(name)}><span aria-hidden="true">📁</span> {folderName(name)}</a></li>
    {/each}
    {#if !folder}
      <li><a href="#contacts"><span aria-hidden="true">📁</span> Contacts</a></li>
      <li><a href="#events"><span aria-hidden="true">📁</span> Calendar</a></li>
    {/if}
  </ul>
{/if}

{#if !loading && !items.length && !listing.folders.length}
  <p class="muted">{bin ? 'Nothing has been deleted.' : folder ? 'This folder is empty.' : 'No files are backed up yet.'}</p>
{/if}

<ul class="grid">
  {#each items.slice(0, drawn) as item (item.id)}
    <li class={{ selected: selection.has(item.id) }}>
      <button class="tile" onclick={() => (open = item.id)} title={item.files[0].name}>
        <Thumbnail library={managers.library} file={shown(item)} />
        {#if isVideo(item.files[0])}<span class="badge">▶</span>{/if}
      </button>
      <input type="checkbox" checked={selection.has(item.id)} onchange={() => toggle(item.id)} aria-label="Select {item.files[0].name}">
    </li>
  {/each}
</ul>
{#if items.length > drawn}<div class="end" {@attach more}></div>{/if}

{#if current >= 0}
  {const item = $derived(items[current])}
  {#key shown(item).id}
    <Viewer
      transfer={managers.transfer}
      streams={app.streams}
      {item}
      {bin}
      {busy}
      previous={current > 0 ? () => (open = items[current - 1].id) : null}
      next={current < items.length - 1 ? () => (open = items[current + 1].id) : null}
      close={() => (open = null)}
      {download}
      remove={() => remove([item])}
      recover={() => recover([item])}
      erase={() => erase([item])}
    />
  {/key}
{/if}

<style>
  .bar { margin-bottom: 0.75rem; }
  .selection { position: sticky; top: 0; z-index: 2; background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 0.5rem 0.75rem; margin-bottom: 0.75rem; }
  .path { display: flex; flex-wrap: wrap; gap: 0.4rem; align-items: center; margin-bottom: 0.5rem; font-size: 1.15rem; }
  .path a { color: var(--muted); text-decoration: none; }
  .path a[aria-current] { color: var(--text); font-weight: 600; }
  .folders { display: grid; grid-template-columns: repeat(auto-fill, minmax(10rem, 1fr)); gap: 0.5rem; list-style: none; margin: 0 0 0.75rem; padding: 0; }
  .folders li { aspect-ratio: auto; }
  .folders a { display: block; padding: 0.75rem; border: 1px solid var(--line); border-radius: 8px; background: var(--panel); color: inherit; text-decoration: none; overflow-wrap: anywhere; }
  .end { height: 1px; }
  .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(8rem, 1fr)); gap: 3px; list-style: none; margin: 0 0 0.75rem; padding: 0; }
  li { position: relative; aspect-ratio: 1; }
  .tile { display: block; width: 100%; height: 100%; padding: 0; overflow: hidden; border-radius: 4px; }
  li.selected .tile { outline: 3px solid var(--accent); outline-offset: -3px; }
  input { position: absolute; top: 0.35rem; left: 0.35rem; width: 1.15rem; height: 1.15rem; opacity: 0; }
  li:hover input, li.selected input, input:focus-visible { opacity: 1; }
  @media (hover: none) { input { opacity: 1; } }
  .badge { position: absolute; right: 0.35rem; bottom: 0.35rem; background: rgb(0 0 0 / 0.6); color: white; border-radius: 4px; padding: 0 0.35rem; font-size: 0.75rem; }
</style>
