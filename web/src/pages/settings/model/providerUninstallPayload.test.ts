import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { buildProviderUninstallPayload } from './providerUninstallPayload.ts';

describe('buildProviderUninstallPayload', () => {
  it('preserves provider_all scope when removing only the external adapter across all machines', () => {
    const payload = buildProviderUninstallPayload({
      scope: 'provider_all',
      machineName: undefined,
      providerId: 'claude',
      has2Components: true,
      componentChoice: 'adapter_only',
      showPreexistingOptIn: false,
      removePreexistingCli: false,
      wipeAuth: false,
      hasBlockingSessions: false
    });
    assert.equal(payload.scope, 'provider_all');
    assert.equal(payload.machine, undefined);
    assert.equal(payload.component, 'adapter');
  });

  it('uses component scope for single-machine adapter-only uninstall while keeping machine target', () => {
    const payload = buildProviderUninstallPayload({
      scope: 'provider_machine',
      machineName: 'workbox-test',
      providerId: 'codex',
      has2Components: true,
      componentChoice: 'adapter_only',
      showPreexistingOptIn: false,
      removePreexistingCli: false,
      wipeAuth: true,
      hasBlockingSessions: true
    });
    assert.equal(payload.scope, 'component');
    assert.equal(payload.machine, 'workbox-test');
    assert.equal(payload.component, 'adapter');
    assert.equal(payload.wipeConfigAndAuth, true);
    assert.equal(payload.stopActiveSessions, true);
  });

  it('preserves provider_all and provider_machine scopes when removing both components', () => {
    const allBoth = buildProviderUninstallPayload({
      scope: 'provider_all',
      providerId: 'codex',
      has2Components: true,
      componentChoice: 'both',
      showPreexistingOptIn: true,
      removePreexistingCli: true,
      wipeAuth: false,
      hasBlockingSessions: false
    });
    assert.equal(allBoth.scope, 'provider_all');
    assert.equal(allBoth.component, undefined);
    assert.equal(allBoth.removePreexistingCli, true);

    const machineBoth = buildProviderUninstallPayload({
      scope: 'provider_machine',
      machineName: 'local',
      providerId: 'antigravity',
      has2Components: false,
      componentChoice: 'both',
      showPreexistingOptIn: false,
      removePreexistingCli: false,
      wipeAuth: false,
      hasBlockingSessions: false
    });
    assert.equal(machineBoth.scope, 'provider_machine');
    assert.equal(machineBoth.machine, 'local');
    assert.equal(machineBoth.component, undefined);
  });
});
