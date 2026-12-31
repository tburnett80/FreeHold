<script lang="ts">
  import { isLocked } from '../engines/keyFile.ts';
  import { utf8 } from '../engines/bytes.ts';

  let { unlock, signOut }: {
    unlock: (backup: Uint8Array, password: string) => Promise<void>;
    signOut: () => void;
  } = $props();

  let file = $state.raw<Uint8Array | null>(null);
  let pasted = $state('');
  let password = $state('');
  let problem = $state('');
  let busy = $state(false);

  const backup = $derived(file ?? (pasted.trim() ? utf8(pasted.trim()) : null));
  const needsPassword = $derived(backup !== null && isLocked(backup));

  async function choose(event: Event): Promise<void> {
    const chosen = (event.currentTarget as HTMLInputElement).files?.[0];
    // A key file is tiny. Anything large is something else.
    file = chosen && chosen.size <= 64 * 1024 ? new Uint8Array(await chosen.arrayBuffer()) : null;
    problem = chosen && !file ? 'That is not a key file.' : '';
  }

  async function open(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (!backup) return;
    busy = true;
    problem = '';
    try {
      await unlock(backup, password);
    } catch (error) {
      problem = (error as Error).message;
    } finally {
      busy = false;
    }
  }
</script>

<h2>Open your key</h2>
<p class="muted">
  Your backup is encrypted. Choose the key file you saved from your phone. It is read in this browser and never sent to
  the server.
</p>
<form onsubmit={open}>
  <label>Key file <input type="file" onchange={choose}></label>
  <label>Or paste the key <textarea rows="3" bind:value={pasted} disabled={file !== null} spellcheck="false" autocomplete="off"></textarea></label>
  {#if needsPassword}
    <label>Password of the key file <input type="password" bind:value={password} autocomplete="off"></label>
  {/if}
  {#if problem}<p class="warning" role="alert">{problem}</p>{/if}
  <div class="row">
    <button class="primary" disabled={!backup || busy}>{busy ? 'Opening…' : 'Open'}</button>
    <button type="button" onclick={signOut}>Sign out</button>
  </div>
</form>

<style>
  form { display: flex; flex-direction: column; gap: 0.75rem; width: 100%; text-align: left; }
  label { display: flex; flex-direction: column; gap: 0.25rem; }
  textarea { resize: vertical; font-family: ui-monospace, monospace; }
  .row { justify-content: center; }
</style>
