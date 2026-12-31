<script lang="ts">
  import { kindOf } from '../engines/fileKind.ts';
  import type { LibraryManager } from '../managers/library.ts';
  import type { LibraryFile } from '../models.ts';
  import FileIcon from './FileIcon.svelte';

  let { library, file }: { library: LibraryManager; file: LibraryFile } = $props();
  // Null once it is known that there is no picture.
  let url = $state<string | null | undefined>(undefined);

  // Asked for only when it comes near the screen.
  function near(node: HTMLElement) {
    const observer = new IntersectionObserver(
      async ([entry]) => {
        if (!entry.isIntersecting) return;
        observer.disconnect();
        url = await library.thumbnail(file);
      },
      { rootMargin: '300px' },
    );
    observer.observe(node);
    return () => observer.disconnect();
  }
</script>

<span class="frame" {@attach near}>
  {#if url}
    <!-- A page reads from its top, so that is the part of it a square tile keeps. -->
    <img class={{ page: kindOf(file.name, file.contentType) === 'pdf' }} src={url} alt={file.name} draggable="false">
  {:else}
    {#if url === null}<FileIcon kind={kindOf(file.name, file.contentType)} />{/if}
    <span class="name">{file.name}</span>
  {/if}
</span>

<style>
  .frame { display: flex; flex-direction: column; gap: 0.4rem; width: 100%; height: 100%; align-items: center; justify-content: center; }
  img { width: 100%; height: 100%; object-fit: cover; }
  img.page { object-position: top; }
  .name { max-width: 100%; max-height: 2.6rem; overflow: hidden; padding: 0 0.25rem; line-height: 1.3; font-size: 0.75rem; overflow-wrap: anywhere; color: var(--muted); text-align: center; }
</style>
