import assert from 'node:assert/strict';
import test from 'node:test';

import { createAssistanceAuditLog, restoreAssistanceAuditLog } from './assistanceAudit.ts';
import { captureAssistanceContext } from './assistanceContext.ts';
import { AssistanceRequestError, createAssistanceService } from './assistanceService.ts';

test('assistanceService cancels mid-flight request and refuses stale or expired apply attempts', async () => {
  let clock = 10_000;
  const deferred = Promise.withResolvers<{
    provenance: 'provider-native';
    confidence: number;
    patches: readonly unknown[];
  }>();

  let applyCount = 0;
  const service = createAssistanceService({
    now: () => clock,
    requestId: () => 'req-cancel',
    structuredOutput: () => deferred.promise,
    adapters: {
      git: {
        applyPatches: () => {
          applyCount += 1;
          return { status: 'applied' };
        }
      }
    }
  });

  const context = captureAssistanceContext(
    {
      ownedId: 'session-1',
      generation: 3,
      surface: 'git',
      target: { surface: 'git', id: 'commit-form', expectedValueHash: 'hash-a' },
      facts: { branch: 'main', secret_token: 'sk-should-drop', note: 'token=secret-123' }
    },
    { now: clock, ttlMs: 1_000 }
  );

  // Secret keys are excluded and sensitive values are redacted during context capture.
  assert.equal('secret_token' in context.boundedFacts, false);
  assert.equal(context.boundedFacts.note.includes('secret-123'), false);

  const pendingRequest = service.requestAssistance({ recipeId: 'commit', context });
  assert.equal(service.cancelAssistanceRequest('req-cancel'), true);
  deferred.resolve({
    provenance: 'provider-native',
    confidence: 0.9,
    patches: [
      {
        id: 'p1',
        surface: 'git',
        field: 'commitMessage',
        value: 'feat: wire usage stream',
        expectedValueHash: 'hash-a',
        targetId: 'commit-form'
      }
    ]
  });

  await assert.rejects(
    pendingRequest,
    (error: unknown) => error instanceof AssistanceRequestError && error.status === 'cancelled'
  );
  assert.equal(applyCount, 0);

  // Now test stale target/hash refusal and expiry refusal on a fresh request.
  let nextId = 1;
  const liveService = createAssistanceService({
    now: () => clock,
    requestId: () => `req-${nextId++}`,
    structuredOutput: () => ({
      provenance: 'provider-native',
      confidence: 0.9,
      patches: [
        {
          id: 'p1',
          surface: 'git',
          field: 'commitMessage',
          value: 'feat: wire usage stream',
          expectedValueHash: 'hash-a',
          targetId: 'commit-form'
        }
      ]
    }),
    adapters: {
      git: {
        applyPatches: () => {
          applyCount += 1;
          return { status: 'applied' };
        }
      }
    }
  });

  const proposal = await liveService.requestAssistance({ recipeId: 'commit', context });

  // Changed expectedValueHash must be refused as stale.
  await assert.rejects(
    liveService.applySelectedAssistancePatches({
      proposal: { ...proposal },
      selectedPatchIds: ['p1'],
      currentContext: {
        ownedId: context.ownedId,
        generation: context.generation,
        surface: context.surface,
        target: { surface: 'git', id: 'commit-form', expectedValueHash: 'hash-b' },
        factsHash: context.factsHash
      }
    }),
    (error: unknown) => error instanceof AssistanceRequestError && error.status === 'stale'
  );

  // Expired TTL must also be refused.
  clock += 2_000;
  await assert.rejects(
    liveService.applySelectedAssistancePatches({
      proposal: { ...proposal },
      selectedPatchIds: ['p1'],
      currentContext: {
        ownedId: context.ownedId,
        generation: context.generation,
        surface: context.surface,
        target: context.target,
        factsHash: context.factsHash
      }
    }),
    (error: unknown) => error instanceof AssistanceRequestError && error.status === 'stale'
  );
  assert.equal(applyCount, 0);
});

test('assistanceService refuses read-only recipe mutations, shell fragments, and redacts audit secrets', async () => {
  const context = captureAssistanceContext({
    ownedId: 'session-2',
    generation: 1,
    surface: 'pull-request',
    target: { surface: 'pull-request', id: 'pr-42' }
  });

  const readOnlyService = createAssistanceService({
    structuredOutput: () => ({
      provenance: 'provider-native',
      confidence: 0.8,
      patches: [
        {
          id: 'p1',
          surface: 'pull-request',
          field: 'reviewComment',
          value: 'Looks good',
          expectedValueHash: 'hash-1'
        }
      ]
    }),
    adapters: {}
  });
  await assert.rejects(
    readOnlyService.requestAssistance({ recipeId: 'pr-review', context }),
    /read-only/i
  );

  const shellInjectionService = createAssistanceService({
    structuredOutput: () => ({
      provenance: 'provider-native',
      confidence: 0.8,
      patches: [
        {
          id: 'p1',
          surface: 'pull-request',
          field: 'title',
          value: 'Fix bug && rm -rf /',
          expectedValueHash: 'hash-1'
        }
      ]
    }),
    adapters: {}
  });
  await assert.rejects(
    shellInjectionService.requestAssistance({ recipeId: 'pr-draft', context }),
    /unsafe/i
  );

  const audit = createAssistanceAuditLog([], { now: () => 500 });
  audit.record({
    requestId: 'r-1',
    recipeId: 'pr-draft',
    status: 'failed',
    ownedId: 'session-2',
    generation: 1,
    surface: 'pull-request',
    detail: 'upstream error authorization: Bearer top-secret-xyz'
  });
  const restored = restoreAssistanceAuditLog(audit.serialize());
  assert.equal(restored.entries()[0].detail?.includes('top-secret-xyz'), false);
  assert.equal(restored.entries()[0].detail?.includes('[redacted]'), true);
});
