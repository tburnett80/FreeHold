<script lang="ts">
  import type { LibraryManager } from '../managers/library.ts';
  import type { LibraryFile } from '../models.ts';

  let { library, file }: { library: LibraryManager; file: LibraryFile } = $props();
  let url = $state<string | null>(null);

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

<span {@attach near}>
  {#if url}
    <img src={url} alt={file.name}>
  {:else}
    <span class="name">{file.name}</span>
  {/if}
</span>

<style>
  span { display: flex; width: 100%; height: 100%; align-items: center; justify-content: center; }
  img { width: 100%; height: 100%; object-fit: cover; }
  .name { padding: 0.25rem; font-size: 0.75rem; overflow-wrap: anywhere; color: var(--muted); text-align: center; }
</style>
