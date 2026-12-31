<script lang="ts">
  import { onDestroy } from 'svelte';
  import { SvelteSet } from 'svelte/reactivity';
  import { dropped, picked, type Chosen } from '../accessors/chosen.ts';
  import { group, isVideo, shown, type Item } from '../engines/library.ts';
  import {
    canReceive, folderNameProblem, inLibrary, isWithin, join, lastPart, nameProblem, parentOf, topNameProblem,
  } from '../engines/naming.ts';
  import type { Relocation } from '../managers/library.ts';
  import type { Account, LibraryFile, Listing } from '../models.ts';
  import type { App, Managers } from '../setup.ts';
  import Dialog, { type Question } from './Dialog.svelte';
  import FolderIcon from './FolderIcon.svelte';
  import { folderLink, folderName, many } from './format.ts';
  import Thumbnail from './Thumbnail.svelte';
  import Viewer from './Viewer.svelte';

  let { app, managers, folder, account, root, bin, busy, run, report, upload }: {
    app: App;
    managers: Managers;
    folder: string;
    account: Account;
    /** "My files", the top: contacts, calendar and the Library, then the user's own folders and loose files. */
    root: boolean;
    bin: boolean;
    busy: boolean;
    run: (doing: string, action: () => Promise<void>) => Promise<void>;
    report: (error: unknown) => void;
    upload: (chosen: Chosen) => void;
  } = $props();

  /** Tiles drawn at first, and added each time the end comes near. */
  const BATCH = 200;

  let listing = $state.raw<Listing>({ folders: [], files: [] });
  let loading = $state(false);
  let open = $state<string | null>(null);
  let drawn = $state(BATCH);
  let gone = false;
  let question = $state.raw<Question | null>(null);
  let dragging = $state(false);
  const selection = new SvelteSet<string>();
  // Files that have been given a small picture since they were drawn.
  const previews = new SvelteSet<string>();

  // The top of the Library shows only the folders photo backup makes, and "My files" the rest. Neither needs anything of the server.
  const top = $derived(!bin && !root && folder === '');
  const folders = $derived(listing.folders.filter((each) => folder !== '' || inLibrary(each) !== root));
  const items = $derived(group(top ? [] : listing.files));
  const selected = $derived(items.filter((item) => selection.has(item.id)));
  const chosen = $derived(selected.flatMap((item) => item.files));
  const current = $derived(items.findIndex((item) => item.id === open));
  const path = $derived(folder ? folder.split('/').map((_, i, parts) => parts.slice(0, i + 1).join('/')) : []);
  const library = $derived(!root && (folder === '' || inLibrary(folder)));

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

  /** Puts a question, and answers with the button pressed, or null, and what was picked. */
  function ask(asked: Omit<Question, 'answer'>): Promise<{ button: string | null; picked: string }> {
    return new Promise((resolve) => {
      question = {
        ...asked,
        answer: (button, picked) => {
          question = null;
          resolve({ button, picked });
        },
      };
    });
  }

  function choose(input: HTMLInputElement): void {
    const chosen = picked(input.files ?? []);
    input.value = '';
    if (chosen.files.length) upload(chosen);
  }

  /** Marks a drag that began on this page. A dragged picture also says it holds files, so uploading must pass it by. */
  const MOVING = 'application/x-freehold';
  /** What is being dragged to another folder. */
  let held: { items: Item[] } | { folder: string } | null = null;
  /** The folder it is over, which would receive it. */
  let target = $state<string | null>(null);

  const fromComputer = (event: DragEvent): boolean =>
    !!event.dataTransfer?.types.includes('Files') && !event.dataTransfer.types.includes(MOVING);

  function lift(event: DragEvent, what: NonNullable<typeof held>): void {
    held = what;
    event.dataTransfer!.effectAllowed = 'move';
    event.dataTransfer!.setData(MOVING, '1');
  }

  function release(): void {
    held = null;
    target = null;
  }

  const accepts = (to: string): boolean =>
    !!held && !busy && canReceive(to, 'folder' in held ? held.folder : null, folder);

  /** Makes an element a place to drop onto, for the folder "to". */
  const receives = (to: string) => (node: HTMLElement) => {
    const hover = (event: DragEvent) => {
      if (!accepts(to)) return;
      event.preventDefault();
      target = to;
    };
    const leave = (event: DragEvent) => {
      if (target === to && !node.contains(event.relatedTarget as Node | null)) target = null;
    };
    const take = async (event: DragEvent) => {
      if (!accepts(to)) return;
      event.preventDefault();
      const what = held!;
      release();
      if ('folder' in what) await moving(what.folder, join(to, lastPart(what.folder)));
      else await moveFiles(what.items, to);
    };
    node.addEventListener('dragenter', hover);
    node.addEventListener('dragover', hover);
    node.addEventListener('dragleave', leave);
    node.addEventListener('drop', take);
    return () => {
      node.removeEventListener('dragenter', hover);
      node.removeEventListener('dragover', hover);
      node.removeEventListener('dragleave', leave);
      node.removeEventListener('drop', take);
    };
  };

  async function drop(event: DragEvent): Promise<void> {
    if (bin || !fromComputer(event)) return;
    event.preventDefault();
    dragging = false;
    try {
      const chosen = await dropped(event.dataTransfer!);
      if (chosen.files.length) upload(chosen);
      else if (chosen.emptyFolders.length) {
        await change('Creating folders…', async () => {
          await managers.library.makeFolders(chosen.emptyFolders.map((each) => join(folder, each)));
        });
      }
    } catch (error) {
      report(error);
    }
  }

  function over(event: DragEvent): void {
    if (bin || !fromComputer(event)) return;
    event.preventDefault();
    dragging = true;
  }

  async function newFolder(): Promise<void> {
    const name = prompt('Name of the new folder');
    if (name === null) return;
    const problem = folderNameProblem(name) ?? (folder ? null : topNameProblem(name));
    if (problem) return report(new Error(problem));
    if (listing.folders.some((path) => lastPart(path).toLowerCase() === name.toLowerCase())) {
      return report(new Error('A folder with that name is already there.'));
    }
    await change('Creating the folder…', () => managers.library.createFolder(join(folder, name)));
  }

  /** Asks what to do about names that are taken, then renames or moves. */
  async function relocate(doing: string, changes: Relocation[]): Promise<void> {
    await change(doing, async () => {
      let taken: 'replace' | 'both' = 'both';
      const clashes = await managers.library.clashes(changes);
      if (clashes) {
        const { button } = await ask({
          title: 'Name already used',
          message: `${many(clashes, 'name')} already used there.`,
          buttons: [{ value: 'replace', label: 'Replace' }, { value: 'both', label: 'Keep both', kind: 'primary' }],
        });
        if (!button) return;
        taken = button as 'replace' | 'both';
      }
      selection.clear();
      await managers.library.relocate(changes, taken);
    });
  }

  async function rename(item: Item): Promise<void> {
    const main = item.files[0];
    const name = prompt('New name', main.name);
    if (name === null || name === main.name) return;
    const problem = nameProblem(name);
    if (problem) return report(new Error(problem));
    // A Live Photo's video, and others that share the name, go along.
    const stem = (of: string) => of.slice(0, of.lastIndexOf('.') > 0 ? of.lastIndexOf('.') : of.length);
    const changes = item.files
      .filter((file) => file === main || stem(file.name) === stem(main.name))
      .map((file) => ({
        file, folder: file.folder, name: file === main ? name : stem(name) + file.name.slice(stem(file.name).length),
      }));
    await relocate('Renaming…', changes);
  }

  async function pickFolder(title: string, except: string | null, start: string): Promise<string | null> {
    const folders = (await managers.library.folders()).filter((path) => except === null || !isWithin(path, except));
    const { button, picked } = await ask({
      title,
      pick: {
        label: 'To', value: start,
        options: [{ value: '', label: 'My files' }, ...folders.map((path) => ({ value: path, label: path }))],
      },
      buttons: [{ value: 'move', label: 'Move', kind: 'primary' }],
    });
    return button ? picked : null;
  }

  async function move(what: Item[]): Promise<void> {
    try {
      const to = await pickFolder(`Move ${many(what.length, 'item')}`, null, folder);
      if (to === null) return;
      await moveFiles(what, to);
    } catch (error) {
      report(error);
    }
  }

  const moveFiles = (what: Item[], to: string) => relocate('Moving…',
    what.flatMap((item) => item.files).map((file) => ({ file, name: file.name, folder: to })));

  const moving = (from: string, to: string) =>
    change('Moving…', () => managers.library.moveFolder(from, to, (left) => {
      // Shown while a large folder goes over file by file.
      remaining = left;
    }));

  let remaining = $state(0);

  async function folderActions(path: string): Promise<void> {
    const { button } = await ask({
      title: folderName(path),
      buttons: [
        { value: 'rename', label: 'Rename' },
        { value: 'move', label: 'Move' },
        { value: 'delete', label: 'Delete', kind: 'danger' },
      ],
    });
    try {
      if (button === 'rename') {
        const name = prompt('New name', lastPart(path));
        if (name === null || name === lastPart(path)) return;
        const problem = folderNameProblem(name) ?? (parentOf(path) ? null : topNameProblem(name));
        if (problem) return report(new Error(problem));
        await moving(path, join(parentOf(path), name));
      } else if (button === 'move') {
        const to = await pickFolder(`Move "${lastPart(path)}"`, path, parentOf(path));
        if (to !== null && to !== parentOf(path)) await moving(path, join(to, lastPart(path)));
      } else if (button === 'delete') {
        const files = await managers.library.filesUnder(path);
        const message = files.length
          ? `It has ${many(files.length, 'file')} in it. They go to Recently deleted, where you can recover them for ${account.deletedRetentionDays} days.`
          : 'It is empty.';
        if (!confirm(`Delete the folder "${lastPart(path)}"?\n\n${message}`)) return;
        await change('Deleting…', () => managers.library.deleteFolder(path));
      }
    } catch (error) {
      report(error);
    }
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

<svelte:window
  ondragover={over}
  ondragleave={(event) => { if (!event.relatedTarget) dragging = false; }}
  ondrop={drop}
/>

{#if question}<Dialog {question} />{/if}

{#if !bin}
  <nav class="path" aria-label="Folder">
    <a href="#files" aria-current={root ? 'page' : undefined} draggable="false"
      class={{ target: target === '' }} {@attach receives('')}>My files</a>
    {#if library}
      <span aria-hidden="true">›</span>
      <a href={folderLink('')} aria-current={folder ? undefined : 'page'} draggable="false">Library</a>
    {/if}
    {#each path as part (part)}
      <span aria-hidden="true">›</span>
      <a href={folderLink(part)} aria-current={part === folder ? 'page' : undefined} draggable="false"
        class={{ target: target === part }} {@attach receives(part)}>{folderName(part)}</a>
    {/each}
  </nav>
{/if}

<div class="row spread bar">
  <span class="muted" role="status">
    {#if loading && listing.reading?.total}
      Reading your files: {listing.reading.done.toLocaleString()} of {listing.reading.total.toLocaleString()}…
    {:else if loading}
      Loading…
    {:else if items.length || (!root && !folders.length)}
      {many(items.length, 'item')}
    {/if}
  </span>
  <span class="row">
    {#if !bin}
      <label class="button primary">
        Upload files
        <input class="hidden" type="file" multiple disabled={busy} onchange={(event) => choose(event.currentTarget)}>
      </label>
      <label class="button">
        Upload folder
        <input class="hidden" type="file" webkitdirectory disabled={busy} onchange={(event) => choose(event.currentTarget)}>
      </label>
      {#if !top}<button disabled={busy} onclick={newFolder}>New folder</button>{/if}
    {/if}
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
      {#if selected.length === 1}<button disabled={busy} onclick={() => rename(selected[0])}>Rename</button>{/if}
      <button disabled={busy} onclick={() => move(selected)}>Move to…</button>
      <button class="danger" disabled={busy} onclick={() => remove(selected)}>Delete</button>
    {/if}
    <button onclick={() => selection.clear()}>Clear</button>
  </div>
{/if}

{#if !bin && (root || folders.length)}
  <ul class="folders">
    {#if root}
      <li><a href="#contacts"><FolderIcon /><span class="name">Contacts</span></a></li>
      <li><a href="#events"><FolderIcon /><span class="name">Calendar</span></a></li>
      <li><a href={folderLink('')}><FolderIcon /><span class="name">Library</span></a></li>
    {/if}
    {#each folders as name (name)}
      <li class={['folder', { target: target === name }]} draggable={!busy} {@attach receives(name)}
        ondragstart={(event) => lift(event, { folder: name })} ondragend={release}>
        <a href={folderLink(name)} title={folderName(name)} draggable="false">
          <FolderIcon />
          <span class="name">{folderName(name)}</span>
        </a>
        <button disabled={busy} aria-label="Rename, move or delete {folderName(name)}" onclick={() => folderActions(name)}>⋯</button>
      </li>
    {/each}
  </ul>
{/if}

{#if remaining && busy}<p class="muted" role="status">{many(remaining, 'file')} left to move…</p>{/if}
{#if dragging}<p class="drop" role="status">Drop to upload to {folder ? folderName(folder) : 'My files'}</p>{/if}

{#if !root && !loading && !items.length && !folders.length}
  <p class="muted">{bin ? 'Nothing has been deleted.' : folder ? 'This folder is empty.' : 'No photos are backed up yet.'}</p>
{/if}

<ul class="grid">
  {#each items.slice(0, drawn) as item (item.id)}
    <!-- Moving has a button too, for those who do not drag. -->
    <li class={{ selected: selection.has(item.id) }} draggable={!bin && !busy}
      ondragstart={(event) => lift(event, { items: selection.has(item.id) ? selected : [item] })} ondragend={release}>
      <button class="tile" onclick={() => (open = item.id)} title={item.files[0].name}>
        {#key previews.has(shown(item).id)}
          <Thumbnail library={managers.library} file={shown(item)} />
        {/key}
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
      previewed={(file, picture) => {
        managers.library.keepThumbnail(file, picture);
        previews.add(file.id);
      }}
    />
  {/key}
{/if}

<style>
  .bar { margin-bottom: 0.75rem; }
  .selection { position: sticky; top: 0; z-index: 2; background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 0.5rem 0.75rem; margin-bottom: 0.75rem; }
  /* Every folder has a tile of the same size, whatever its name. */
  .folders { display: flex; flex-wrap: wrap; gap: 0.5rem; list-style: none; margin: 0 0 0.75rem; padding: 0; }
  .folders li { width: 8rem; height: 7rem; aspect-ratio: auto; }
  .folders a { display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 0.35rem; height: 100%; padding: 0.5rem; border: 1px solid transparent; border-radius: 8px; color: inherit; text-decoration: none; }
  .folders a:hover { background: var(--panel); border-color: var(--line); }
  .name { max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .folders button { position: absolute; top: 0.25rem; right: 0.25rem; padding: 0 0.4rem; }
  .path a.target, li.target > a { outline: 2px dashed var(--accent); outline-offset: 2px; border-radius: 4px; color: var(--text); }
  .end { height: 1px; }
  .hidden { position: absolute; width: 1px; height: 1px; opacity: 0; }
  label.button { position: relative; cursor: pointer; background: var(--panel); border: 1px solid var(--line); border-radius: 6px; padding: 0.3rem 0.7rem; }
  label.primary { background: var(--accent); border-color: var(--accent); color: var(--accent-text); }
  label.button:focus-within { outline: 2px solid var(--accent); outline-offset: 2px; }
  .drop { position: fixed; inset: auto 1rem 1rem 1rem; z-index: 5; text-align: center; padding: 1.5rem; background: var(--panel); border: 2px dashed var(--accent); border-radius: 8px; pointer-events: none; }
  .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(8rem, 1fr)); gap: 3px; list-style: none; margin: 0 0 0.75rem; padding: 0; }
  li { position: relative; aspect-ratio: 1; }
  .tile { display: block; width: 100%; height: 100%; padding: 0; overflow: hidden; border-radius: 4px; }
  li.selected .tile { outline: 3px solid var(--accent); outline-offset: -3px; }
  input { position: absolute; top: 0.35rem; left: 0.35rem; width: 1.15rem; height: 1.15rem; opacity: 0; }
  li:hover input, li.selected input, input:focus-visible { opacity: 1; }
  @media (hover: none) { input { opacity: 1; } }
  .badge { position: absolute; right: 0.35rem; bottom: 0.35rem; background: rgb(0 0 0 / 0.6); color: white; border-radius: 4px; padding: 0 0.35rem; font-size: 0.75rem; }
</style>
