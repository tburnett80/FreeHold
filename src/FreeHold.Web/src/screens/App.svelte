<script lang="ts">
  import type { Session } from '../managers/session.ts';
  import type { App } from '../setup.ts';
  import Shell from './Shell.svelte';
  import Unlock from './Unlock.svelte';

  let { app }: { app: App } = $props();
  let session = $state.raw<Session | null>(null);
  let problem = $state('');

  async function start(): Promise<void> {
    problem = '';
    try {
      session = await app.session.start();
    } catch (error) {
      problem = (error as Error).message;
      session = { state: 'signed-out' };
    }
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

{#if session?.state === 'ready'}
  <Shell
    {app}
    account={session.account}
    vault={session.vault}
    signOut={() => run(() => app.session.signOut())}
    signedOut={() => void start()}
  />
{:else}
  <main class="start">
    <img src="/favicon.ico" alt="" width="64" height="64">
    <h1>FreeHold</h1>
    {#if problem}<p class="warning" role="alert">{problem}</p>{/if}
    {#if session?.state === 'signed-out'}
      <p class="muted">Your photos and files, on your own server.</p>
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
    {:else}
      <p class="muted">Loading…</p>
    {/if}
  </main>
{/if}

<style>
  .start { display: flex; flex-direction: column; align-items: center; gap: 0.75rem; max-width: 28rem; padding-top: 4rem; text-align: center; }
</style>
