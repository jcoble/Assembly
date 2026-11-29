// Run with: node --experimental-strip-types infrastructure/oauth-broker/src/worker.test.ts
import assert from 'node:assert/strict';
import { createHash, randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { DatabaseSync } from 'node:sqlite';

import worker from './worker.ts';

// A stand-in for Cloudflare D1 backed by an in-memory SQLite with the real migrations.
const sqlite = new DatabaseSync(':memory:');
for (const migration of ['0001_oauth_attempts.sql', '0002_claim_code.sql']) {
  sqlite.exec(readFileSync(new URL(`../migrations/${migration}`, import.meta.url), 'utf8'));
}
const OAUTH_DB = {
  prepare(query: string) {
    let values: unknown[] = [];
    const statement = {
      bind(...bound: unknown[]) {
        values = bound;
        return statement;
      },
      async first<T>(): Promise<T | null> {
        return (sqlite.prepare(query).get(...(values as never[])) as T | undefined) ?? null;
      },
      async run() {
        return { meta: { changes: Number(sqlite.prepare(query).run(...(values as never[])).changes) } };
      }
    };
    return statement;
  }
};
const env = {
  OAUTH_DB,
  NOTION_CLIENT_ID: 'notion-client',
  NOTION_CLIENT_SECRET: 'notion-secret',
  GITHUB_CLIENT_ID: 'github-client',
  GITHUB_CLIENT_SECRET: 'github-secret',
  TOKEN_ENCRYPTION_KEY: randomBytes(32).toString('base64')
};

const fetchCalls: { url: string; init?: RequestInit }[] = [];
globalThis.fetch = async (input: string | URL | Request, init?: RequestInit) => {
  const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
  fetchCalls.push({ url, init });
  if (url === 'https://github.com/login/oauth/access_token') {
    return Response.json({ access_token: 'owner-github-token' });
  }
  return Response.json({ access_token: 'owner-notion-token' });
};

const identifier = (): string => randomBytes(24).toString('hex');
const call = (path: string, body?: unknown): Promise<Response> =>
  worker.fetch(
    new Request(`https://auth.example${path}`, body === undefined ? {} : { method: 'POST', body: JSON.stringify(body) }),
    env as never
  );

async function start(provider: 'notion' | 'github', state: string, verifier: string): Promise<Response> {
  return await call(`/${provider}/start`, {
    state,
    verifierHash: createHash('sha256').update(verifier).digest('hex')
  });
}

// --- Notion OAuth flow ---
const state = identifier();
const verifier = identifier();
assert.equal((await start('notion', state, verifier)).status, 200);
const callback = await call(`/notion/callback?code=notion-code&state=${state}`);
assert.equal(callback.status, 200);
const deepLink = (await callback.text()).match(/assembly:\/\/notion-oauth\?state=([\w-]+)&amp;code=([\w-]+)/);
assert.ok(deepLink, 'the Notion callback page links back to the app with a claim code');
assert.equal(deepLink[1], state);
const claimCode = deepLink[2];

assert.equal((await call('/notion/claim', { state, verifier })).status, 400, 'a claim without the code is refused');
assert.equal(
  (await call('/notion/claim', { state, verifier, claimCode: identifier() })).status,
  410,
  'a claim with a wrong code is refused'
);

const claimed = await call('/notion/claim', { state, verifier, claimCode });
assert.equal(claimed.status, 200);
assert.deepEqual(await claimed.json(), { accessToken: 'owner-notion-token' });
assert.equal((await call('/notion/claim', { state, verifier, claimCode })).status, 410, 'a code works once');

// A second start with a state already in use does not replace the first attempt.
const reused = identifier();
assert.equal((await start('notion', reused, verifier)).status, 200);
assert.equal((await start('notion', reused, identifier())).status, 409);

// A second callback for the same attempt cannot swap in another token or code.
const twice = identifier();
assert.equal((await start('notion', twice, verifier)).status, 200);
assert.equal((await call(`/notion/callback?code=one&state=${twice}`)).status, 200);
assert.equal((await call(`/notion/callback?code=two&state=${twice}`)).status, 400);

// --- GitHub OAuth flow ---
const ghState = identifier();
const ghVerifier = identifier();
const ghStart = await start('github', ghState, ghVerifier);
assert.equal(ghStart.status, 200);
const { authorizationUrl } = (await ghStart.json()) as { authorizationUrl: string };
const parsedAuth = new URL(authorizationUrl);
assert.equal(parsedAuth.origin + parsedAuth.pathname, 'https://github.com/login/oauth/authorize');
assert.equal(parsedAuth.searchParams.get('client_id'), 'github-client');
assert.equal(parsedAuth.searchParams.get('redirect_uri'), 'https://auth.coblesolutions.com/github/callback');
assert.equal(parsedAuth.searchParams.get('scope'), 'repo read:user');
assert.equal(parsedAuth.searchParams.get('state'), ghState);

// A Notion callback cannot hijack an open GitHub attempt using the same state.
assert.equal((await call(`/notion/callback?code=hijack&state=${ghState}`)).status, 400);

fetchCalls.length = 0;
const ghCallback = await call(`/github/callback?code=gh-code&state=${ghState}`);
assert.equal(ghCallback.status, 200);
assert.equal(fetchCalls.length, 1);
assert.equal(fetchCalls[0].url, 'https://github.com/login/oauth/access_token');
assert.equal((fetchCalls[0].init?.headers as Record<string, string>).Accept, 'application/json');
const ghDeepLink = (await ghCallback.text()).match(/assembly:\/\/github-oauth\?state=([\w-]+)&amp;code=([\w-]+)/);
assert.ok(ghDeepLink, 'the GitHub callback page links back to the app with a claim code');
assert.equal(ghDeepLink[1], ghState);
const ghClaimCode = ghDeepLink[2];

// Cross-provider claim is refused, wrong verifier/claimCode are refused, and claimCode is single-use.
assert.equal((await call('/notion/claim', { state: ghState, verifier: ghVerifier, claimCode: ghClaimCode })).status, 410);
assert.equal((await call('/github/claim', { state: ghState, verifier: ghVerifier })).status, 400);
assert.equal((await call('/github/claim', { state: ghState, verifier: identifier(), claimCode: ghClaimCode })).status, 410);
assert.equal((await call('/github/claim', { state: ghState, verifier: ghVerifier, claimCode: identifier() })).status, 410);

const ghClaimed = await call('/github/claim', { state: ghState, verifier: ghVerifier, claimCode: ghClaimCode });
assert.equal(ghClaimed.status, 200);
assert.deepEqual(await ghClaimed.json(), { accessToken: 'owner-github-token' });
assert.equal((await call('/github/claim', { state: ghState, verifier: ghVerifier, claimCode: ghClaimCode })).status, 410);

// Duplicate start and duplicate callback are refused for GitHub too.
const ghReused = identifier();
assert.equal((await start('github', ghReused, ghVerifier)).status, 200);
assert.equal((await start('github', ghReused, identifier())).status, 409);

const ghTwice = identifier();
assert.equal((await start('github', ghTwice, ghVerifier)).status, 200);
assert.equal((await call(`/github/callback?code=one&state=${ghTwice}`)).status, 200);
assert.equal((await call(`/github/callback?code=two&state=${ghTwice}`)).status, 400);

console.log('oauth broker worker: ok');
