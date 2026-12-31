<script lang="ts">
  import { onDestroy } from 'svelte';
  import type { Opened } from '../accessors/output.ts';
  import { shown, type Item } from '../engines/library.ts';
  import { TEXT_BYTES, viewOf } from '../engines/view.ts';
  import type { Text, TransferManager } from '../managers/transfer.ts';
  import type { LibraryFile } from '../models.ts';
  import { bytes, when } from './format.ts';

  let { transfer, streams, item, bin, busy, previous, next, close, download, remove, recover, erase, previewed }: {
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
    previewed: (file: LibraryFile, picture: Uint8Array<ArrayBuffer>) => void;
  } = $props();

  // The viewer is made anew for each item, so these do not change under it.
  // svelte-ignore state_referenced_locally
  const file = shown(item);
  // Some browsers, such as Chrome on Android, have no PDF viewer of their own. A PDF without a small picture is still
  // fetched there, to make one.
  const viewer = navigator.pdfViewerEnabled;
  const view = viewOf(file) === 'pdf' && !viewer && file.hasThumbnail ? null : viewOf(file);
  let text = $state.raw<Text | null>(null);
  // A PDF opened in a tab of its own keeps its address, so that tab can still save or reload it.
  let inTab = false;
  let opened = $state.raw<Opened | null>(null);
  let problem = $state('');
  let gone = false;

  async function load(): Promise<void> {
    if (file.unreadable) {
      problem = 'This cannot be opened with your key.';
      return;
    }
    if (!view) return;
    try {
      if (view === 'text') {
        text = await transfer.text(file);
        return;
      }
      if (view === 'pdf') {
        const made = await transfer.pdf(file);
        // Also when the viewer has been closed by then: the picture is saved either way.
        void made.preview.then((picture) => picture && previewed(file, picture));
        if (gone) made.close();
        else opened = made;
        return;
      }
      const result = await transfer[view](file);
      if (gone) result.close();
      else opened = result;
    } catch (error) {
      problem = (error as Error).message;
    }
  }

  onDestroy(() => {
    gone = true;
    if (!inTab) opened?.close();
  });

  const show = (node: HTMLDialogElement) => node.showModal();

  function key(event: KeyboardEvent): void {
    if (event.target instanceof HTMLMediaElement) return;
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
      {:else if !view}
        <p class="muted">No preview for this kind of file. Download it to open it.</p>
      {:else if view === 'text' && text}
        {#if text.text === null}
          <p class="muted">This file does not hold text. Download it to open it.</p>
        {:else}
          <div class="page">
            {#if text.cut}
              <p class="warning">Only the first {bytes(TEXT_BYTES)} is shown. Download the file to read all of it.</p>
            {/if}
            <!-- Text only, never markup: what is in the file must not run in this page. -->
            <pre>{text.text}</pre>
          </div>
        {/if}
      {:else if !opened}
        <p class="muted">{view === 'video' && !streams ? 'Downloading the video…' : 'Opening…'}</p>
      {:else if view === 'video'}
        <!-- svelte-ignore a11y_media_has_caption, a11y_autoplay -->
        <video src={opened.url} controls autoplay playsinline
          onerror={() => (problem = 'This browser cannot play this video. Download it instead.')}></video>
      {:else if view === 'audio'}
        <audio src={opened.url} controls
          onerror={() => (problem = 'This browser cannot play this audio. Download it instead.')}></audio>
      {:else if view === 'pdf' && !viewer}
        <p class="muted">This browser has no PDF viewer. Download it to open it.</p>
      {:else if view === 'pdf'}
        <a class="open" href={opened.url} target="_blank" rel="noopener" onclick={() => (inTab = true)}>Open PDF in a new tab</a>
      {:else}
        <img src={opened.url} alt={file.name} onerror={() => (problem = 'This browser cannot show this picture. Download it instead.')}>
      {/if}
    </div>
    <button class="arrow" disabled={!next} onclick={() => next?.()} aria-label="Next">›</button>
  </div>

  <dl>
    <dt>Taken</dt><dd>{when(file.takenAt)}</dd>
    <dt>Size</dt><dd>{bytes(item.files[0].sizeBytes)}</dd>
    <dt>Folder</dt><dd>{file.folder || 'My files'}</dd>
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
  audio { width: 100%; }
  .page { width: 100%; min-width: 0; }
  pre { max-height: 60vh; overflow: auto; margin: 0; padding: 0.75rem; border: 1px solid var(--line); border-radius: 6px; font: 13px/1.45 ui-monospace, monospace; white-space: pre-wrap; overflow-wrap: anywhere; }
  .open { background: var(--accent); color: var(--accent-text); border-radius: 6px; padding: 0.5rem 1rem; text-decoration: none; }
  .arrow { font-size: 1.5rem; }
  .actions { margin-top: 0.75rem; }
</style>
