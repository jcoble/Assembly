---
name: wizard
description: >-
  Generate an interactive bash wizard that walks a human step by step through manual
  procedures only a human can perform: infrastructure provisioning, OAuth/provider login,
  Apple/release signing, CI secrets, DNS/VPS cutovers, or one-off migrations. Never use
  for steps the agent can automate itself.
---

# Wizard

A **wizard** is a bash script that walks a human, stage by stage, through a manual procedure that is tedious to do by hand and tedious to re-explain every time. It opens each URL, states exactly what to click and copy, captures secrets safely (hidden input), writes values idempotently (`.env`, `gh secret`, `gh variable`), confirms irreversible actions, and prints a summary.

All UX plumbing already lives in [`template.sh`](template.sh): screen-clearing stages, progress counters, cross-platform `open_url` (Linux/macOS/WSL), `ask` / `ask_secret`, idempotent `write_env` (`0600`), `set_secret` / `set_var`, `pause`, `confirm`, and `finish`. **Never hand-edit the library above the `STAGES` marker** — only author the stages inside `run_wizard`.

Ephemeral by default: write one-off wizards outside git (e.g., `~/Workbox/<slug>-wizard.sh`) and delete them when finished. Commit a wizard to `scripts/` only when Jesse explicitly asks for a repeatable repo setup script (and document usage in the project's Notion Library, not git docs).

## Process

### 1. Scope the procedure

Read the repo first (`.env.example`, `.github/workflows/*`, infrastructure/signing scripts, deploy configs) to enumerate every manual human action and every `secrets.*` / `vars.*` value required.

Confirm the ordered stage list with the user:
- Exact stage order and dependency sequence.
- For each captured value: source (which dashboard/URL), destination (`.env`, GitHub secret/variable, or pure action), and whether it is secret (`ask_secret`).
- Every irreversible cutover step that requires a `confirm` gate.

### 2. Map each stage's journey

Write exact click paths per stage (URL to open, menu path, value to copy, variable name). If a third-party UI path is uncertain, check docs or ask — never invent steps.

### 3. Author the wizard

1. Copy [`template.sh`](template.sh) to the target path (`~/Workbox/<slug>-wizard.sh` by default).
2. Replace the example stage inside `run_wizard` with one focused `stage` per manual task and set `TOTAL_STAGES` to match.
3. Open the URL (`open_url`) before asking for its value; use `ask_secret` for all secrets; `write_env` persisted local values; `set_secret` only values CI requires; gate every irreversible action with `confirm`.
4. Keep each stage short so nothing scrolls off screen. Keep all stages inside `run_wizard` and preserve the final `run_wizard "$@"; exit` line.

### 4. Verify statically and hand off

- Run `bash -n <script>` (and `shellcheck <script>` if installed).
- Run `chmod +x <script>`.
- Do **not** execute it end-to-end (it opens browsers and blocks on interactive stdin). Trace statically that every captured variable lands in its intended `.env` / GitHub secret name matching CI exactly.
- Give the user the exact command to run (`bash ~/Workbox/<slug>-wizard.sh`).
