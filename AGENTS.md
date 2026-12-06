[Notion](https://app.notion.com/p/409394b0689d8197a38efdfb8d400f84) is the sole source of truth for Assembly tasks, specs, plans, decisions, and documentation. Nothing is documented in git, and never strand specs, plans, or matrices in `brain/` artifacts. Task material goes on its Command Center task (`Project = Assembly`, DB `6950f6d3-79d0-4821-b59f-a2a813d43e78`, data source `f62084c0-3d33-4560-8fce-de2834807ca3`, Project page `406394b0-689d-8162-a0a4-c21e11a6d23a`); reusable docs go in the Notion Library. Screenshots and videos go on Google Drive (`evidence`), linked from the task and PR.

# Assembly instructions

These rules add to the unified global instructions in the `jcoble-workflow` plugin / `~/.codex/AGENTS.md` (synced via `node scripts/sync-agent-kit.ts`). When `mac-command-bar` is also mounted as a workspace, this `Assembly/AGENTS.md` supersedes `mac-command-bar/AGENTS.md` for all Assembly work.

Before changing files under a subfolder, read its rules: `desktop/AGENTS.md`, `dotnet/AGENTS.md`, `web/AGENTS.md`, `scripts/AGENTS.md`.

## Architecture (4-layer stack)

Assembly is an open-source desktop workbench: half IDE and half chat with AI coding agents, with orchestration, workflows, editor, terminal, Git, and browser.

- **C# `.NET 10` backend (`dotnet/`)**: `Assembly.Engine` is the authority for operational state and transitions (sessions, workflows, the rail, the Build Board). The UI shows state pushed by the backend. Local and offline use must work; remotes are optional.
- **Rust GPUI desktop (`desktop/`)**: Native desktop host, GPUIKit chat/composer surface, and remote relay.
- **SvelteKit 5 FSD v2.1 hybrid shell (`web/`)**: Rail, files, git, terminal, browser, settings, and Build Board over the backend WebSocket.
- **Flutter Android phone client (`mobile/` + `dotnet/Assembly.Infrastructure/Phone/`)**: Phone **is ported** and live (`/phone/v1`). Never write `"Phone client (not yet ported)"`; only note `"Phone APK not rebuilt/tested for this change"` under `Not covered` when applicable.

## Rules for all code

- Read [Assembly Coding Practices](https://app.notion.com/p/41e394b0689d812d8e77da536e185228) before writing code.
- **One way only**: delete old mechanisms in the change introducing their replacement. Every source file stays `<= 600` lines.
- **Cancel what nobody needs**: every async task, background job, timer, watcher, and lease has an owner that stops it.
- **Fast and light**: idle CPU `< 1%`, low RAM/GPU, responsive UI, bounded payloads (`< 4 MiB` socket frames). An idle feature uses nothing; never leave repeating spinners or animation loops running at rest.
- **Providers & API keys**: Default to signed-in provider subscriptions — Claude Code, Codex, and Antigravity via ACP are all allowed for top-level chat and sub-agents (`agy acp`, native sub-agents, MCP helpers). Headless `agy -p` / `--print` / `--prompt` is not used (owner preference). Optional user-added OpenAI-compatible API key providers are supported while Anthropic and Google remain subscription-only.
- **Adapter boundary**: Provider quirks stay behind the adapter boundary (`dotnet/Assembly.Infrastructure/Providers/`, `ProviderTranscriptAdapters.cs`, `ProviderQuotaService.cs`, `AccountContext.cs`, `agents.json`) — zero provider-name branching in `web/src/`, `desktop/src/`, or `Assembly.Engine/`. Adapters are stock: never patch one. Idle adapters are disposable: resume the provider session instead of keeping a process alive. Maintain daily packaging of upstream ACP adapter releases.
- **UI terminology**: User-facing UI always says **`session` / `sessions`**, never `"thread"`.

## Tasks, lanes, and workflows

- Use `capture-task` for new Command Center tasks: `Status: "To Do"` (never `"Todo"`), immediately patch `"title"` to **`[TSK-XXXX] - <Title>`**, and write a complete body.
- Use `assembly-orchestrate` for end-to-end implementation, review, verification, and shipping, and `committee` for major product flows, architecture, or UX polish passes. Curated global skills (`diagnosing-bugs`, `code-review`, `codebase-design`, `improve-codebase-architecture`, `prototype`, `retro`, `wizard`, `writing-for-agents`) live in `jcoble-workflow`.
- Create isolated worktrees with `scripts/lane.sh new <slug>`. One owner per feature until done; never clone an active session. Keep the Notion Live Runbook (`<= 6,500` chars) current as coordination state.
- Commit, push, and open/update PRs as `jcoble-agents` (`GH_CONFIG_DIR=$HOME/.config/gh-agents`). Jesse (`jcoble`) previews PRs locally on Mac via `pnpm try-pr <pr-num>` (`scripts/try-pr.ts`) and owns all merges to `main`.

## Tests, pull requests, and verification

- **3-Kind test rule**: write a test only when it is one of three kinds — **Kind 1**: something the app cannot show by use (concurrency, races, cancellation, restarts, dropped connections, large data, hard edge cases); **Kind 2**: a bug regression that fails before the fix and passes after; **Kind 3**: one of a few highest-level tests of what the user gets from a usable feature (the socket, or the panel against a scripted backend). Never test labels, wording, layout, constants, styling, or mock wiring, and write no pinning test until Jesse calls the feature done ([Coding Practices, Tests](https://app.notion.com/p/41e394b0689d812d8e77da536e185228)).
- A task's "Testing Decisions" section names the tests its feature gets; every PR lists added tests with one 3-Kind reason each.
- Never alter a kept test's assertion just to make it pass. When behavior intentionally changes, include `TEST-CHANGE: <test>: <reason>` in the commit message (reviewers reject `"to match the code"`).
- Run focused tests locally while building; full suites run on GitHub CI (`gh workflow run ci.yml --ref <branch>` for drafts).
- One complete feature per PR; describe affected providers (one line each) and one rough user-flow paragraph in the PR body.
- **Zero-workaround real-window verification**: Every ready PR gets line-by-line diff review, one GitHub Codex review, and one fresh independent `pro` check in the real native `assembly-desktop` window (`scripts/bench.sh`) with visually inspected screenshots, auto-sliced chaptered video proofs (`<= 120s`), and receipt-gated `gh pr ready` (see `assembly-orchestrate`). Never downgrade a `BLOCKED` required check into `Not covered`.
- **Locked paths**: Only Jesse may OK changes to `scripts/locked-paths.txt` or `.agents/hooks.json` (via `.pinned-approvals`).

## Where things run

| | Mac | Workbox |
| --- | --- | --- |
| Repo | `/Users/blackcolours/dev/work/Assembly` | `/home/blackcolours/dev/work/Assembly` |
| Worktrees | `/Volumes/Files/assembly-worktrees/<slug>` (fallback `/Users/blackcolours/dev/work/worktrees/Assembly/<slug>`) | `/home/blackcolours/dev/work/worktrees/Assembly/<slug>` |

Use isolated app data with realistic seed data; never touch Jesse's live `~/assembly-dotnet` or macOS production data. Remote tests connect only to `workbox-test`, never saved machines. Workbox `/tmp` is disk-backed; do not reconfigure mounts.

## Notion references

- Issue tracker: [Agent skills: issue tracker](https://app.notion.com/p/41f394b0689d815e9507d846a920f0a4)
- Triage labels: [Agent skills: triage labels](https://app.notion.com/p/41f394b0689d815d9d54c38f04e065c8)
- Domain docs & ADRs: [Agent skills: domain docs](https://app.notion.com/p/41f394b0689d8197bd1ee2be4865f58c)
- Model routing: [Which model does which work](https://app.notion.com/p/41f394b0689d81908bbceecaab2600a9)
