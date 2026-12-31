<script lang="ts">
  import { onDestroy, untrack } from 'svelte';
  import { SvelteMap } from 'svelte/reactivity';
  import type { Chosen } from '../accessors/chosen.ts';
  import { livePhotos, newId } from '../engines/media.ts';
  import { join, sameName } from '../engines/naming.ts';
  import { plan, settle, type Choice } from '../engines/uploadPlan.ts';
  import type { LibraryFile } from '../models.ts';
  import { newJob, stopsAll, type UploadJob } from '../managers/upload.ts';
  import type { Managers } from '../setup.ts';
  import { bytes as size, many } from './format.ts';

  let { managers, chosen, folder, close, report }: {
    managers: Managers;
    chosen: Chosen;
    /** The folder that was open. */
    folder: string;
    close: () => void;
    report: (error: unknown) => void;
  } = $props();

  interface Job extends UploadJob {
    state: 'waiting' | 'sending' | 'done' | 'failed';
    part: number;
    problem: string;
  }

  const given = untrack(() => chosen);
  let destination = $state(untrack(() => folder));
  let folders = $state.raw<string[]>([]);
  let names = $state(given.files.map(({ file }) => file.name));
  let choices = $state<Choice[]>(given.files.map(() => 'both'));
  let existing = $state.raw(new Map<string, LibraryFile[]>());
  let looking = $state(true);
  let jobs = $state<Job[]>([]);
  let sending = $state(false);
  let problem = $state('');
  const looked = new SvelteMap<string, LibraryFile[]>();
  let stop = new AbortController();
  let latest = 0;

  const planned = $derived(plan(given.files, names, destination, existing));
  const taken = $derived(planned.filter((each) => each.taken).length);
  const blocked = $derived(planned.some((each) => each.problem));
  const total = $derived(given.files.reduce((sum, { file }) => sum + file.size, 0));
  const failed = $derived(jobs.filter((job) => job.state === 'failed').length);
  const sent = $derived(jobs.filter((job) => job.state === 'done').length);

  /** Reads what is in the folders that would be uploaded to. */
  async function look(to: string): Promise<void> {
    const asked = ++latest;
    looking = true;
    try {
      for (const relative of new Set(given.files.map((each) => each.folder))) {
        const target = [to, relative].filter(Boolean).join('/');
        if (!looked.has(sameName(target))) {
          looked.set(sameName(target), await managers.library.filesIn(target));
        }
      }
      // A folder picked since then is still being read.
      if (asked === latest) existing = new Map(looked);
    } catch (error) {
      problem = (error as Error).message;
      report(error);
    } finally {
      if (asked === latest) looking = false;
    }
  }

  async function start(): Promise<void> {
    const final = settle(planned, choices, existing);
    // By the names the files had, which the two of a Live Photo share.
    const groups = livePhotos(given.files.map(({ file, folder }) => ({ folder, name: file.name })), newId);
    jobs = final.map((each, index) => ({
      ...newJob(each.file, each.name, each.folder, groups[index]),
      replaces: each.replaces,
      state: 'waiting',
      part: 0,
      problem: '',
    }));
    try {
      // One that is there already, from an upload before, is left as it is.
      await managers.library.makeFolders(given.emptyFolders.map((empty) => join(destination, empty)));
    } catch (error) {
      problem = (error as Error).message;
      report(error);
      return;
    }
    await send();
  }

  async function send(): Promise<void> {
    sending = true;
    problem = '';
    stop = new AbortController();
    for (const job of jobs) {
      if (job.state === 'done') continue;
      if (stop.signal.aborted) break;
      job.state = 'sending';
      job.problem = '';
      try {
        await managers.upload.send(job, (part) => (job.part = part), stop.signal);
        job.state = 'done';
      } catch (error) {
        job.state = 'failed';
        job.problem = stop.signal.aborted ? 'Stopped.' : (error as Error).message;
        if (stopsAll(error)) {
          problem = `Upload stopped: ${(error as Error).message}`;
          report(error);
          break;
        }
      }
    }
    sending = false;
  }

  function finish(): void {
    stop.abort();
    close();
  }

  function leaving(event: BeforeUnloadEvent): void {
    if (sending) event.preventDefault();
  }

  onDestroy(() => stop.abort());

  async function listFolders(): Promise<void> {
    try {
      folders = await managers.library.folders();
    } catch (error) {
      report(error);
    }
  }

  void listFolders();
  $effect(() => {
    const to = destination;
    untrack(() => void look(to));
  });
</script>

<svelte:window onbeforeunload={leaving} />

<dialog {@attach (node: HTMLDialogElement) => node.showModal()} oncancel={(event) => { event.preventDefault(); if (!sending) finish(); }}>
  <h2>Upload {many(given.files.length, 'file')} ({size(total)})</h2>
  {#if problem}<p class="warning" role="alert">{problem}</p>{/if}

  {#if !jobs.length}
    <label class="row">
      To
      <select bind:value={destination}>
        <option value="">My files</option>
        {#each folders as each (each)}<option value={each}>{each}</option>{/each}
        {#if folder && !folders.includes(folder)}<option value={folder}>{folder}</option>{/if}
      </select>
    </label>
    {#if taken}
      <div class="row">
        <span>{many(taken, 'name')} already used there.</span>
        <button onclick={() => (choices = choices.map(() => 'both'))}>Keep both for all</button>
        <button onclick={() => (choices = choices.map(() => 'replace'))}>Replace all</button>
      </div>
    {/if}
    <ul class="list">
      {#each planned as each, index (index)}
        <li>
          <div class="row">
            <input type="text" aria-label="Name" bind:value={names[index]}>
            <span class="muted">{size(each.file.size)}{given.files[index].folder ? `, in ${given.files[index].folder}` : ''}</span>
            {#if each.taken}
              <select aria-label="This name is taken" bind:value={choices[index]}>
                <option value="both">Keep both</option>
                <option value="replace">Replace the old one</option>
              </select>
            {/if}
          </div>
          {#if each.problem}<p class="warning">{each.problem}</p>{/if}
        </li>
      {/each}
    </ul>
    <div class="row end">
      <button onclick={finish}>Cancel</button>
      <button class="primary" disabled={looking || blocked} onclick={start}>{looking ? 'Checking…' : 'Upload'}</button>
    </div>
  {:else}
    <p role="status">{sent} of {jobs.length} uploaded{failed ? `, ${failed} not uploaded` : ''}.</p>
    <ul class="list">
      {#each jobs as job (job.id)}
        <li>
          <div class="row spread">
            <span class="name">{job.name}</span>
            {#if job.state === 'sending'}
              <progress value={job.part} max="1">{Math.round(job.part * 100)}%</progress>
            {:else}
              <span class="muted">{job.state === 'done' ? 'Done' : job.state === 'failed' ? job.problem : 'Waiting'}</span>
            {/if}
          </div>
        </li>
      {/each}
    </ul>
    <div class="row end">
      {#if sending}
        <button class="danger" onclick={() => stop.abort()}>Stop</button>
      {:else}
        {#if sent < jobs.length}<button onclick={send}>Try the rest again</button>{/if}
        <button class="primary" onclick={finish}>Close</button>
      {/if}
    </div>
  {/if}
</dialog>

<style>
  dialog { width: min(40rem, 95vw); }
  .list { max-height: 50vh; overflow-y: auto; margin: 0.75rem 0; }
  .list li { padding: 0.35rem 0; }
  input[type="text"] { flex: 1; min-width: 10rem; }
  .name { overflow-wrap: anywhere; }
  .end { justify-content: flex-end; }
</style>
