#!/usr/bin/env bash
# User-facing Assembly UI copy uses "session" instead of "thread" (excluding PR review threads).
# Checks only added/modified lines on staged commits (LINT_STAGED_ONLY=1) or pull requests (LINT_BASE=<sha>).
# Full-tree runs without LINT_STAGED_ONLY or LINT_BASE exit 0 cleanly so pre-existing main lines do not break CI.
cd "$(dirname "$0")/../.."
exec node scripts/lint-ui-terminology.ts
