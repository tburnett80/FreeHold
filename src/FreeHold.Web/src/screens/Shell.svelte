<script lang="ts">
  import { SignedOutError } from '../accessors/server.ts';
  import type { Chosen } from '../accessors/chosen.ts';
  import type { Vault } from '../engines/vault.ts';
  import type { Account } from '../models.ts';
  import type { App } from '../setup.ts';
  import Admin from './Admin.svelte';
  import Library from './Library.svelte';
  import Records from './Records.svelte';
  import Settings from './Settings.svelte';
  import Upload from './Upload.svelte';

  let { app, account, vault, signOut, signedOut }: {
    app: App;
    account: Account;
    vault: Vault;
    signOut: () => void;
    signedOut: () => void;
  } = $props();

  const pages = [
    ['files', 'My files'],
    ['deleted', 'Recently deleted'],
    ['settings', 'Settings'],
  ] as const;
  type Page = (typeof pages)[number][0] | 'library' | 'contacts' | 'events' | 'admin';

  // svelte-ignore state_referenced_locally
  const managers = app.managers(vault);
  let address = $state(location.hash);
  const page = $derived(pageOf(address));
  const folder = $derived(folderOf(address));
  let working = $state('');
  let problem = $state('');
  let uploading = $state.raw<{ chosen: Chosen; folder: string } | null>(null);
  /** Changes after an upload, so the folder is read again. */
  let uploads = $state(0);

  /** The pages reached from "My files", which is the top. */
  const within: Page[] = ['library', 'contacts', 'events'];

  /** Such as "#library/2026/12". */
  function pageOf(hash: string): Page {
    const name = hash.slice(1).split('/')[0];
    return within.includes(name as Page) || name === 'admin' ? name as Page : (pages.find(([id]) => id === name)?.[0] ?? 'files');
  }

  function folderOf(hash: string): string {
    const [name, ...parts] = hash.slice(1).split('/');
    if (name !== 'library') return '';
    try {
      return parts.filter(Boolean).map(decodeURIComponent).join('/');
    } catch {
      return '';
    }
  }

  function report(error: unknown): void {
    if (error instanceof SignedOutError) signedOut();
    else problem = (error as Error).message;
  }

  /** Runs one action at a time, saying what it is doing. */
  async function run(doing: string, action: () => Promise<void>): Promise<void> {
    working = doing;
    problem = '';
    try {
      await action();
    } catch (error) {
      report(error);
    } finally {
      working = '';
    }
  }
</script>

<!-- A message is about the page it came up on. -->
<svelte:window onhashchange={() => { address = location.hash; problem = ''; }} />

<header>
  <a class="brand" href="#files"><img src="/favicon.ico" alt="" width="28" height="28"> FreeHold</a>
  <nav>
    {#each pages as [id, name] (id)}
      <a href="#{id}" aria-current={page === id || (id === 'files' && within.includes(page)) ? 'page' : undefined}>{name}</a>
    {/each}
    {#if account.isAdmin}
      <a href="#admin" aria-current={page === 'admin' ? 'page' : undefined}>Admin</a>
    {/if}
  </nav>
  <button onclick={signOut}>Sign out</button>
</header>

<main>
  {#if problem}<p class="warning" role="alert">{problem}</p>{/if}
  {#if working}<p class="working" role="status">{working}</p>{/if}

  {#if page === 'files' || page === 'library' || page === 'deleted'}
    <!-- Made anew for each folder, so nothing of one is left in another. -->
    {#key `${page}/${folder}/${uploads}`}
      <Library
        {app} {managers} {folder} {account} root={page === 'files'} bin={page === 'deleted'}
        busy={working !== '' || uploading !== null}
        {run} {report} upload={(chosen) => (uploading ??= { chosen, folder })}
      />
    {/key}
  {:else if page === 'contacts' || page === 'events'}
    {#key page}
      <Records records={managers.records} kind={page} encrypted={vault.identity !== null} {report} />
    {/key}
  {:else if page === 'admin'}
    <Admin admin={app.admin} {signedOut} />
  {:else}
    <Settings {app} {account} encrypted={vault.identity !== null} {signOut} />
  {/if}
  {#if uploading}
    <Upload
      {managers} chosen={uploading.chosen} folder={uploading.folder} {report}
      close={() => { uploading = null; uploads++; }}
    />
  {/if}
</main>

<style>
  header { display: flex; flex-wrap: wrap; gap: 0.75rem 1.25rem; align-items: center; padding: 0.6rem 1rem; border-bottom: 1px solid var(--line); background: var(--panel); }
  .brand { display: flex; gap: 0.5rem; align-items: center; font-weight: 700; font-size: 1.1rem; color: inherit; text-decoration: none; }
  nav { display: flex; flex-wrap: wrap; gap: 0.25rem; flex: 1; }
  nav a { padding: 0.25rem 0.7rem; border-radius: 6px; color: var(--muted); text-decoration: none; }
  nav a[aria-current] { background: var(--page); color: var(--text); font-weight: 600; }
  @media (max-width: 40rem) {
    header { justify-content: space-between; }
    nav { order: 1; flex-basis: 100%; }
  }
  .working { position: sticky; top: 0.5rem; z-index: 3; background: var(--panel); border: 1px solid var(--accent); border-radius: 6px; padding: 0.5rem 0.75rem; }
</style>
