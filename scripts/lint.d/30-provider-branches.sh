#!/usr/bin/env bash
# Provider behavior stays consistent (AGENTS.md, Providers behave the same): fails, naming each line, if code
# branches on, looks up, or matches an agent ID/name or adapter wire token outside Common/Acp/Quirks/ and the
# exact sanctioned non-ACP boundaries below. Tests and dev seed/preview fixtures are not scanned.
cd "$(dirname "$0")/../.."
w='[A-Za-z0-9_]'
name="(['\"](codex|claude|antigravity|agy|muse)['\"]|($w+::)+(Codex|Claude|Antigravity|Agy|Muse))"
wire="(['\"](@agentclientprotocol/)?(claude-agent-acp|codex-acp|antigravity-acp)['\"]|['\"]claudeCode['\"]|['\"]_claude/)"
branch="[!=]==?[[:space:]]*$name|$name[[:space:]]*[!=]==?|(^|[^A-Za-z0-9_])(case|is([[:space:]]+not)?)[[:space:]]+$name([[:space:]]*:|[^A-Za-z0-9_]|$)|$name[^=]*=>|(^|[^A-Za-z0-9_])matches![[:space:]]*\(.*$name|\[[[:space:]]*$name[[:space:]]*\]|(\.|string\.)(Equals|Contains|StartsWith|EndsWith|TryGetValue|ContainsKey|includes|startsWith|endsWith)[[:space:]]*\([^)]*$name|$wire"
hits=$(git grep -nE "$branch" -- '*.cs' '*.ts' '*.svelte' '*.rs' \
  ':!dotnet/Assembly.Application/Common/Acp/Quirks/' \
  ':!dotnet/Assembly.Application/Common/Acp/ProviderGlyph.cs' \
  ':!dotnet/Assembly.Application/Common/Agents/AccountContext.cs' \
  ':!dotnet/Assembly.Infrastructure/Updates/CliCommand.cs' \
  ':!dotnet/Assembly.Infrastructure/Updates/CliReleaseSource.cs' \
  ':!dotnet/Assembly.Infrastructure/Updates/UpdateSource.cs' \
  ':!dotnet/Assembly.Infrastructure/Usage/ProviderQuotaService.cs' \
  ':!dotnet/Assembly.Infrastructure/Usage/ProviderQuotaService.OAuth.cs' \
  ':!dotnet/Assembly.Infrastructure/Usage/UsageHistoryIndexer.cs' \
  ':!dotnet/Assembly.Infrastructure/Usage/UsageHistoryStore.cs' \
  ':!dotnet/Assembly.Infrastructure/Transcript/ProviderTranscriptAdapters.cs' \
  ':!dotnet/Assembly.Infrastructure/Engine/Handoff/ClaudeSessionFile.cs' \
  ':!dotnet/Assembly.Infrastructure/Engine/Handoff/CodexSessionFile.cs' \
  ':!dotnet/Assembly.Infrastructure/Helper/HelperApiClient.cs' \
  ':!dotnet/Assembly.Desktop/Serve/DesktopServe.cs' \
  ':!dotnet/Assembly.DevSeed/' \
  ':!dotnet/Assembly.Tests/' \
  ':!app/test/' \
  ':!*.test.ts' \
  ':!*_tests.rs' \
  ':!**/tests.rs' \
  ':!desktop/src/features/session/composer/composer_config_tests/' \
  ':!desktop/src/features/settings/preview/provider_view.rs' \
  ':!scripts/')
rc=$?
[ "$rc" -le 1 ] || { echo "provider branches: git grep failed ($rc); refusing" >&2; exit 2; }
[ -z "$hits" ] && { echo "provider branches: none outside Common/Acp/Quirks/ and the exact sanctioned boundaries"; exit 0; }
while IFS= read -r hit; do
  echo "provider branches: $hit leaks provider logic outside sanctioned boundaries; move generic ACP V1<->V2 translation to dotnet/Assembly.Application/Common/Acp/V1/ and per-provider adapter quirks to dotnet/Assembly.Application/Common/Acp/Quirks/" >&2
done <<<"$hits"
exit 1
