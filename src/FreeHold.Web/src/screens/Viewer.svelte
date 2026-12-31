<script lang="ts">
  import { onDestroy } from 'svelte';
  import type { Opened } from '../accessors/output.ts';
  import { isImage, isVideo, shown, type Item } from '../engines/library.ts';
  import type { TransferManager } from '../managers/transfer.ts';
  import type { LibraryFile } from '../models.ts';
  import { bytes, when } from './format.ts';

  let { transfer, streams, item, bin, busy, previous, next, close, download, remove, recover, erase }: {
    transfer: TransferManager;
    streams: boolean;
    item: Item;
    bin: boolean;
    busy: boolean;
    previous: (() => void) | null;
    next: (() => void) | null;
    close: () => void;
    download: (files: LibraryFile[]) => void;
    remove: () => void;
    recover: () => void;
    erase: () => void;
  } = $props();

  // The viewer is made anew for each item, so these do not change under it.
  // svelte-ignore state_referenced_locally
  const file = shown(item);
  let opened = $state.raw<Opened | null>(null);
  let problem = $state('');
  let gone = false;

  async function load(): Promise<void> {
    if (file.unreadable) {
      problem = 'This cannot be opened with your key.';
      return;
    }
    if (!isImage(file) && !isVideo(file)) return;
    try {
      const result = await (isVideo(file) ? transfer.video(file) : transfer.picture(file));
      if (gone) result.close();
      else opened = result;
    } catch (error) {
      problem = (error as Error).message;
    }
  }

  onDestroy(() => {
    gone = true;
    opened?.close();
  });

  const show = (node: HTMLDialogElement) => node.showModal();

  function key(event: KeyboardEvent): void {
    if (event.target instanceof HTMLVideoElement) return;
    if (event.key === 'ArrowLeft') previous?.();
    if (event.key === 'ArrowRight') next?.();
  }

  void load();
</script>

<dialog {@attach show} onclose={close} onkeydown={key}>
  <div class="row spread">
    <strong>{file.name}</strong>
    <button onclick={close}>Close</button>
  </div>

  <div class="stage">
    <button class="arrow" disabled={!previous} onclick={() => previous?.()} aria-label="Previous">‹</button>
    <div class="content">
      {#if problem}
        <p class="warning" role="alert">{problem}</p>
      {:else if !isImage(file) && !isVideo(file)}
        <p class="muted">No preview for this kind of file. Download it to open it.</p>
      {:else if !opened}
        <p class="muted">{isVideo(file) && !streams ? 'Downloading the video…' : 'Opening…'}</p>
      {:else if isVideo(file)}
        <!-- svelte-ignore a11y_media_has_caption, a11y_autoplay -->
        <video src={opened.url} controls autoplay playsinline
          onerror={() => (problem = 'This browser cannot play this video. Download it instead.')}></video>
      {:else}
        <img src={opened.url} alt={file.name} onerror={() => (problem = 'This browser cannot show this picture. Download it instead.')}>
      {/if}
    </div>
    <button class="arrow" disabled={!next} onclick={() => next?.()} aria-label="Next">›</button>
  </div>

  <dl>
    <dt>Taken</dt><dd>{when(file.takenAt)}</dd>
    <dt>Size</dt><dd>{bytes(item.files[0].sizeBytes)}</dd>
    <dt>Folder</dt><dd>{file.folder}</dd>
  </dl>

  <div class="row actions">
    {#if bin}
      <button class="primary" disabled={busy} onclick={recover}>Recover</button>
      <button class="danger" disabled={busy} onclick={erase}>Erase for good</button>
    {:else}
      <button class="primary" disabled={busy || item.files[0].unreadable} onclick={() => download([item.files[0]])}>Download original</button>
      {#if item.files.length > 1}
        <button disabled={busy} onclick={() => download(item.files)}>Download all {item.files.length} files</button>
      {/if}
      <button class="danger" disabled={busy} onclick={remove}>Delete</button>
    {/if}
  </div>
</dialog>

<style>
  dialog { width: min(64rem, 100vw - 1rem); background: var(--panel); color: var(--text); border: 1px solid var(--line); border-radius: 8px; padding: 1rem; }
  dialog::backdrop { background: rgb(0 0 0 / 0.75); }
  .stage { display: flex; gap: 0.5rem; align-items: center; margin: 0.75rem 0; }
  .content { flex: 1; min-width: 0; min-height: 12rem; display: flex; align-items: center; justify-content: center; }
  img, video { max-width: 100%; max-height: 65vh; }
  .arrow { font-size: 1.5rem; }
  .actions { margin-top: 0.75rem; }
</style>
