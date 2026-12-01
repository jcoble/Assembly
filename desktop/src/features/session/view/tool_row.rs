//! `ToolRow` draws a tool call: its step line (`StepRow`: sign, title, summary, line counts), and, opened as an
//! `ExpandRow` (pane_expand.rs), the command it ran, its output tail and diff from `rows/tool`. The detail is read
//! when it opens and again only when the call's state changes (an edit's diff once the edit finishes). A long diff
//! shows its first lines until shown in full. The path its line shows is a link that opens the file. Replaces
//! chat/Tool.svelte and chat/tools/tool.ts.

use crate::core::theme::text::{TextRole, TextRoleExt as _};
use gpui_kit::assets::IconName as Glyph;
use gpui_kit::component::ActiveTheme as _;
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use std::path::{Component, Path, PathBuf};

use crate::core::intents::open_file::{OpenFile, OpenFileDiff};
use crate::core::socket::row_source::ExpectedRowSource;

use super::session_action::{OnAction, SessionAction};
use super::step_row::{StepRow, StepState};
use crate::components::scroll_box::CappedScrollBox;
use crate::features::session::model::fold::Fold;
use crate::features::session::model::kept::Kept;
use crate::features::session::rows::tool::{ToolDetail, ToolPayload, ToolState};

/// A diff past this many lines shows its first `DIFF_SHOWN` until shown in full.
pub const DIFF_FOLD: usize = 20;
pub const DIFF_SHOWN: usize = 12;
/// The most output lines an open tool shows, from its end.
pub const OUTPUT_TAIL: usize = 200;
/// Maximum height of an expanded tool detail pane before inner scrolling kicks in (7 × 30 px on the 10 px grid).
const DETAIL_MAX_HEIGHT: Pixels = px(210.);

#[derive(Clone)]
pub struct ToolRow {
    /// The item's key, which its toggle sends.
    pub key: String,
    pub tool: ToolPayload,
    pub kept: Kept,
    /// It's in the running turn's activity card, with how long it has run: only there does a started call spin.
    pub took_ms: Option<i64>,
    /// The user denied it: it didn't run, so it isn't drawn as failed.
    pub denied: bool,
    pub on_action: OnAction,
    /// The session its file path opens in, and the source it was read from; `None` with no session.
    pub session: Option<String>,
    pub expected_source: Option<ExpectedRowSource>,
}

/// The diff's lines to show, and how many are hidden.
pub fn diff_lines(diff: &str, all: bool) -> (Vec<&str>, usize) {
    let lines: Vec<&str> = diff.lines().collect();
    if all || lines.len() <= DIFF_FOLD {
        return (lines, 0);
    }
    let hidden = lines.len() - DIFF_SHOWN;
    (lines[..DIFF_SHOWN].to_vec(), hidden)
}

/// The command a call ran, from its arguments' JSON: what an open tool shows of its input. Other arguments show nothing,
/// as in the web app.
pub fn command_of(input: &str) -> Option<String> {
    let input: serde_json::Value = serde_json::from_str(input).ok()?;
    let command = ["command", "cmd"]
        .into_iter()
        .find_map(|key| input.get(key))?;
    if let Some(text) = command.as_str() {
        return Some(text.to_string());
    }
    // Codex sends a command as its argv, as ToolSummary.cs reads it.
    let argv = command.as_array()?.iter().map(serde_json::Value::as_str);
    argv.collect::<Option<Vec<_>>>()
        .map(|parts| parts.join(" "))
}

/// A path's last two parts ("notes/plan.md"), for a tool line.
pub fn short_path(path: &str) -> String {
    let parts: Vec<&str> = path
        .split(['/', '\\'])
        .filter(|part| !part.is_empty())
        .collect();
    parts[parts.len().saturating_sub(2)..].join("/")
}

/// What a tool line shows after its title: its summary, else its path; a path as its last two parts.
pub fn line_summary(tool: &ToolPayload) -> Option<String> {
    if let Some(path) = shown_path(tool) {
        return Some(short_path(path));
    }
    match (&tool.summary, &tool.path) {
        (Some(summary), Some(path)) if summary != path => Some(summary.clone()),
        (_, Some(path)) => Some(short_path(path)),
        (summary, None) => summary.clone(),
    }
}

/// The file a tool line's summary names, which opens as a link: a file call with no custom summary (where the line
/// displays the path directly), or a summary matching the path before the backend joined it onto the call's folder and
/// folded `.` and `..`. A folder or search pattern isn't one, nor a path still holding `.` or `..`, which can't open.
pub fn shown_path(tool: &ToolPayload) -> Option<&str> {
    let path = tool.path.as_deref()?;
    let file_kind = matches!(
        tool.kind.as_deref(),
        Some("read" | "edit" | "delete" | "move")
    );
    let plain = Path::new(path)
        .components()
        .all(|part| !matches!(part, Component::CurDir | Component::ParentDir));
    if !file_kind || !plain {
        return None;
    }
    match tool
        .summary
        .as_deref()
        .filter(|summary| !summary.is_empty())
    {
        None => Some(path),
        Some(summary) => {
            let joined = !Path::new(summary).has_root() && ends_in(path, summary);
            (summary == path || joined).then_some(path)
        }
    }
}

/// Whether `path` ends in the relative `summary` once that's folded as the backend folds a join: `.` dropped, each
/// `..` taking off the part before it, and a `..` with nothing before it dropped, since it climbed into the call's
/// folder. `../lib/./a.rs` is folded to `lib/a.rs`.
fn ends_in(path: &str, summary: &str) -> bool {
    let mut parts: Vec<&std::ffi::OsStr> = Vec::new();
    for part in Path::new(summary).components() {
        match part {
            Component::Normal(name) => parts.push(name),
            Component::ParentDir => _ = parts.pop(),
            _ => {}
        }
    }
    !parts.is_empty() && Path::new(path).ends_with(parts.iter().collect::<PathBuf>())
}

/// A run that failed (not one the user denied, which didn't run): its line reads "Failed to run" and it opens to its
/// output, as the mock's red line.
pub fn failed_run(tool: &ToolPayload, denied: bool) -> bool {
    tool.state == ToolState::Failed && !denied && tool.kind.as_deref() == Some("execute")
}

/// A tool line's title and summary: its kind's word (`Fold::tool_words`), "Failed to run" for a failed run.
pub fn line_words(tool: &ToolPayload, denied: bool) -> (String, Option<String>) {
    let summary = line_summary(tool);
    let (title, summary) = Fold::tool_words(&tool.name, tool.kind.as_deref(), summary.as_deref());
    match failed_run(tool, denied) {
        true => ("Failed to run".to_string(), summary),
        false => (title, summary),
    }
}

/// The output's last `OUTPUT_TAIL` lines.
pub fn output_tail(output: &str) -> &str {
    let mut at = output.len();
    let body = output.strip_suffix('\n').unwrap_or(output);
    for (count, (ix, _)) in body.rmatch_indices('\n').enumerate() {
        if count + 1 == OUTPUT_TAIL {
            at = ix + 1;
            break;
        }
    }
    if at == output.len() {
        output
    } else {
        &output[at..]
    }
}

impl ToolRow {
    /// Non-failed file tools (Edited, Read, Created, Deleted, Moved) navigate straight to the file or diff via hover
    /// buttons instead of expanding inline diffs in Chat; failed calls and non-file tools still expand inline.
    pub fn opens_inline(&self) -> bool {
        self.tool.has_detail
            && !(shown_path(&self.tool).is_some() && self.tool.state != ToolState::Failed)
    }

    /// Its step line: sign, title, summary, line counts and time, with a chevron turned `chevron` of the way for a call
    /// that opens.
    pub fn line(&self, chevron: Option<f32>, cx: &App) -> StepRow {
        let theme = cx.theme();
        let (success, danger) = (theme.success, theme.danger);
        let state = match self.tool.state {
            ToolState::Started if self.took_ms.is_some() => StepState::Running,
            ToolState::Started => StepState::Unfinished,
            ToolState::Failed if self.denied => StepState::Unfinished,
            ToolState::Completed => StepState::Done,
            ToolState::Failed => StepState::Failed,
            ToolState::Cancelled => StepState::Unfinished,
        };
        let tags = [
            self.tool
                .added
                .filter(|n| *n > 0)
                .map(|added| div().text_color(success).child(format!("+{added}"))),
            self.tool
                .removed
                .filter(|n| *n > 0)
                .map(|removed| div().text_color(danger).child(format!("-{removed}"))),
        ]
        .into_iter()
        .flatten()
        .map(IntoElement::into_any_element)
        .collect();
        let (title, summary) = line_words(&self.tool, self.denied);
        let file_path = shown_path(&self.tool).map(SharedString::from);
        StepRow {
            id: SharedString::from(format!("{}:line", self.key)),
            state,
            // The timeline's line shows what kind of call it was; the activity card keeps its done and failed marks.
            glyph: self
                .took_ms
                .is_none()
                .then(|| glyph(self.tool.kind.as_deref())),
            title: title.into(),
            summary: summary.map(Into::into),
            file_path,
            summary_action: self.path_link(),
            diff_action: self.diff_link(),
            tags,
            took_ms: self.took_ms,
            chevron,
        }
    }

    /// Opening the file its line shows, through the `OpenFile` listener, which sends an absolute or `~` path to the one
    /// resolver.
    fn path_link(&self) -> Option<Box<dyn Action>> {
        let session = self.session.as_deref().unwrap_or_default();
        let open = OpenFile::link(
            session,
            shown_path(&self.tool)?,
            self.expected_source.clone(),
        )?;
        Some(Box::new(open))
    }

    /// Opening the file's diff in Changes when clicking its `+N -M` hover button.
    fn diff_link(&self) -> Option<Box<dyn Action>> {
        let has_counts =
            self.tool.added.is_some_and(|n| n > 0) || self.tool.removed.is_some_and(|n| n > 0);
        if !has_counts {
            return None;
        }
        let session = self.session.as_deref().unwrap_or_default();
        let open = OpenFileDiff::link(
            session,
            shown_path(&self.tool)?,
            self.expected_source.clone(),
        )?;
        Some(Box::new(open))
    }

    /// What it shows open: its detail once read, nothing before.
    pub fn body(&self, cx: &App) -> AnyElement {
        match &self.kept.detail {
            Some((_, detail)) => self.detail(detail, cx).into_any_element(),
            None => div().into_any_element(),
        }
    }

    fn detail(&self, detail: &ToolDetail, cx: &App) -> Div {
        let theme = cx.theme();
        // The mock's `.out`: a box 10 px round, a shade lighter than the panel, 12 px code at 1.5, muted.
        let block = || {
            div()
                .px_3()
                .py(px(9.))
                .rounded(px(10.))
                .border_1()
                .border_color(theme.border)
                .bg(theme.group_box.opacity(0.5))
                .font_family(theme.mono_font_family.clone())
                .text_role(TextRole::Meta, cx)
                .line_height(relative(1.5))
                .text_color(theme.muted_foreground)
                .overflow_x_hidden()
        };
        // Cap expanded tool output/diff height with inner vertical scroll + scrollbar so opening a tool never bounces chat.
        let mut inner = CappedScrollBox::new(
            SharedString::from(format!("{}:detail", self.key)),
            DETAIL_MAX_HEIGHT,
        )
        .gap(px(10.));
        if let Some(command) = detail.input.as_deref().and_then(command_of) {
            inner = inner.child(block().child(command));
        }
        if let Some(output) = detail.output.as_deref().filter(|output| !output.is_empty()) {
            inner = inner.child(block().child(output_tail(output).to_string()));
        }
        if let Some(diff) = detail.diff.as_deref().filter(|diff| !diff.is_empty()) {
            let (lines, hidden) = diff_lines(diff, self.kept.all_diff);
            let (added, removed) = (theme.success, theme.danger);
            let mut shown = block();
            for line in lines {
                let color = match line.chars().next() {
                    Some('+') => Some(added),
                    Some('-') => Some(removed),
                    _ => None,
                };
                shown = shown.child(
                    div()
                        .when_some(color, |line, color| line.text_color(color))
                        .child(line.to_string()),
                );
            }
            inner = inner.child(shown);
            if hidden > 0 {
                let (key, on_action) = (self.key.clone(), self.on_action.clone());
                inner = inner.child(
                    div()
                        .id(SharedString::from(format!("{}:all-diff", self.key)))
                        .text_role(TextRole::Meta, cx)
                        .text_color(theme.link)
                        .cursor_pointer()
                        .on_click(move |_, window, cx| {
                            on_action(SessionAction::ShowAllDiff { key: key.clone() }, window, cx)
                        })
                        .child(format!("Show {hidden} more lines")),
                );
            }
        }
        if detail.truncated {
            inner = inner.child(
                div()
                    .text_role(TextRole::Meta, cx)
                    .text_color(theme.muted_foreground)
                    .child("The backend cut this output short."),
            );
        }
        div()
            .ml(px(7.))
            .pl(px(15.))
            .py(px(5.))
            .border_l_1()
            .border_color(theme.border)
            .child(inner)
    }
}

/// A call's icon on its line, by its ACP kind.
fn glyph(kind: Option<&str>) -> Glyph {
    match kind {
        Some("execute") => Glyph::Terminal,
        Some("edit" | "delete" | "move") => Glyph::Pencil,
        Some("read") => Glyph::FileText,
        Some("search") => Glyph::Search,
        Some("fetch") => Glyph::Globe,
        _ => Glyph::Wrench,
    }
}

#[cfg(test)]
#[path = "tool_row_tests.rs"]
mod tests;
