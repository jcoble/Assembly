<!--
  SessionContextPanel.svelte — the Context tab of the right column.

  Everything a person wants to know about the selected session that is not the
  conversation itself: what it is running with, how much of its context window
  it has spent, which files it has opened or changed, and what is attached to
  it. It reads and shows; nothing in here changes anything, and the only thing
  it can do to the rest of the app is open a file in the centre Editor tab.
-->
<script lang="ts">
  import { FileText, Gauge, Paperclip, SlidersHorizontal } from '@lucide/svelte';
  import { onDestroy, untrack } from 'svelte';

  import { providerDisplayName } from '@/entities/provider';
  import { BackendGapError, isSocketAbort } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import { workbenchNavigationStore, type WorkbenchTarget } from '@/shared/routing';
  import * as Card from '@/shared/ui/card';
  import { Chip } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { ListRow } from '@/shared/ui/list-row';
  import { PanelHeader } from '@/shared/ui/panel-header';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import {
    fetchSessionContextAttachments,
    fetchSessionContextEntity,
    fetchSessionContextUsage,
    fetchSessionTouchedFiles,
    type SessionContextEntityDto
  } from '../api/sessionContextSocket';
  import {
    fileNameOf,
    formatTokenCount,
    metadataWithConfigFallback,
    sessionAttachments,
    sessionContextFacts,
    sessionContextUsage,
    usageInputFromEngineTotals,
    type SessionContextAttachment,
    type SessionContextMetadata,
    type SessionContextUsageInput,
    type SessionFileTouch
  } from '../model/sessionContextModel';
  import SessionContextAttachmentLightbox from './SessionContextAttachmentLightbox.svelte';

  interface Props {
    visible: boolean;
    root: string;
    ownedId: string | null;
    machine: string | null;
    provider: string | null;
    target: WorkbenchTarget | null;
  }

  let { visible, root, ownedId, machine, provider, target }: Props = $props();

  const cardClass = 'gap-2 bg-foreground/8';

  let entity = $state<SessionContextEntityDto | null>(null);
  let usageInput = $state<SessionContextUsageInput | null>(null);
  let savedAttachments = $state<SessionContextAttachment[]>([]);
  let attachmentsGap = $state(false);
  let filesTouched = $state<SessionFileTouch[]>([]);
  let filesLoaded = $state(false);
  let filesError = $state(false);
  let filesGap = $state(false);

  const loadScope = createAbortScope();
  let disposed = false;

  const metadata = $derived<SessionContextMetadata | null>(
    entity
      ? {
          model: entity.model ?? null,
          effort: entity.effort ?? null,
          approvalPolicy: entity.approvalPolicy ?? null,
          usedTokens: null,
          contextWindow: null
        }
      : null
  );
  const facts = $derived(sessionContextFacts(metadataWithConfigFallback(metadata, null)));
  const usage = $derived(sessionContextUsage(metadata, usageInput));
  const attachments = $derived(sessionAttachments(savedAttachments));

  const resolvedProviderId = $derived(entity?.provider ?? provider ?? '');
  const providerName = $derived(
    resolvedProviderId ? providerDisplayName(resolvedProviderId) : 'this provider'
  );
  const notReported = $derived(`not reported by ${providerName}`);

  $effect(() => {
    const forSession = ownedId;
    const forMachine = machine;
    const forRoot = root.trim();
    const isVisible = visible;
    return untrack(() => {
      const signal = loadScope.next();
      entity = null;
      usageInput = null;
      filesLoaded = false;
      filesError = false;
      filesGap = false;
      filesTouched = [];
      savedAttachments = [];
      attachmentsGap = false;

      if (!isVisible || !forSession) return;

      void loadEntityAndUsage(signal, forSession, forMachine);
      void loadTouchedFiles(signal, forSession, forRoot);
      void loadAttachments(signal, forSession);
    });
  });

  async function loadEntityAndUsage(
    signal: AbortSignal,
    forSession: string,
    forMachine: string | null
  ): Promise<void> {
    const [entityResult, usageResult] = await Promise.allSettled([
      fetchSessionContextEntity(forSession, forMachine, {
        signal,
        key: 'sessionContext:entity'
      }),
      fetchSessionContextUsage(forSession, forMachine, {
        signal,
        key: 'sessionContext:usage'
      })
    ]);
    if (signal.aborted || disposed || ownedId !== forSession) return;
    if (entityResult.status === 'fulfilled') {
      entity = entityResult.value;
    }
    if (usageResult.status === 'fulfilled') {
      usageInput = usageInputFromEngineTotals(usageResult.value);
    }
  }

  async function loadAttachments(signal: AbortSignal, forSession: string): Promise<void> {
    try {
      const records = await fetchSessionContextAttachments(forSession, { signal });
      if (signal.aborted || disposed || ownedId !== forSession) return;
      savedAttachments = records;
      attachmentsGap = false;
    } catch (cause) {
      if (signal.aborted || disposed || ownedId !== forSession || isSocketAbort(cause)) return;
      if (cause instanceof BackendGapError) {
        attachmentsGap = true;
      }
    }
  }

  async function loadTouchedFiles(
    signal: AbortSignal,
    forSession: string,
    forRoot: string
  ): Promise<void> {
    try {
      const list = await fetchSessionTouchedFiles(forSession, forRoot, { signal });
      if (signal.aborted || disposed || ownedId !== forSession || root.trim() !== forRoot) return;
      filesTouched = list;
      filesLoaded = true;
      filesError = false;
      filesGap = false;
    } catch (cause) {
      if (signal.aborted || disposed || ownedId !== forSession || root.trim() !== forRoot) return;
      if (isSocketAbort(cause)) return;
      filesTouched = [];
      filesLoaded = true;
      if (cause instanceof BackendGapError) {
        filesGap = true;
        filesError = false;
      } else {
        filesError = true;
      }
    }
  }

  function openTouchedFile(touch: SessionFileTouch): void {
    workbenchNavigationStore.openFile({ target, path: touch.path });
  }

  /** The folder a path sits in, shown under the file name. Empty at the top level. */
  function folderOf(path: string): string {
    const cut = path.lastIndexOf('/');
    return cut > 0 ? path.slice(0, cut) : '';
  }

  onDestroy(() => {
    disposed = true;
    loadScope.dispose();
  });
</script>

<div class="flex h-full min-h-0 flex-col">
  <PanelHeader title="Context" data-testid="session-context-header" />

  {#if !ownedId}
    <EmptyState
      title="No session selected"
      body="Pick a session on the left and this panel shows what it is running with, how much of its context it has used, and the files it has touched."
    >
      {#snippet icon()}<SlidersHorizontal />{/snippet}
    </EmptyState>
  {:else}
    <ScrollArea class="min-h-0 flex-1">
      <div class="flex flex-col gap-2 px-3 py-3">
        <!-- Session -->
        <section aria-labelledby="session-context-facts">
          <Card.Root size="sm" class={cardClass}>
            <Card.Header>
              {@render sectionHeading('session-context-facts', 'Session', SlidersHorizontal)}
            </Card.Header>
            <Card.Content>
              <dl class="flex flex-col">
                {#each facts as item (item.label)}
                  <div class="flex min-h-7 items-center gap-3 border-b py-1.5 last:border-b-0">
                    <dt class="w-24 shrink-0 text-sm text-muted-foreground">{item.label}</dt>
                    <dd
                      class="min-w-0 flex-1 truncate text-right text-[13px] leading-tight"
                      class:text-muted-foreground={item.missing}
                    >
                      {item.missing ? notReported : item.value}
                    </dd>
                  </div>
                {/each}
              </dl>
            </Card.Content>
          </Card.Root>
        </section>

        <!-- Context usage -->
        <section aria-labelledby="session-context-usage">
          <Card.Root size="sm" class={cardClass}>
            <Card.Header>
              {@render sectionHeading('session-context-usage', 'Context usage', Gauge)}
            </Card.Header>
            <Card.Content class="flex flex-col gap-2">
              <div class="flex items-baseline gap-2">
                <span class="text-[13px] leading-tight">
                  {usage.usedTokens === null
                    ? `Current context ${notReported}`
                    : `Current context: ${formatTokenCount(usage.usedTokens)}`}
                </span>
                <span class="min-w-0 flex-1 truncate text-right text-sm text-muted-foreground">
                  {usage.contextWindow === null
                    ? `window size ${notReported}`
                    : `of ${formatTokenCount(usage.contextWindow)}`}
                </span>
              </div>

              {#if usage.percentUsed !== null}
                <div class="flex items-center gap-2">
                  <div
                    class="h-1.5 min-w-0 flex-1 overflow-hidden rounded-full bg-secondary"
                    role="img"
                    aria-label={`${usage.percentUsed} percent of the context window used`}
                  >
                    <div
                      class="h-full rounded-full bg-primary"
                      style:width={`${usage.percentUsed}%`}
                    ></div>
                  </div>
                  <span class="shrink-0 text-sm text-muted-foreground">{usage.percentUsed}%</span>
                </div>
              {/if}

              <div class="flex items-center gap-2 text-sm text-muted-foreground">
                <span>Session total</span>
                <span class="min-w-0 flex-1 truncate text-right">
                  {usage.totalTokens === null
                    ? notReported
                    : `${formatTokenCount(usage.totalTokens)} tokens`}
                </span>
              </div>

              <div class="flex items-center gap-2 text-sm text-muted-foreground">
                <span class="min-w-0 flex-1 truncate">
                  In: {usage.inputTokens === null
                    ? notReported
                    : formatTokenCount(usage.inputTokens)}
                </span>
                <span class="min-w-0 flex-1 truncate text-right">
                  Out: {usage.outputTokens === null
                    ? notReported
                    : formatTokenCount(usage.outputTokens)}
                </span>
              </div>
            </Card.Content>
          </Card.Root>
        </section>

        <!-- Files touched -->
        <section aria-labelledby="session-context-files">
          <Card.Root size="sm" class={cardClass}>
            <Card.Header>
              {@render sectionHeading(
                'session-context-files',
                'Files touched',
                FileText,
                filesTouched.length
              )}
            </Card.Header>
            <Card.Content class="px-1">
              {#if filesTouched.length === 0}
                <EmptyState
                  class="px-2 py-2"
                  title={filesError
                    ? 'Could not read files'
                    : filesGap
                      ? 'Not available yet'
                      : filesLoaded
                        ? 'No files yet'
                        : 'Reading this session'}
                  body={filesError
                    ? 'The session history could not be read. Reopen Context to try again.'
                    : filesGap
                      ? 'Touched-file summaries are not wired in the .NET backend yet.'
                      : filesLoaded
                        ? 'Files this session reads or edits are listed here, most recent first.'
                        : 'Working out which files this session has touched.'}
                />
              {:else}
                <div class="flex flex-col">
                  {#each filesTouched as touch (touch.path)}
                    <ListRow onclick={() => openTouchedFile(touch)}>
                      <span class="min-w-0 flex-1 truncate">{fileNameOf(touch.path)}</span>
                      {#if folderOf(touch.path)}
                        <span class="min-w-0 max-w-[45%] truncate text-sm text-muted-foreground">
                          {folderOf(touch.path)}
                        </span>
                      {/if}
                      {#if touch.count > 1}
                        <Chip tone="count">{touch.count}</Chip>
                      {/if}
                    </ListRow>
                  {/each}
                </div>
              {/if}
            </Card.Content>
          </Card.Root>
        </section>

        <!-- Attachments -->
        <section aria-labelledby="session-context-attachments">
          <Card.Root size="sm" class={cardClass}>
            <Card.Header>
              {@render sectionHeading(
                'session-context-attachments',
                'Attachments',
                Paperclip,
                attachments.length
              )}
            </Card.Header>
            <Card.Content class="px-1">
              {#if attachments.length === 0}
                <EmptyState
                  class="px-2 py-2"
                  title={attachmentsGap ? 'Not available yet' : 'Nothing attached'}
                  body={attachmentsGap
                    ? 'Session attachment summaries are not wired in the .NET backend yet.'
                    : "Files and images added to this session's message box are listed here."}
                />
              {:else}
                <div class="flex flex-col">
                  {#each attachments as attachment (attachment.id)}
                    <div class="flex min-h-9 items-center gap-2 px-2 py-1">
                      {#if attachment.mimeType.startsWith('image/')}
                        <SessionContextAttachmentLightbox
                          src={attachment.previewUrl}
                          name={attachment.name}
                        />
                      {/if}
                      <span class="min-w-0 flex-1 truncate">{attachment.name}</span>
                      <Chip tone="neutral">{attachment.mimeType || 'type not reported'}</Chip>
                    </div>
                  {/each}
                </div>
              {/if}
            </Card.Content>
          </Card.Root>
        </section>
      </div>
    </ScrollArea>
  {/if}
</div>

{#snippet sectionHeading(
  id: string,
  label: string,
  Icon: typeof FileText,
  count: number | null = null
)}
  <div class="flex items-center gap-2">
    <span class="heading-icon flex text-muted-foreground" aria-hidden="true"><Icon /></span>
    <h3 {id} class="min-w-0 flex-1 truncate text-[13px] leading-tight font-semibold text-foreground">
      {label}
    </h3>
    {#if count !== null && count > 0}
      <Chip tone="count">{count}</Chip>
    {/if}
  </div>
{/snippet}

<style>
  /* One size for every section's icon, so the four headings line up. */
  .heading-icon :global(svg) {
    width: 14px;
    height: 14px;
  }
</style>
