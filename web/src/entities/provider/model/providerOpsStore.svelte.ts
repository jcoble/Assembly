/**
 * Passive reactive store for `provider_ops` topic + `providers/catalog` + `providers/detectNow`,
 * `providers/provision`, `providers/install`, `providers/updateComponent`, `providers/cancelOp`,
 * `providers/inspectUninstall`, and `providers/uninstall`.
 * Zero timers, zero polling, zero provider-name branches.
 */

import {
  cancelProviderOp,
  detectProvidersNow,
  fetchProviderCatalog,
  inspectProviderUninstall,
  installProvider,
  isSocketAbort,
  provisionProvider,
  subscribeProviderOps,
  uninstallProvider,
  updateProviderComponent,
  type ProviderCatalogDto,
  type ProviderCatalogRecipeDto,
  type ProviderDetectionDto,
  type ProviderPolicyDto,
  type ProviderProvisionOpDto,
  type TopicEvent,
  type UninstallInspectionDto
} from '@/shared/api';
import { createAbortScope, type AbortScope } from '@/shared/lib';
import { notifyProvidersChanged } from '@/shared/native-host';
import { providerDirectoryStore } from './providerDirectoryStore.svelte';
import {
  applyCatalogToSnapshot,
  applyDetectionsToSnapshot,
  applyOpEventToSnapshot,
  applyProvisionPolicyToSnapshot,
  createInitialProviderOpsSnapshot,
  hostOpKey,
  isOpActive,
  removeOpForHostFromSnapshot,
  reservedProviderIdsFromRecipes,
  runSettledOpSideEffects,
  upsertOpsToSnapshot,
  type BatchSignInSummary,
  type ProviderOpsSnapshot
} from './providerOpsModel';

class ProviderOpsStore {
  #snapshot = $state<ProviderOpsSnapshot>(createInitialProviderOpsSnapshot());
  catalogLoading = $state(false);
  catalogError = $state<string | null>(null);
  detecting = $state(false);
  detectBannerDismissed = $state(false);
  pendingAutoSignInProvider = $state<string | null>(null);
  batchSignInSummary = $state<BatchSignInSummary | null>(null);

  #refCount = 0;
  #unsub: (() => void) | null = null;
  #catalogScope: AbortScope | null = null;
  #detectScopes = new Map<string, AbortScope>();
  #opScope = createAbortScope();
  #cancelScope = createAbortScope();

  get catalogLoaded(): boolean {
    return this.#snapshot.catalogLoaded;
  }

  get localMachineLabel(): string {
    return this.#snapshot.localMachineLabel;
  }

  get recipes(): readonly ProviderCatalogRecipeDto[] {
    return this.#snapshot.recipes;
  }

  get policiesByProvider(): Readonly<Record<string, ProviderPolicyDto>> {
    return this.#snapshot.policiesByProvider;
  }

  get detectionsByKey(): Readonly<Record<string, ProviderDetectionDto>> {
    return this.#snapshot.detectionsByKey;
  }

  get opsByKey(): Readonly<Record<string, ProviderProvisionOpDto>> {
    return this.#snapshot.opsByKey;
  }

  get opsById(): Readonly<Record<string, ProviderProvisionOpDto>> {
    return this.#snapshot.opsById;
  }

  get activeOps(): ProviderProvisionOpDto[] {
    return Object.values(this.#snapshot.opsByKey).filter(isOpActive);
  }

  get reservedProviderIds(): ReadonlySet<string> {
    return reservedProviderIdsFromRecipes(this.#snapshot.recipes);
  }

  isProvisioned(provider: string): boolean {
    return Boolean(this.#snapshot.policiesByProvider[provider]?.provisioned);
  }

  opForHost(machine: string, provider: string): ProviderProvisionOpDto | null {
    return this.#snapshot.opsByKey[hostOpKey(machine, provider)] ?? null;
  }

  detectionForHost(machine: string, provider: string): ProviderDetectionDto | null {
    return this.#snapshot.detectionsByKey[hostOpKey(machine, provider)] ?? null;
  }

  acquire(): () => void {
    this.#refCount += 1;
    if (this.#refCount === 1) {
      this.#unsub = subscribeProviderOps((event) => {
        void this.#onTopicEvent(event);
      });
      void this.loadCatalog();
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this.#refCount = Math.max(0, this.#refCount - 1);
      if (this.#refCount === 0) {
        this.#unsub?.();
        this.#unsub = null;
        this.#catalogScope?.dispose();
        this.#catalogScope = null;
        for (const scope of this.#detectScopes.values()) {
          scope.dispose();
        }
        this.#detectScopes.clear();
        this.#opScope.dispose();
        this.#cancelScope.dispose();
      }
    };
  }

  async #onTopicEvent(event: TopicEvent<ProviderProvisionOpDto | null>): Promise<void> {
    const { snapshot, completedOps, settledFailedOrCancelledOps } = applyOpEventToSnapshot(
      this.#snapshot,
      event
    );
    this.#snapshot = snapshot;
    if (event.type === 'error') {
      this.catalogError = event.message;
    }
    await runSettledOpSideEffects(completedOps, settledFailedOrCancelledOps, {
      reloadCatalog: () => this.loadCatalog(),
      refreshAgents: (machine) => providerDirectoryStore.refreshAgents(machine),
      detectNow: (machine, provider) => this.detectNow(machine, provider),
      clearPendingAutoSignIn: (provider) => this.clearPendingAutoSignIn(provider),
      notifyProvidersChanged: () => {
        if (this.#refCount > 0) {
          notifyProvidersChanged();
        }
      }
    });
  }

  async loadCatalog(options: { signal?: AbortSignal } = {}): Promise<ProviderCatalogDto | null> {
    this.#catalogScope ??= createAbortScope();
    const signal = options.signal ?? this.#catalogScope.next();
    this.catalogLoading = true;
    try {
      const catalog = await fetchProviderCatalog({ signal });
      if (signal.aborted) return null;
      this.#snapshot = applyCatalogToSnapshot(this.#snapshot, catalog);
      this.catalogError = null;
      return catalog;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        this.catalogError = error instanceof Error ? error.message : String(error);
      }
      return null;
    } finally {
      if (!signal.aborted) {
        this.catalogLoading = false;
      }
    }
  }

  async detectNow(
    machine = '',
    provider?: string,
    options: { signal?: AbortSignal } = {}
  ): Promise<ProviderDetectionDto[]> {
    const key = machine.trim() || 'local';
    let scope = this.#detectScopes.get(key);
    if (!scope) {
      scope = createAbortScope();
      this.#detectScopes.set(key, scope);
    }
    const signal = options.signal ?? scope.next();
    this.detecting = true;
    try {
      const reply = await detectProvidersNow(
        { ...(machine ? { machine } : {}), ...(provider ? { provider } : {}) },
        { signal }
      );
      if (signal.aborted) return [];
      const list = reply.snapshot ?? reply.detections ?? [];
      this.#snapshot = applyDetectionsToSnapshot(this.#snapshot, key, list);
      return list;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        this.catalogError = error instanceof Error ? error.message : String(error);
      }
      return [];
    } finally {
      if (!signal.aborted) {
        this.detecting = false;
      }
    }
  }

  async provision(
    args: { provider: string; provisioned: boolean; updateOutdated?: boolean; machines?: string[] },
    options: { signal?: AbortSignal; autoOpenSignIn?: boolean } = {}
  ): Promise<{ policy?: ProviderPolicyDto; operations?: ProviderProvisionOpDto[] }> {
    const signal = options.signal ?? this.#opScope.next();
    if (options.autoOpenSignIn) {
      this.pendingAutoSignInProvider = args.provider;
    }
    try {
      const reply = await provisionProvider(args, { signal });
      if (signal.aborted) return reply;
      this.#snapshot = applyProvisionPolicyToSnapshot(
        this.#snapshot,
        args.provider,
        args.provisioned,
        reply.policy
      );
      if (reply.operations && reply.operations.length > 0) {
        this.#snapshot = upsertOpsToSnapshot(this.#snapshot, reply.operations);
      }
      const anyOpStillActive = Boolean(
        reply.operations?.some((op) => isOpActive(this.#snapshot.opsById[op.opId] ?? op))
      );
      if (!args.provisioned || !anyOpStillActive) {
        await Promise.all([
          this.loadCatalog({ signal }),
          providerDirectoryStore.refreshAgents('')
        ]);
        if (!signal.aborted) {
          notifyProvidersChanged();
        }
      }
      return reply;
    } catch (error) {
      if (
        options.autoOpenSignIn &&
        !this.isProvisioned(args.provider) &&
        !this.activeOps.some((op) => op.provider === args.provider)
      ) {
        this.clearPendingAutoSignIn(args.provider);
      }
      throw error;
    }
  }

  async install(
    args: {
      machine: string;
      provider: string;
      component?: 'all' | 'cli' | 'adapter' | 'missing';
      channel?: string;
      forceRepair?: boolean;
      updateOutdated?: boolean;
      resetCustomPath?: boolean;
    },
    options: { signal?: AbortSignal } = {}
  ): Promise<{ opId: string; started: boolean; operation?: ProviderProvisionOpDto | null; reason?: string | null }> {
    const signal = options.signal ?? this.#opScope.next();
    const reply = await installProvider(args, { signal });
    if (!signal.aborted && reply.operation) {
      this.#snapshot = upsertOpsToSnapshot(this.#snapshot, [reply.operation]);
    }
    return reply;
  }

  async updateComponent(
    args: { machine: string; provider: string; component: 'cli' | 'adapter' | 'all' },
    options: { signal?: AbortSignal } = {}
  ): Promise<{ opId: string; started: boolean; deferred?: boolean | null; deferReason?: string | null; reason?: string | null }> {
    const signal = options.signal ?? this.#opScope.next();
    return await updateProviderComponent(args, { signal });
  }

  async cancelOp(
    args: { opId: string; machine?: string },
    options: { signal?: AbortSignal } = {}
  ): Promise<{ cancelled: boolean }> {
    const signal = options.signal ?? this.#cancelScope.next();
    return await cancelProviderOp(args, { signal });
  }

  async inspectUninstall(
    args: {
      scope: 'component' | 'provider_machine' | 'provider_all' | 'remote_host';
      machine?: string;
      provider?: string;
      component?: 'cli' | 'adapter';
    },
    options: { signal?: AbortSignal } = {}
  ): Promise<UninstallInspectionDto> {
    const signal = options.signal ?? this.#opScope.next();
    return await inspectProviderUninstall(args, { signal });
  }

  async uninstall(
    args: {
      scope: 'component' | 'provider_machine' | 'provider_all';
      machine?: string;
      provider: string;
      component?: 'cli' | 'adapter';
      removePreexistingCli?: boolean;
      wipeConfigAndAuth?: boolean;
      stopActiveSessions?: boolean;
    },
    options: { signal?: AbortSignal } = {}
  ): Promise<{
    operations?: ProviderProvisionOpDto[];
    offlineMachinesMarkedDisabled?: string[];
    uninstalled?: boolean;
  }> {
    const signal = options.signal ?? this.#opScope.next();
    const reply = await uninstallProvider(args, { signal });
    if (signal.aborted) return reply;
    if (reply.operations && reply.operations.length > 0) {
      this.#snapshot = upsertOpsToSnapshot(this.#snapshot, reply.operations);
    }
    if (args.scope === 'provider_all') {
      this.#snapshot = applyProvisionPolicyToSnapshot(this.#snapshot, args.provider, false);
    }
    await this.loadCatalog();
    const machineArg = args.machine && args.machine !== 'local' ? args.machine : '';
    await Promise.all([
      providerDirectoryStore.refreshAgents(machineArg),
      this.detectNow(machineArg, args.provider)
    ]);
    notifyProvidersChanged();
    return reply;
  }

  dismissOp(machine: string, provider: string): void {
    this.#snapshot = removeOpForHostFromSnapshot(this.#snapshot, machine, provider);
  }

  dismissDetectBanner(): void {
    this.detectBannerDismissed = true;
  }

  setBatchSignInSummary(summary: BatchSignInSummary | null): void {
    this.batchSignInSummary = summary;
  }

  clearPendingAutoSignIn(provider?: string): void {
    if (!provider || this.pendingAutoSignInProvider === provider) {
      this.pendingAutoSignInProvider = null;
    }
  }
}

export const providerOpsStore = new ProviderOpsStore();
