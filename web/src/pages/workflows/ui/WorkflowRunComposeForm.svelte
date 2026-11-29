<!-- Compose form for starting a new workflow run inside WorkflowRunsDrawer. -->
<script lang="ts">
  import Play from '@lucide/svelte/icons/play';
  import { Button } from '@/shared/ui/button';

  interface Props {
    workflowFiles: string[];
    workflowPath: string;
    taskKey: string;
    taskTitle: string;
    taskBody: string;
    canSubmit: boolean;
    onSubmit: () => void;
  }

  let {
    workflowFiles,
    workflowPath = $bindable(),
    taskKey = $bindable(),
    taskTitle = $bindable(),
    taskBody = $bindable(),
    canSubmit,
    onSubmit
  }: Props = $props();
</script>

<form
  class="mx-2 mb-2 flex max-h-[60%] flex-col gap-3 overflow-y-auto rounded-xl bg-foreground/8 p-3"
  onsubmit={(event) => {
    event.preventDefault();
    onSubmit();
  }}
>
  {#if workflowFiles.length === 0}
    <p class="text-sm text-muted-foreground">
      This project has no workflows yet. Ask an agent to write one in <code>.assembly/workflows/</code>.
    </p>
  {:else}
    <label class="flex min-w-0 flex-col gap-1 text-xs text-muted-foreground">
      Workflow
      <select
        bind:value={workflowPath}
        class="h-8 min-w-0 rounded-lg border border-input bg-background px-2 text-sm text-foreground outline-none focus-visible:border-ring"
      >
        {#each workflowFiles as file (file)}
          <option value={file}>{file.replace('.assembly/workflows/', '')}</option>
        {/each}
      </select>
    </label>
    <div class="grid grid-cols-[8rem_1fr] gap-2">
      <input
        bind:value={taskKey}
        placeholder="TSK-123"
        aria-label="Task key"
        class="h-8 min-w-0 rounded-lg border border-input bg-background px-2 text-sm outline-none focus-visible:border-ring"
      />
      <input
        bind:value={taskTitle}
        placeholder="Task title"
        aria-label="Task title"
        class="h-8 min-w-0 rounded-lg border border-input bg-background px-2 text-sm outline-none focus-visible:border-ring"
      />
    </div>
    <textarea
      bind:value={taskBody}
      rows="4"
      placeholder="Task description for the agents…"
      aria-label="Task description"
      class="min-h-24 resize-y rounded-xl border border-input bg-background px-3 py-2 text-sm font-normal outline-none focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring/40"
    ></textarea>
    <Button type="submit" disabled={!canSubmit}>
      <Play />
      Start workflow
    </Button>
  {/if}
</form>
