import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  buildProviderSubmitPayload,
  createStaleGuard,
  SUBSCRIPTION_ONLY_PROVIDER_ERROR,
  validateOpenAiBaseUrl
} from './customProviderForm.ts';
import { buildUnifiedProviders } from './unifiedProviders.ts';

test('gates deleted custom provider SQLite zombie rows once the live machine catalog has loaded', () => {
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-engine-1',
    machines: [{ name: 'local', local: true, kind: 'local', connected: true, engine: 'local-engine-1' }],
    records: [
      {
        id: 'codex',
        entityId: 'codex/',
        machine: 'local-engine-1',
        displayName: 'Codex',
        authState: 'signed_in',
        installation: 'installed',
        installed: true,
        adapter: 'codex-acp',
        adapterVersion: '2.12.1',
        models: [],
        methods: [],
        reason: null,
        checkedMs: 1000,
        icon: null,
        accountContext: '',
        version: 1,
        facts: null,
        raw: {}
      },
      {
        id: 'deleted-custom-acp',
        entityId: 'deleted-custom-acp/',
        machine: 'local-engine-1',
        displayName: 'Old Custom ACP',
        authState: 'unverified',
        installation: 'installed',
        installed: true,
        adapter: 'old-acp',
        adapterVersion: '1.0.0',
        models: [],
        methods: [],
        reason: null,
        checkedMs: 1000,
        icon: null,
        accountContext: '',
        version: 1,
        facts: null,
        raw: {}
      }
    ],
    agentsByMachine: {
      // Live catalog loaded for local; `deleted-custom-acp` was removed from agents.json.
      local: [{ id: 'codex', name: 'Codex', accountContext: '', providerTargetId: 'codex/' }]
    },
    localInstalledAdapters: {},
    disabledIds: new Set()
  });

  assert.deepEqual(
    entries.map((entry) => entry.id),
    ['codex']
  );
});

test('tolerates version_unknown on working custom ACP CLIs and suppresses OAuth Sign-in when authless', () => {
  const entries = buildUnifiedProviders({
    localEngineMachine: 'local-engine-1',
    machines: [
      { name: 'local', local: true, kind: 'local', connected: true, engine: 'local-engine-1' },
      { name: 'Workbox test', local: false, kind: 'ssh', connected: true, engine: 'remote-engine-2' }
    ],
    records: [
      {
        id: 'goose-acp',
        entityId: 'goose-acp/',
        machine: 'local-engine-1',
        displayName: 'Goose ACP',
        authState: 'unverified',
        installation: 'installed',
        installed: true,
        adapter: 'goose-acp',
        adapterVersion: null,
        models: [{ id: 'goose-1', name: 'Goose 1' }],
        methods: [],
        reason: 'version_unknown',
        checkedMs: 4200,
        icon: null,
        accountContext: '',
        version: 1,
        facts: null,
        raw: {}
      }
    ],
    agentsByMachine: {
      local: [
        {
          id: 'goose-acp',
          name: 'Goose ACP',
          accountContext: '',
          providerTargetId: 'goose-acp/',
          origin: 'custom',
          acpVersion: 1
        }
      ],
      'Workbox test': []
    },
    localInstalledAdapters: {},
    disabledIds: new Set()
  });

  assert.equal(entries.length, 1);
  const goose = entries[0];
  assert.equal(goose.isCustom, true);
  assert.equal(goose.isApiKey, false);
  assert.equal(goose.acpVersion, 1);
  assert.equal(goose.supportsSignIn, false);
  assert.equal(goose.needsSignInHost, null);
  assert.equal(goose.defaultSignInHost, null);
  assert.equal(goose.hosts.length, 1);
  assert.equal(goose.hosts[0].state, 'signed_in');
  assert.equal(goose.hosts[0].stateLabel, 'Ready');
  assert.equal(goose.summaryText, 'Ready');
  assert.equal(goose.summaryTone, 'good');
});

test('routes OpenAI-compatible API-key providers to Set API key CTA instead of OAuth Sign in', () => {
  const missingKey = buildUnifiedProviders({
    localEngineMachine: 'local-engine-1',
    machines: [{ name: 'local', local: true, kind: 'local', connected: true, engine: 'local-engine-1' }],
    records: [],
    agentsByMachine: {
      local: [
        {
          id: 'openrouter',
          name: 'OpenRouter',
          accountContext: '',
          providerTargetId: 'openrouter/',
          origin: 'openai',
          isApiKey: true,
          hasKey: false,
          acpVersion: 2,
          api: {
            baseUrl: 'https://openrouter.ai/api/v1',
            models: ['openai/gpt-4o-mini'],
            defaultModel: 'openai/gpt-4o-mini',
            preset: 'openrouter',
            requiresKey: true
          }
        }
      ]
    },
    localInstalledAdapters: {},
    disabledIds: new Set()
  });

  assert.equal(missingKey.length, 1);
  assert.equal(missingKey[0].isApiKey, true);
  assert.equal(missingKey[0].supportsSignIn, false);
  assert.equal(missingKey[0].needsSignInHost, null);
  assert.notEqual(missingKey[0].needsApiKeyHost, null);
  assert.equal(missingKey[0].summaryText, 'API key required');
  assert.equal(missingKey[0].summaryTone, 'attention');
  assert.deepEqual(missingKey[0].models, ['openai/gpt-4o-mini']);

  const withKey = buildUnifiedProviders({
    localEngineMachine: 'local-engine-1',
    machines: [{ name: 'local', local: true, kind: 'local', connected: true, engine: 'local-engine-1' }],
    records: [],
    agentsByMachine: {
      local: [
        {
          id: 'openrouter',
          name: 'OpenRouter',
          accountContext: '',
          providerTargetId: 'openrouter/',
          origin: 'openai',
          isApiKey: true,
          hasKey: true,
          acpVersion: 2,
          api: {
            baseUrl: 'https://openrouter.ai/api/v1',
            models: ['openai/gpt-4o-mini'],
            defaultModel: 'openai/gpt-4o-mini',
            preset: 'openrouter',
            requiresKey: true
          }
        }
      ]
    },
    localInstalledAdapters: {},
    disabledIds: new Set()
  });

  assert.equal(withKey[0].needsApiKeyHost, null);
  assert.equal(withKey[0].summaryText, 'Ready');
  assert.equal(withKey[0].summaryTone, 'good');
});

test('stale guard aborts prior probe on machine switch or modal close and discards late replies', () => {
  const guard = createStaleGuard();
  const first = guard.begin();
  assert.equal(guard.isCurrent(first.generation, first.signal), true);
  assert.equal(first.signal.aborted, false);

  // Switching machines or triggering a second probe cancels the first and marks it stale.
  const second = guard.begin();
  assert.equal(first.signal.aborted, true);
  assert.equal(guard.isCurrent(first.generation, first.signal), false);
  assert.equal(guard.isCurrent(second.generation, second.signal), true);

  // Closing the modal invalidates and aborts the active probe.
  guard.invalidate();
  assert.equal(second.signal.aborted, true);
  assert.equal(guard.isCurrent(second.generation, second.signal), false);
});

test('rejects subscription-only Anthropic and Google endpoints in OpenAI provider validation and allows legitimate URLs', () => {
  const blockedUrls = [
    'https://api.anthropic.com/v1',
    'https://anthropic.com/v1',
    'https://generativelanguage.googleapis.com/v1',
    'https://generativelanguage.googleapis.com/v1beta/openai',
    'https://aiplatform.googleapis.com/v1',
    'https://us-central1-aiplatform.googleapis.com/v1'
  ];

  for (const url of blockedUrls) {
    assert.equal(validateOpenAiBaseUrl(url), SUBSCRIPTION_ONLY_PROVIDER_ERROR, url);
    const built = buildProviderSubmitPayload({
      mode: 'add',
      origin: 'openai',
      machine: 'local-engine-1',
      revision: '',
      displayName: 'Blocked',
      slugId: 'blocked',
      command: '',
      argsText: '',
      envText: '',
      cliPath: '',
      protocolVersion: 2,
      preset: 'custom',
      baseUrl: url,
      apiKey: 'sk-test',
      clearKey: false,
      requiresKey: true,
      models: ['model-a'],
      defaultModel: 'model-a'
    });
    assert.equal(built.ok, false, url);
    if (!built.ok) assert.equal(built.error, SUBSCRIPTION_ONLY_PROVIDER_ERROR);
  }

  for (const allowedUrl of [
    'https://openrouter.ai/api/v1',
    'https://api.openscale.ai/v1',
    'http://127.0.0.1:11434/v1',
    'https://myanthropic.com/v1'
  ]) {
    assert.equal(validateOpenAiBaseUrl(allowedUrl), null, allowedUrl);
  }
});
