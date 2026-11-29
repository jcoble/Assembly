//! A running turn's activity card: its tool calls as steps, each with how long it ran, and the footer under them
//! ("3 steps · 0:41", or "Step 3 of 5 · 0:41" when the session has a plan). A page carries only an item's newest row, so a step counts from when the item before it in the
//! turn was last written (or the turn started) to its own newest row, or to now while it runs.

use super::item::{Item, ItemKind};
use crate::features::session::rows::tool::ToolState;

/// One step: its item's index and how long it ran, in ms.
#[derive(Clone, Debug, PartialEq)]
pub struct Step {
    pub at: usize,
    pub took_ms: i64,
}

/// The tool calls of `run`, which started at `started_at`, as steps; `now` is the backend clock.
pub fn steps(items: &[Item], run: &str, started_at: i64, now: i64) -> Vec<Step> {
    let mut since = started_at;
    let mut steps = Vec::new();
    for (at, item) in items.iter().enumerate() {
        if item.run_id.as_deref() != Some(run) {
            continue;
        }
        if let ItemKind::Tool { tool, .. } = &item.kind {
            // A running call's newest row is usually its start, which a call that ran beside it and finished first
            // doesn't move.
            let (start, end) = if tool.state == ToolState::Started {
                (since.min(item.at), now)
            } else {
                (since, item.at)
            };
            steps.push(Step {
                at,
                took_ms: (end - start).max(0),
            });
        }
        since = since.max(item.at);
    }
    steps
}

/// Human-readable elapsed working time: "3s", "2m 5s", "1h 2m 5s".
pub fn working_duration(ms: i64) -> String {
    let total_seconds = ms.max(0) / 1000;
    let hours = total_seconds / 3600;
    let minutes = (total_seconds / 60) % 60;
    let seconds = total_seconds % 60;
    match (hours, minutes, seconds) {
        (0, 0, s) => format!("{s}s"),
        (0, m, 0) => format!("{m}m"),
        (0, m, s) => format!("{m}m {s}s"),
        (h, 0, 0) => format!("{h}h"),
        (h, m, 0) => format!("{h}h {m}m"),
        (h, m, s) => format!("{h}h {m}m {s}s"),
    }
}

/// "Working for 3s", "Working for 41s · 1 step", "Working for 2m 5s · 3 steps", or with a plan
/// ("Working for 2m 41s · Step 3 of 5").
pub fn footer(steps: usize, plan: Option<(usize, usize)>, ms: i64) -> String {
    let time = working_duration(ms);
    match (plan, steps) {
        (Some((step, of)), _) => format!("Working for {time} · Step {step} of {of}"),
        (None, 0) => format!("Working for {time}"),
        (None, 1) => format!("Working for {time} · 1 step"),
        (None, _) => format!("Working for {time} · {steps} steps"),
    }
}
