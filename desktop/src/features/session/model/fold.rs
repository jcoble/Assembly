//! `Fold` is a finished turn's work folded under one "Worked for" heading. The prompt, the
//! final reply, errors and notes stay out, and so does anything still waiting on the user or still running. Ported
//! from session/fold.ts (turnFolds, workSummary, toolTitle).

use std::collections::{HashMap, HashSet};

use super::item::{Item, ItemKind};
use super::session_view::SessionView;
use crate::core::ui::ask::payload::AskPayload;
use crate::features::session::rows::tool::ToolState;

#[derive(Clone, Debug, PartialEq)]
pub struct Fold {
    pub run_id: String,
    /// The keys of the items the heading hides while closed.
    pub work: HashSet<String>,
    /// The final reply's key: its copy button and time go under it.
    pub reply: Option<String>,
    /// "ran 3 commands · edited 2 files", lower case: the heading capitalises it when it leads.
    pub summary: String,
    pub duration_ms: Option<i64>,
}

impl Fold {
    /// Whether its final reply is there and finished: the reply then has a meta line, which carries the turn's line.
    pub fn reply_done(&self, items: &[Item]) -> bool {
        let Some(reply) = &self.reply else {
            return false;
        };
        items.iter().any(|item| {
            &item.key == reply && matches!(item.kind, ItemKind::Message { done: true, .. })
        })
    }

    /// Each finished run's fold, by run id. A terminal row can close a run even when its stats are unavailable.
    pub fn all(view: &SessionView, active_run: Option<&str>) -> HashMap<String, Fold> {
        let mut by_run: HashMap<&str, Vec<&Item>> = HashMap::new();
        for item in &view.items {
            let Some(run) = item.run_id.as_deref() else {
                continue;
            };
            if Some(run) != active_run && view.run_has_ended(run) {
                by_run.entry(run).or_default().push(item);
            }
        }
        let mut folds = HashMap::new();
        for (run, run_items) in by_run {
            let reply = run_items
                .iter()
                .rev()
                .find(|item| matches!(item.kind, ItemKind::Message { .. }))
                .map(|item| item.key.clone());
            let work: Vec<&Item> = run_items
                .into_iter()
                .filter(|item| is_work(item) && Some(&item.key) != reply.as_ref())
                .collect();
            if work.is_empty() && reply.is_none() {
                continue;
            }
            let fold = Fold {
                run_id: run.to_string(),
                work: work.iter().map(|item| item.key.clone()).collect(),
                reply,
                summary: if work.is_empty() {
                    String::new()
                } else {
                    Fold::summary(&work)
                },
                duration_ms: if work.is_empty() {
                    None
                } else {
                    view.stats.get(run).and_then(|stats| stats.duration_ms)
                },
            };
            folds.insert(run.to_string(), fold);
        }
        folds
    }

    /// What the hidden work did, by ACP tool kind, with the Assembly helper tools in words.
    pub fn summary(work: &[&Item]) -> String {
        let mut edited = HashSet::new();
        let (mut edits, mut reads, mut commands, mut searches, mut fetches, mut others) =
            (0, 0, 0, 0, 0, 0);
        let (mut failed, mut thinking, mut subagents) = (0, 0, 0);
        let mut helpers = [0; HELPERS.len()];
        let denied = denied(work.iter().copied());
        for item in work {
            let tool = match &item.kind {
                ItemKind::Thinking { .. } => {
                    thinking += 1;
                    continue;
                }
                ItemKind::Subagent { subagent, .. } => {
                    if !subagent.helper {
                        subagents += 1;
                    }
                    continue;
                }
                // A call the user denied didn't run, and didn't fail.
                ItemKind::Tool { item_id, tool } if !denied.contains(item_id.as_str()) => tool,
                _ => continue,
            };
            // Only completed calls count as work done. A failed call is reported only as a failure,
            // and a cancelled or still-running call is omitted (matching mac-command-bar's fold summary).
            match tool.state {
                ToolState::Completed => {}
                ToolState::Failed => {
                    failed += 1;
                    continue;
                }
                ToolState::Cancelled | ToolState::Started => continue,
            }
            if let Some(helper) = helper_of(&tool.name) {
                helpers[helper] += 1;
                continue;
            }
            match tool.kind.as_deref() {
                Some("edit" | "delete" | "move") => {
                    let new_path = tool
                        .path
                        .as_ref()
                        .is_none_or(|path| edited.insert(path.clone()));
                    if new_path {
                        edits += 1;
                    }
                }
                Some("read") => reads += 1,
                Some("execute") => commands += 1,
                Some("search") => searches += 1,
                Some("fetch") => fetches += 1,
                Some("think") => {}
                _ => others += 1,
            }
        }
        let [started, sent, checked, listed] = helpers;
        let parts: Vec<String> = [
            counted(commands, "ran a command", "ran {} commands"),
            counted(edits, "edited a file", "edited {} files"),
            counted(reads, "read a file", "read {} files"),
            counted(searches, "searched once", "searched {} times"),
            counted(fetches, "fetched a page", "fetched {} pages"),
            counted(others, "used a tool", "used {} tools"),
            counted(subagents, "ran a subagent", "ran {} subagents"),
            counted(started, "started a session", "started {} sessions"),
            counted(sent, "sent a message", "sent {} messages"),
            counted(
                checked,
                "checked a session's answer",
                "checked answers {} times",
            ),
            counted(listed, "listed sessions", "listed sessions {} times"),
            counted(failed, "1 call failed", "{} calls failed"),
        ]
        .into_iter()
        .flatten()
        .collect();
        if parts.is_empty() {
            return if thinking > 0 { "Thought" } else { "Worked" }.to_string();
        }
        parts.join(" · ")
    }

    /// A tool row's title and summary: an Assembly helper tool's in words (`mcp__assembly__start_session` is
    /// "Started a helper"), any other by its kind ("Ran", "Edited"…), and a kind without a word keeps the name as its
    /// title. A kind's word never has the name after it: an agent's name for a call ("Editing files") repeats it. A
    /// line is one line: a summary of several lines shows its first, ending in "…".
    pub fn tool_words(
        name: &str,
        kind: Option<&str>,
        summary: Option<&str>,
    ) -> (String, Option<String>) {
        let summary = summary
            .map(str::trim_end)
            .filter(|summary| !summary.is_empty())
            .map(|summary| match summary.split_once('\n') {
                Some((first, _)) => format!("{}…", first.trim_end()),
                None => summary.to_string(),
            });
        if let Some(helper) = helper_of(name) {
            return (HELPERS[helper].1.to_string(), summary);
        }
        let word = match kind {
            Some("execute") => "Ran",
            Some("edit" | "delete" | "move") => "Edited",
            Some("read") => "Read",
            Some("search") => "Searched",
            Some("fetch") => "Fetched",
            _ => return (name.to_string(), summary),
        };
        (word.to_string(), summary)
    }
}

/// The Assembly MCP server's tools, with their row titles: Claude Code calls them `mcp__assembly__<tool>`, Codex
/// `mcp.assembly.<tool>`. The summary counts them in this order.
const HELPERS: [(&str, &str); 4] = [
    ("start_session", "Started a session"),
    ("send_message", "Sent a message"),
    ("message_status", "Checked a session's answer"),
    ("list_sessions", "Listed sessions"),
];

fn helper_of(name: &str) -> Option<usize> {
    let tool = ["mcp__assembly__", "mcp.assembly."]
        .iter()
        .find_map(|prefix| name.strip_prefix(prefix))?;
    HELPERS.iter().position(|(helper, _)| *helper == tool)
}

/// The tool calls the user denied: each permission answered with a reject option names its call.
pub fn denied<'a>(items: impl IntoIterator<Item = &'a Item>) -> HashSet<&'a str> {
    let denies = |ask: &'a AskPayload| {
        let picked = ask.answer.as_ref()?["optionId"].as_str()?;
        let option = ask.options.iter().find(|it| it.option_id == picked)?;
        option
            .kind
            .starts_with("reject")
            .then_some(ask.tool_call_id.as_deref()?)
    };
    (items.into_iter())
        .filter_map(|item| match &item.kind {
            ItemKind::Ask { ask, .. } => denies(ask),
            _ => None,
        })
        .collect()
}

fn is_work(item: &Item) -> bool {
    match &item.kind {
        // Keep Thinking outside finished tool folds so thought traces stay visible alongside the reply.
        ItemKind::Tool { .. } | ItemKind::Message { .. } => true,
        ItemKind::Task { task, .. } => task.state != "running",
        ItemKind::Subagent { subagent, .. } => subagent.state == "idle",
        ItemKind::Ask { ask, .. } => ask.state != "open",
        _ => false,
    }
}

/// `one` for a count of one, `many` with the count in place of `{}`, nothing for none.
fn counted(count: usize, one: &str, many: &str) -> Option<String> {
    match count {
        0 => None,
        1 => Some(one.to_string()),
        _ => Some(many.replace("{}", &count.to_string())),
    }
}
