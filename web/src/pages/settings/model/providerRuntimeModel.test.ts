import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ProviderRuntimeDto } from '@/shared/api';
import {
  buildRuntimeSaveArgs,
  resetProviderBinaryPath,
  shouldShowRuntimeResetButton
} from './providerRuntimeModel.ts';

function makeRuntime(binaryPath: string | null = '/custom/bin/tool'): ProviderRuntimeDto {
  return {
    provider: 'provider-beta',
    machine: 'local-engine-1',
    revision: 'rev-7',
    settings: {
      binaryPath,
      configHome: '/tmp/cfg',
      shadowHome: null,
      launchArguments: ['--acp']
    }
  };
}

test('shouldShowRuntimeResetButton and buildRuntimeSaveArgs support builtin_cli custom path edits & resets', () => {
  assert.equal(
    shouldShowRuntimeResetButton({ customPathMissing: false, originalBinary: '' }),
    false
  );
  assert.equal(
    shouldShowRuntimeResetButton({ customPathMissing: false, originalBinary: '/opt/bin/custom-tool' }),
    true
  );
  assert.equal(
    shouldShowRuntimeResetButton({ customPathMissing: true, originalBinary: '' }),
    true
  );

  const savedReset = buildRuntimeSaveArgs({
    machine: 'local-engine-1',
    provider: 'provider-beta',
    runtime: makeRuntime('/opt/bin/custom-tool'),
    binaryPath: '/opt/bin/custom-tool',
    configHome: '/tmp/cfg',
    overrideBinaryPath: null
  });
  assert.equal(savedReset.isBinaryReset, true);
  assert.deepEqual(savedReset.payload, {
    machine: 'local-engine-1',
    provider: 'provider-beta',
    expectedRevision: 'rev-7',
    settings: {
      binaryPath: null,
      configHome: '/tmp/cfg',
      shadowHome: null,
      launchArguments: ['--acp']
    }
  });
});

test('resetProviderBinaryPath clears binaryPath without silent no-op and refreshes detection + agents', async () => {
  const calls: string[] = [];
  const result = await resetProviderBinaryPath(
    {
      machine: 'local-engine-1',
      detectMachine: '',
      provider: 'provider-beta',
      runtime: makeRuntime('/missing/custom/bin'),
      configHome: '/tmp/cfg',
      customPathMissing: false
    },
    {
      saveProviderRuntime: async (args) => {
        calls.push(`save:${args.machine}:${args.provider}:${String(args.settings.binaryPath)}`);
        return makeRuntime(null);
      },
      detectNow: async (machine, provider) => {
        calls.push(`detect:${machine || 'local'}:${provider ?? ''}`);
      },
      refreshAgents: async (machine) => {
        calls.push(`agents:${machine || 'local'}`);
      }
    }
  );

  assert.equal(result.ok, true);
  if (result.ok) {
    assert.equal(result.note, 'Reset to auto-detect');
    assert.equal(result.runtime?.settings.binaryPath, null);
  }
  assert.deepEqual(calls, [
    'save:local-engine-1:provider-beta:null',
    'detect:local:provider-beta',
    'agents:local'
  ]);
});

test('resetProviderBinaryPath surfaces errors when customPathMissing callback fails', async () => {
  const result = await resetProviderBinaryPath(
    {
      machine: 'local-engine-1',
      detectMachine: '',
      provider: 'provider-beta',
      runtime: makeRuntime('/missing/bin'),
      configHome: '',
      customPathMissing: true,
      onResetCustomPath: async () => ({ ok: false, error: 'Backend busy' })
    },
    {
      saveProviderRuntime: async () => {
        throw new Error('should not save directly');
      }
    }
  );
  assert.deepEqual(result, { ok: false, error: 'Backend busy' });
});
