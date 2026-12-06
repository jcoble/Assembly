# Logic Prototype

Build a single self-contained HTML file at `~/Workbox/<task-or-slug>-logic-prototype.html` that lets Jesse or any reviewer drive a state model by clicking buttons. Use this when the question is about **business logic, state transitions, or data shape**.

If the question is visual layout, use [`UI.md`](UI.md) instead.

## Process

### 1. State the question at the top

Write a visible one-paragraph intro at the top of the page naming the exact state model and design question being tested.

### 2. Isolate pure logic in one portable `<script>` block

Write the state model in a clean, DOM-free module block that could lift straight into production later:
- Pure reducer `(state, action) => state`, explicit state machine, or small pure function set.
- Zero DOM reads/writes inside the logic block; the HTML shell calls into it and re-renders.

### 3. Build the self-contained HTML shell

Single file, plain HTML/CSS/inline JS, zero bundler or server:
1. **Title & question** from step 1.
2. **Current state panel**: readable domain-language fields (not a raw JSON wall), highlighting what just changed.
3. **Free-play buttons**: one button per domain action so anyone can poke at transitions in any order (including illegal ones).
4. **Guided walkthrough tabs**: 3–5 concrete scenarios (happy path, race/retry, cancel/rollback, illegal action). Starting a tab resets to a known initial state; each step is a clickable button executing that action.

Keep styling restrained and readable: clean typography, generous spacing, one accent colour, zero looping animations.

### 4. Share, capture verdict, and clean up

1. Open or share the `~/Workbox/<slug>-logic-prototype.html` path.
2. Upload to Google Drive via `~/.local/bin/evidence add` + `evidence publish` and link it on the **Notion task** along with the settled verdict (which transitions changed and why).
3. Fold the validated logic cleanly into production code; never commit the throwaway HTML file or a throwaway branch to git.
