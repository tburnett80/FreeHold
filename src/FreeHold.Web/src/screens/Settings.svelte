<script lang="ts">
  import type { Theme } from '../accessors/preferences.ts';
  import { sourceOf } from '../engines/about.ts';
  import type { Account } from '../models.ts';
  import type { App } from '../setup.ts';
  import { bytes } from './format.ts';

  let { app, account, encrypted, signOut }: {
    app: App;
    account: Account;
    encrypted: boolean;
    signOut: () => void;
  } = $props();

  const source = sourceOf(__APP_VERSION__, __SOURCE_URL__);

  // svelte-ignore state_referenced_locally
  let theme = $state<Theme>(app.preferences.theme());
</script>

<section class="panel">
  <h2>Storage</h2>
  <dl>
    <dt>Used</dt>
    <dd>{bytes(account.usedBytes)}{account.limitBytes === null ? '' : ` of ${bytes(account.limitBytes)}`}</dd>
    <dt>Deleted items</dt>
    <dd>Kept for {account.deletedRetentionDays} days</dd>
  </dl>
</section>

<section class="panel">
  <h2>Encryption</h2>
  <p>
    {#if encrypted}
      On. Your key is held in this tab only, and is removed when you sign out or close it.
    {:else}
      Off. Whoever runs the server can read your data. You can turn encryption on in the iPhone app.
    {/if}
  </p>
</section>

<section class="panel">
  <h2>Appearance</h2>
  <label>Theme
    <select bind:value={theme} onchange={() => app.preferences.setTheme(theme)}>
      <option value="system">System</option>
      <option value="light">Light</option>
      <option value="dark">Dark</option>
    </select>
  </label>
</section>

<section class="panel">
  <h2>About</h2>
  <p>FreeHold is free software under the GNU Affero General Public License, version 3.</p>
  <p class="row">
    <a href="licenses.txt" target="_blank" rel="noopener">Licenses</a>
    <a href={source.url} target="_blank" rel="noopener noreferrer">{source.label}</a>
  </p>
</section>

<button onclick={signOut}>Sign out</button>
