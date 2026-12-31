<script lang="ts">
  import { fields, label, type Field, type Entry } from '../engines/entries.ts';
  import type { EntrySummary, RecordsManager } from '../managers/records.ts';
  import type { RecordKind } from '../models.ts';
  import { many } from './format.ts';

  let { records, kind, encrypted, report }: {
    records: RecordsManager;
    kind: RecordKind;
    encrypted: boolean;
    report: (error: unknown) => void;
  } = $props();

  const what = $derived(kind === 'contacts' ? 'contact' : 'calendar entry');
  let entries = $state.raw<EntrySummary[]>([]);
  let loading = $state(true);
  let search = $state('');
  let openedId = $state('');
  let opened = $state.raw<{ entry: Entry; json: string } | null>(null);
  let problem = $state('');

  const found = $derived(entries.filter((e) => e.name.toLowerCase().includes(search.trim().toLowerCase())));

  async function load(): Promise<void> {
    loading = true;
    try {
      await records.list(kind, (list) => (entries = list));
    } catch (error) {
      report(error);
    } finally {
      loading = false;
    }
  }

  async function replace(entry: EntrySummary, input: HTMLInputElement): Promise<void> {
    const file = input.files?.[0];
    input.value = '';
    if (!file || !confirm(`Replace "${entry.name}" with what is in ${file.name}?\n\nThe old version is kept in Recently deleted on your phone.`)) return;
    try {
      await records.replaceContact(entry, new Uint8Array(await file.arrayBuffer()));
      openedId = '';
      await load();
    } catch (error) {
      report(error);
    }
  }

  async function open(entry: EntrySummary): Promise<void> {
    if (openedId === entry.id) {
      openedId = '';
      return;
    }
    openedId = entry.id;
    opened = null;
    problem = entry.problem ?? '';
    if (problem) return;
    try {
      const result = await records.open(kind, entry);
      if (openedId === entry.id) opened = result;
    } catch (error) {
      problem = (error as Error).message;
    }
  }

  /** The picture of a contact, as the address of an image. */
  const photo = (entry: Entry) => (typeof entry.photo === 'string' ? `data:image/jpeg;base64,${entry.photo}` : null);

  void load();
</script>

<nav class="path" aria-label="Folder">
  <a href="#files">My files</a>
  <span aria-hidden="true">›</span>
  <a href="#{kind}" aria-current="page">{kind === 'contacts' ? 'Contacts' : 'Calendar'}</a>
</nav>

<div class="row spread bar">
  <span class="muted">
    {loading ? 'Loading…' : many(found.length, kind === 'contacts' ? 'contact' : 'event') + (encrypted ? ', decrypted in this browser' : '')}
  </span>
  <span class="row">
    <input type="search" placeholder="Search by name" aria-label="Search by name" bind:value={search}>
    <button disabled={loading} onclick={load}>Refresh</button>
  </span>
</div>

{#if !loading && !entries.length}
  <p class="muted">No {kind === 'contacts' ? 'contacts' : 'calendar entries'} are backed up yet.</p>
{/if}

<ul class="list">
  {#each found as entry (entry.id)}
    <li>
      <button class="entry" aria-expanded={openedId === entry.id} onclick={() => open(entry)}>
        <span aria-hidden="true">{openedId === entry.id ? '▾' : '▸'}</span> {entry.name}
      </button>
      {#if openedId === entry.id}
        <section class="panel">
          {#if problem}
            <p class="warning" role="alert">{problem}</p>
          {:else if !opened}
            <p class="muted">Opening this {what}…</p>
          {:else}
            {#if photo(opened.entry)}<img src={photo(opened.entry)} alt="" width="96">{/if}
            {@render list(fields(opened.entry))}
            {#if kind === 'contacts'}
              {const json = $derived(opened.json)}
              <div class="row actions">
                <button onclick={() => records.download(entry, json).catch(report)}>Download</button>
                <label>
                  Replace with a changed file
                  <input type="file" accept=".json,application/json" onchange={(event) => replace(entry, event.currentTarget)}>
                </label>
              </div>
            {/if}
            <details>
              <summary>{label('file')} (JSON)</summary>
              <pre>{opened.json}</pre>
            </details>
          {/if}
        </section>
      {/if}
    </li>
  {/each}
</ul>

{#snippet list(shown: Field[])}
  <dl>
    <!-- Two phone numbers may share a label, so they are told apart by place. -->
    {#each shown as field, place (place)}
      <dt>{field.label}</dt>
      <dd>{#if typeof field.value === 'string'}{field.value}{:else}{@render list(field.value)}{/if}</dd>
    {/each}
  </dl>
{/snippet}

<style>
  .bar { margin-bottom: 0.75rem; }
  .entry { display: block; width: 100%; border: 0; background: none; text-align: left; padding: 0.5rem 0.25rem; }
  img { border-radius: 50%; margin-bottom: 0.5rem; }
  pre { overflow-x: auto; font-size: 0.8rem; }
  details { margin-top: 0.75rem; }
  .actions { margin-top: 0.75rem; }
</style>
