<script lang="ts">
  import type { Session } from '../managers/session.ts';
  import type { App } from '../setup.ts';
  import Admin from './Admin.svelte';
  import Shell from './Shell.svelte';
  import Unlock from './Unlock.svelte';

  let { app }: { app: App } = $props();
  let session = $state.raw<Session | null>(null);
  let problem = $state('');
  let address = $state(location.hash);
  /** An admin who has not opened a key can still run the server. */
  const administering = $derived(session?.state === 'locked' && session.account.isAdmin && address === '#admin');
  // svelte-ignore state_referenced_locally
  let theme = $state(app.preferences.theme());

  async function start(): Promise<void> {
    problem = '';
    try {
      session = await app.session.start();
    } catch (error) {
      problem = (error as Error).message;
      session = { state: 'signed-out' };
    }
  }

  async function signedOut(): Promise<void> {
    await start();
    if (session?.state === 'signed-out') problem ||= 'Your sign-in ran out. Sign in again.';
  }

  async function run(action: () => Promise<void>): Promise<void> {
    problem = '';
    try {
      await action();
    } catch (error) {
      problem = (error as Error).message;
    }
  }

  const refusals = {
    pending: 'An admin has not approved your access yet.',
    declined: 'An admin declined your access.',
    removed: 'An admin removed your access.',
    approved: '',
  };

  void start();
</script>

<svelte:window onhashchange={() => (address = location.hash)} />

{#if session?.state === 'ready'}
  <Shell
    {app}
    account={session.account}
    vault={session.vault}
    signOut={() => run(() => app.session.signOut())}
    signedOut={() => void signedOut()}
  />
{:else if administering}
  <header class="row spread">
    <strong>FreeHold admin</strong>
    <span class="row">
      <label>Theme
        <select bind:value={theme} onchange={() => app.preferences.setTheme(theme)}>
          <option value="system">System</option>
          <option value="light">Light</option>
          <option value="dark">Dark</option>
        </select>
      </label>
      <a href="#library">Your files</a>
      <button onclick={() => run(() => app.session.signOut())}>Sign out</button>
    </span>
  </header>
  <main>
    {#if problem}<p class="warning" role="alert">{problem}</p>{/if}
    <Admin admin={app.admin} signedOut={() => void signedOut()} />
  </main>
{:else}
  <main class="start">
    <img src="/favicon.ico" alt="" width="64" height="64">
    <h1>FreeHold</h1>
    {#if problem}<p class="warning" role="alert">{problem}</p>{/if}
    {#if session?.state === 'signed-out'}
      {#if address === '#admin'}
        <p class="muted">Sign in with an account that is named as an admin in the server's settings.</p>
      {:else}
        <p class="muted">Your photos and files, on your own server.</p>
      {/if}
      <button class="primary" onclick={() => run(() => app.session.signIn())}>Sign in</button>
    {:else if session?.state === 'refused'}
      <p>{refusals[session.account.status]}</p>
      <div class="row">
        <button class="primary" onclick={start}>Check again</button>
        <button onclick={() => run(() => app.session.signOut())}>Sign out</button>
      </div>
    {:else if session?.state === 'locked'}
      <Unlock
        unlock={async (backup, password) => { session = await app.session.unlock(backup, password); }}
        signOut={() => run(() => app.session.signOut())}
      />
      {#if session.account.isAdmin}<a href="#admin">Admin</a>{/if}
    {:else}
      <p class="muted">Loading…</p>
    {/if}
  </main>
{/if}

<style>
  header { padding: 0.6rem 1rem; border-bottom: 1px solid var(--line); background: var(--panel); }
  .start { display: flex; flex-direction: column; align-items: center; gap: 0.75rem; max-width: 28rem; padding-top: 4rem; text-align: center; }
</style>
