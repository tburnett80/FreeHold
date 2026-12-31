<script lang="ts">
  import type { FileKind } from '../engines/fileKind.ts';

  let { kind }: { kind: FileKind } = $props();
</script>

<!-- A sheet of paper, marked with what sort of file it is. -->
<svg class={kind} viewBox="0 0 48 48" aria-hidden="true" data-kind={kind}>
  <path d="M11 4h18l10 10v28a2 2 0 0 1-2 2H11a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2zM29 4v10h10" />
  {#if kind === 'text'}
    <path d="M16 22h16M16 28h16M16 34h10" />
  {:else if kind === 'word'}
    <path class="heavy" d="M16 22h11" />
    <path d="M16 29h16M16 34h16M16 39h10" />
  {:else if kind === 'sheet'}
    <path d="M15 21h18v17H15zM15 27h18M15 32h18M22 21v17" />
  {:else if kind === 'slides'}
    <path d="M14 20h20v15H14zM24 35v5M19 30v-3M24 30v-6M29 30v-4" />
  {:else if kind === 'pdf'}
    <text x="24" y="34">PDF</text>
  {:else if kind === 'archive'}
    <path d="M21 8h3M24 12h3M21 16h3M24 20h3M21 24h3M20 29h8v9h-8zM24 29v4" />
  {:else if kind === 'audio'}
    <path d="M21 35V22l12-3v13" />
    <circle cx="18" cy="35" r="3" />
    <circle cx="30" cy="32" r="3" />
  {:else if kind === 'code'}
    <path d="M19 23l-6 6 6 6M29 23l6 6-6 6M26 21l-4 16" />
  {:else if kind === 'image'}
    <path d="M14 38l8-10 5 6 3-3 5 7z" />
    <circle cx="30" cy="22" r="3" />
  {:else if kind === 'video'}
    <path d="M14 21h20v17H14zM21 25l8 4.5-8 4.5z" />
  {/if}
</svg>

<style>
  svg { width: 45%; max-width: 4rem; flex: none; fill: none; stroke: currentColor; stroke-width: 2; stroke-linecap: round; stroke-linejoin: round; color: var(--muted); }
  .heavy { stroke-width: 4; }
  text { fill: currentColor; stroke: none; font-size: 11px; font-weight: 700; text-anchor: middle; }
  /* Mid tones, which show on the dark page and the light one. */
  .text { color: #8a97a8; }
  .word { color: #4f8fe0; }
  .sheet { color: #35a06a; }
  .slides { color: #d9822b; }
  .pdf { color: #dc5a52; }
  .archive { color: #b59a3c; }
  .audio { color: #a873d6; }
  .code { color: #2fa3ac; }
  .image { color: #4f9fd0; }
  .video { color: #d2689a; }
</style>
