<script lang="ts">
  import { SignedOutError } from '../accessors/server.ts';
  import {
    actionFor, formLimit, known, limitForm, person, removalWarning, waiting, type LimitChoice,
  } from '../engines/admin.ts';
  import type { AdminManager, ServerState } from '../managers/admin.ts';
  import type { AdminUser, Limits } from '../models.ts';
  import Dialog, { type Question } from './Dialog.svelte';
  import { bytes } from './format.ts';

  let { admin, signedOut }: { admin: AdminManager; signedOut: () => void } = $props();

  interface Form {
    title: string;
    id: string | null;
    storage: { choice: LimitChoice; gigabytes: number | null };
    file: { choice: LimitChoice; gigabytes: number | null };
    problem: string;
  }

  let server = $state.raw<ServerState | null>(null);
  let problem = $state('');
  let form = $state<Form | null>(null);
  let question = $state.raw<Question | null>(null);

  const overview = $derived(server?.overview);
  const requests = $derived(waiting(server?.users ?? []));

  /** A limit as stored: null for the default, -1 for none. */
  const limitText = (limit: number | null) => (limit === null ? 'Default' : limit < 0 ? 'No limit' : bytes(limit));
  /** A limit in effect: null for none. */
  const inEffect = (limit: number | null) => (limit === null ? 'no limit' : bytes(limit));

  async function run(action: () => Promise<void>): Promise<void> {
    problem = '';
    try {
      await action();
    } catch (error) {
      if (error instanceof SignedOutError) signedOut();
      else problem = (error as Error).message;
    }
  }

  const load = () => run(async () => { server = await admin.load(); });

  const change = (action: () => Promise<void>) => run(async () => {
    await action();
    server = await admin.load();
  });

  function remove(user: AdminUser): void {
    question = {
      title: `Remove ${person(user)}?`,
      message: removalWarning(overview!.removedRetentionDays),
      buttons: [{ value: 'remove', label: 'Remove', kind: 'danger' }],
      answer: (button) => {
        question = null;
        if (button) void change(() => admin.set(user.id, 'remove'));
      },
    };
  }

  function edit(title: string, id: string | null, limits: Limits): void {
    form = {
      title, id,
      storage: limitForm(limits.storageLimitBytes), file: limitForm(limits.fileLimitBytes),
      problem: '',
    };
  }

  function save(event: SubmitEvent): void {
    event.preventDefault();
    const { id, storage, file } = form!;
    let limits: Limits;
    try {
      limits = {
        storageLimitBytes: formLimit(storage.choice, storage.gigabytes),
        fileLimitBytes: formLimit(file.choice, file.gigabytes),
      };
    } catch (error) {
      // The dialog stays open and says so there.
      form!.problem = (error as Error).message;
      return;
    }
    form = null;
    void change(() => admin.setLimits(id, limits));
  }

  void load();
</script>

{#if problem}<p class="warning message" role="alert">{problem}</p>{/if}

{#if overview}
  <section class="panel">
    <div class="row spread">
      <h2>Server</h2>
      <button onclick={load}>Refresh</button>
    </div>
    {#if overview.diskFull}<p class="warning">The disk is full. Uploads are being refused.</p>{/if}
    <dl class="cards">
      {#each [
        ['Disk free', `${bytes(overview.diskFreeBytes)} of ${bytes(overview.diskTotalBytes)}`],
        ['Stored', bytes(overview.usedBytes)],
        ['Files', String(overview.files)],
        ['Users', String(overview.users)],
        ['Waiting', String(overview.pendingUsers)],
        ['Near their limit', String(overview.usersAtLimit)],
        ['Server version', overview.version],
      ] as [term, value] (term)}
        <div><dt>{term}</dt><dd>{value}</dd></div>
      {/each}
    </dl>
  </section>

  <section class="panel">
    <h2>Access requests</h2>
    {#if requests.length === 0}
      <p class="muted">Nobody is waiting.</p>
    {:else}
      <ul class="list">
        {#each requests as user (user.id)}
          <li class="row spread">
            <span>
              {person(user)}
              {#if user.email && user.email !== person(user)}<span class="muted">{user.email}</span>{/if}
            </span>
            <span class="row">
              <button class="primary" onclick={() => change(() => admin.set(user.id, 'approve'))}>Approve</button>
              <button onclick={() => change(() => admin.set(user.id, 'decline'))}>Decline</button>
            </span>
          </li>
        {/each}
      </ul>
    {/if}
  </section>

  <section class="panel">
    <h2>Users</h2>
    <div class="scroll">
      <table>
        <thead>
          <tr><th>Person</th><th>Status</th><th>Files</th><th>In use</th><th>Total limit</th><th>File limit</th><th></th></tr>
        </thead>
        <tbody>
          {#each known(server!.users) as user (user.id)}
            <tr>
              <td>
                {person(user)}
                {#if user.email && user.email !== person(user)}<div class="muted">{user.email}</div>{/if}
              </td>
              <td>
                {user.isAdmin ? 'admin' : user.status}
                {#if user.encrypted}<div class="muted">encrypted</div>{/if}
                {#if user.eraseAt}<div class="muted">erased {new Date(user.eraseAt).toLocaleDateString()}</div>{/if}
              </td>
              <td>{user.files}</td>
              <td>{bytes(user.usedBytes)}</td>
              <td>{limitText(user.storageLimitBytes)}</td>
              <td>{limitText(user.fileLimitBytes)}</td>
              <td>
                <div class="row end">
                  <button onclick={() => edit(`Limits for ${person(user)}`, user.id, user)}>Limits</button>
                  {#if actionFor(user) === 'approve'}
                    <button onclick={() => change(() => admin.set(user.id, 'approve'))}>Approve</button>
                  {:else if actionFor(user) === 'remove'}
                    <button class="danger" onclick={() => remove(user)}>Remove</button>
                  {/if}
                </div>
              </td>
            </tr>
          {/each}
        </tbody>
      </table>
    </div>
    <p class="muted">Only amounts are shown. An admin never sees people's files or their names.</p>
  </section>

  <section class="panel">
    <h2>Limits for everyone</h2>
    <p class="muted">{inEffect(overview.storageLimitBytes)} per user, {inEffect(overview.fileLimitBytes)} per file.</p>
    <!-- What an admin has set, not what is in effect: saving it unchanged must change nothing. -->
    <button onclick={() => edit('Limits for everyone', null, overview.setLimits)}>Change</button>
  </section>
{:else if !problem}
  <p class="muted">Loading…</p>
{/if}

{#if question}<Dialog {question} />{/if}

{#if form}
  <dialog {@attach (node: HTMLDialogElement) => node.showModal()} oncancel={() => (form = null)}>
    <form novalidate onsubmit={save}>
      <h2>{form.title}</h2>
      {#if form.problem}<p class="warning" role="alert">{form.problem}</p>{/if}
      {#each [['Total per user', 'storage', form.storage], ['One file', 'file', form.file]] as const as [legend, name, limit] (name)}
        <fieldset>
          <legend>{legend}</legend>
          <label><input type="radio" {name} value="default" bind:group={limit.choice}> Default</label>
          <label><input type="radio" {name} value="off" bind:group={limit.choice}> No limit</label>
          <label>
            <input type="radio" {name} value="set" bind:group={limit.choice} aria-label="A size of">
            <input type="number" min="0" step="any" bind:value={limit.gigabytes} aria-label="{legend} in GB"> GB
          </label>
        </fieldset>
      {/each}
      <div class="row end">
        <button type="button" onclick={() => (form = null)}>Cancel</button>
        <button class="primary">Save</button>
      </div>
    </form>
  </dialog>
{/if}

<style>
  .message { position: sticky; top: 0.5rem; z-index: 3; }
  .cards { grid-template-columns: repeat(auto-fit, minmax(9rem, 1fr)); gap: 0.5rem; margin-top: 0.5rem; }
  .cards div { border: 1px solid var(--line); border-radius: 6px; padding: 0.5rem 0.75rem; }
  .cards dt { font-size: 0.85rem; }
  .cards dd { font-size: 1.15rem; }
  .scroll { overflow-x: auto; }
  table { width: 100%; border-collapse: collapse; }
  th, td { text-align: left; padding: 0.4rem 0.5rem; border-bottom: 1px solid var(--line); vertical-align: top; }
  th { color: var(--muted); font-weight: 600; font-size: 0.85rem; }
  .end { justify-content: flex-end; }
  dialog { min-width: 18rem; }
  fieldset { border: 1px solid var(--line); border-radius: 6px; margin: 0 0 0.75rem; }
  fieldset label { display: block; margin: 0.25rem 0; }
  input[type="number"] { width: 7rem; }
</style>
