<script lang="ts">
  import { untrack } from 'svelte';

  export interface Question {
    title: string;
    message?: string;
    /** Something to pick from a list before answering. */
    pick?: { label: string; options: { value: string; label: string }[]; value: string };
    buttons: { value: string; label: string; kind?: 'primary' | 'danger' }[];
    answer: (button: string | null, picked: string) => void;
  }

  let { question }: { question: Question } = $props();
  let value = $state(untrack(() => question.pick?.value ?? ''));
</script>

<dialog {@attach (node: HTMLDialogElement) => node.showModal()} oncancel={() => question.answer(null, value)}>
  <h2>{question.title}</h2>
  {#if question.message}<p>{question.message}</p>{/if}
  {#if question.pick}
    <label class="row">
      {question.pick.label}
      <select bind:value>
        {#each question.pick.options as option (option.value)}
          <option value={option.value}>{option.label}</option>
        {/each}
      </select>
    </label>
  {/if}
  <div class="row end">
    <button onclick={() => question.answer(null, value)}>Cancel</button>
    {#each question.buttons as button (button.value)}
      <button class={button.kind} onclick={() => question.answer(button.value, value)}>{button.label}</button>
    {/each}
  </div>
</dialog>

<style>
  p { max-width: 34rem; }
  .end { justify-content: flex-end; margin-top: 1rem; }
  select { max-width: 100%; }
</style>
