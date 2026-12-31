<script lang="ts">
  import { SignedOutError } from '../accessors/server.ts';
  import type { Vault } from '../engines/vault.ts';
  import type { Account } from '../models.ts';
  import type { App } from '../setup.ts';
  import Library from './Library.svelte';
  import Records from './Records.svelte';
  import Settings from './Settings.svelte';

  let { app, account, vault, signOut, signedOut }: {
    app: App;
    account: Account;
    vault: Vault;
    signOut: () => void;
    signedOut: () => void;
  } = $props();

  const pages = [
    ['library', 'Library'],
    ['deleted', 'Recently deleted'],
    ['settings', 'Settings'],
  ] as const;
  type Page = (typeof pages)[number][0] | 'contacts' | 'events';

  // svelte-ignore state_referenced_locally
  const managers = app.managers(vault);
  let address = $state(location.hash);
  const page = $derived(pageOf(address));
  const folder = $derived(folderOf(address));
  let working = $state('');
  let problem = $state('');

  /** Such as "#library/2026/12". */
  function pageOf(hash: string): Page {
    const name = hash.slice(1).split('/')[0];
    return name === 'contacts' || name === 'events' ? name : (pages.find(([id]) => id === name)?.[0] ?? 'library');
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

<svelte:window onhashchange={() => (address = location.hash)} />

<header>
  <a class="brand" href="#library"><img src="/favicon.ico" alt="" width="28" height="28"> FreeHold</a>
  <nav>
    {#each pages as [id, name] (id)}
      <a href="#{id}" aria-current={page === id ? 'page' : undefined}>{name}</a>
    {/each}
  </nav>
  <button onclick={signOut}>Sign out</button>
</header>

<main>
  {#if problem}<p class="warning" role="alert">{problem}</p>{/if}
  {#if working}<p class="working" role="status">{working}</p>{/if}

  {#if page === 'library' || page === 'deleted'}
    <!-- Made anew for each folder, so nothing of one is left in another. -->
    {#key `${page}/${folder}`}
      <Library {app} {managers} {folder} {account} bin={page === 'deleted'} busy={working !== ''} {run} {report} />
    {/key}
  {:else if page === 'contacts' || page === 'events'}
    {#key page}
      <Records records={managers.records} kind={page} encrypted={vault.identity !== null} {report} />
    {/key}
  {:else}
    <Settings {app} {account} encrypted={vault.identity !== null} {signOut} />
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
