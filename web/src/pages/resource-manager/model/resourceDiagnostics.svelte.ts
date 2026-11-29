/**
 * Current development-only resource counts.
 *
 * Intentionally keeps no samples or history. Only mirrors resources whose
 * lifecycle is explicit enough to count from create/dispose points.
 */
export const resourceDiagnostics = $state({
  loadedConversationProjections: 0,
  loadedConversationEventCount: 0,
  conversationSnapshotReadsInFlight: 0,
  conversationSnapshotReadsInvalidated: 0,
  loadedChildTranscriptBytes: 0,
  conversationRenderedRows: 0,
  conversationVirtualRows: 0,
  conversationMeasuredElementCacheEntries: 0,
  conversationMeasuredSizeCacheEntries: 0,
  conversationTimelineItems: 0,
  conversationMessageRenderers: 0,
  sentAttachmentMapEntries: 0,
  sentAttachmentCount: 0,
  socketRootListeners: 0,
  socketEventSubscribers: 0,
  socketChannels: 0,
  fileWatchers: 0,
  objectUrls: 0,
  attachmentObjectUrls: 0,
  animationFrames: 0,
  loadedTreeNodes: 0,
  loadedGitHistoryRows: 0,
  activeDiffs: 0,
  terminalViews: 0,
  codeMirrorEditorViews: 0,
  codeMirrorEditorStates: 0,
  codeMirrorDocBytes: 0,
  codeMirrorUndoDepth: 0,
  openTabDocumentBytes: 0,
  editorSourceReadsInFlight: 0,
  editorSourceReadsInvalidated: 0,
  editorSourceReadBytesInFlight: 0,
  elementVisibilityWatchers: 0,
  elementVisibilityObserverActive: false,
  railElapsedWatchers: 0,
  railElapsedIntervalMs: null as number | null,
  semanticWaitingSpots: 0,
  semanticSchedulerWaiting: 0,
  semanticSchedulerInFlight: 0,
  semanticReferenceRequests: 0,
  semanticRetryTimers: 0,
  semanticHeldUntilReady: 0,
  semanticRememberedTargets: 0,
  sourcePreviewCacheEntries: 0,
  rememberedReferenceCountEntries: 0
});

type ProfileMetadata = Record<string, string | number | boolean | null>;

type AssemblyResourceProfiler = {
  enable(): void;
  disable(): void;
  sample(label?: string): void;
  heap(label?: string): void;
  isEnabled(): boolean;
};

const resourceDiagnosticsDev =
  (import.meta as ImportMeta & { env?: { DEV?: boolean } }).env?.DEV === true;
let resourceProfilingEnabled = resourceDiagnosticsDev;
let resourceProfileSequence = 0;

function profileLine(label: string, metadata: ProfileMetadata = {}): string {
  return JSON.stringify({
    sequence: ++resourceProfileSequence,
    label,
    ...metadata,
    resources: resourceDiagnostics
  });
}

export function profileResourceLifecycle(
  label: string,
  metadata: ProfileMetadata = {}
): void {
  if (!resourceProfilingEnabled) return;
  console.info(`[Assembly profile] ${profileLine(label, metadata)}`);
}

export function takeResourceHeapSnapshot(label = 'manual'): void {
  if (!resourceProfilingEnabled) return;
  profileResourceLifecycle(`heap:${label}`);
  const inspectorConsole = console as Console & {
    takeHeapSnapshot?: (snapshotLabel?: string) => void;
  };
  inspectorConsole.takeHeapSnapshot?.(`Assembly ${resourceProfileSequence}: ${label}`);
}

if (typeof window !== 'undefined') {
  const profiler: AssemblyResourceProfiler = Object.freeze({
    enable() {
      resourceProfilingEnabled = true;
      profileResourceLifecycle('profiling:enabled');
    },
    disable() {
      profileResourceLifecycle('profiling:disabled');
      resourceProfilingEnabled = false;
    },
    sample(label = 'manual') {
      profileResourceLifecycle(`sample:${label}`);
    },
    heap(label = 'manual') {
      takeResourceHeapSnapshot(label);
    },
    isEnabled() {
      return resourceProfilingEnabled;
    }
  });
  Object.defineProperty(window, '__assemblyProfile', {
    value: profiler,
    configurable: true
  });
}

export function setLoadedTreeNodes(nodes: number): void {
  if (!resourceDiagnosticsDev) return;
  resourceDiagnostics.loadedTreeNodes = Math.max(0, nodes);
}

export function setGitSurfaceDiagnostics(historyRows: number, activeDiffs: number): void {
  if (!resourceDiagnosticsDev) return;
  resourceDiagnostics.loadedGitHistoryRows = Math.max(0, historyRows);
  resourceDiagnostics.activeDiffs = Math.max(0, activeDiffs);
}

export function trackFileWatcher(unwatch: () => void): () => void {
  if (!resourceDiagnosticsDev) return unwatch;
  resourceDiagnostics.fileWatchers += 1;
  let watching = true;
  return () => {
    if (!watching) return;
    watching = false;
    try {
      unwatch();
    } finally {
      resourceDiagnostics.fileWatchers = Math.max(0, resourceDiagnostics.fileWatchers - 1);
    }
  };
}

type ObjectUrlOwner = 'attachment' | 'other';
const trackedObjectUrls = new Map<string, ObjectUrlOwner>();

function publishObjectUrlDiagnostics(): void {
  resourceDiagnostics.objectUrls = trackedObjectUrls.size;
  resourceDiagnostics.attachmentObjectUrls = [...trackedObjectUrls.values()].filter(
    (owner) => owner === 'attachment'
  ).length;
}

export function createTrackedObjectUrl(
  value: Blob | MediaSource,
  owner: ObjectUrlOwner = 'other'
): string {
  const url = URL.createObjectURL(value);
  if (resourceDiagnosticsDev) {
    trackedObjectUrls.set(url, owner);
    publishObjectUrlDiagnostics();
  }
  return url;
}

export function revokeTrackedObjectUrl(url: string): void {
  URL.revokeObjectURL(url);
  if (!resourceDiagnosticsDev) return;
  trackedObjectUrls.delete(url);
  publishObjectUrlDiagnostics();
}

export function addTerminalView(delta: 1 | -1): void {
  if (!resourceDiagnosticsDev) return;
  resourceDiagnostics.terminalViews = Math.max(0, resourceDiagnostics.terminalViews + delta);
}

export function addCodeMirrorEditorView(delta: 1 | -1): void {
  if (!resourceDiagnosticsDev) return;
  resourceDiagnostics.codeMirrorEditorViews = Math.max(
    0,
    resourceDiagnostics.codeMirrorEditorViews + delta
  );
}

export function setCodeMirrorEditorStateCount(count: number): void {
  if (!resourceDiagnosticsDev) return;
  resourceDiagnostics.codeMirrorEditorStates = Math.max(0, Math.trunc(count));
}

export function setOpenTabDocumentBytes(bytes: number): void {
  if (!resourceDiagnosticsDev) return;
  resourceDiagnostics.openTabDocumentBytes = Math.max(0, Math.trunc(bytes));
}
