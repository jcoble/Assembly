//! `PlanCard` sits directly above the composer: a centred pill reading "Step 2 / 5 · 3 files changed +40 −2"
//! (or "7 files changed +124 −18" when there is no plan) with an upward popover listing plan steps and/or the
//! Antigravity-style changed-files summary (each file with its +added/−removed counts, clickable to open).
//! Replaces PlanChip.svelte.

use crate::core::intents::open_file::OpenFile;
use crate::core::socket::row_source::ExpectedRowSource;
use crate::core::theme::look::Look;
use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::core::ui::spinner::Spinner;
use gpui_kit::assets::IconName as Glyph;
use gpui_kit::component::{ActiveTheme as _, Icon, Sizable as _, h_flex, v_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use super::item_row::chat_column;
use super::session_action::{OnAction, SessionAction};
use crate::features::session::model::item::{Item, ItemKind};
use crate::features::session::rows::plan::{PlanItem, PlanStatus};
use crate::features::session::rows::tool::ToolState;

#[derive(IntoElement)]
pub struct PlanCard {
    pub items: Vec<PlanItem>,
    pub changes: Option<FileChanges>,
    /// Per-file summary for the newest turn, rendered inside the upward popover when expanded.
    pub changed_files: Vec<FileChange>,
    /// Session id for opening a clicked file from the changed-files list.
    pub session: SharedString,
    pub expected_source: Option<ExpectedRowSource>,
    pub open: bool,
    /// Whether the session is working now. A turn stopped with a step still in progress must not keep spinning.
    pub running: bool,
    pub on_action: OnAction,
}

/// How many files the newest turn touched, and by how many lines.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct FileChanges {
    pub files: usize,
    pub added: i64,
    pub removed: i64,
}

/// One distinct file changed during the newest turn, with its summed diff line counts.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FileChange {
    pub path: String,
    pub added: i64,
    pub removed: i64,
}

/// The step the agent is on, from 1: the one in progress, else the first pending, else the last.
pub fn current_step(items: &[PlanItem]) -> usize {
    let at = |status| items.iter().position(|item| item.status == status);
    at(PlanStatus::InProgress)
        .or_else(|| at(PlanStatus::Pending))
        .map_or(items.len(), |at| at + 1)
}

/// The totals back to the newest message the user sent, from tools that finished and said they changed a file.
pub fn turn_file_changes(items: &[Item]) -> Option<FileChanges> {
    let mut paths = std::collections::HashSet::new();
    let mut changes = FileChanges::default();
    for item in items.iter().rev() {
        match &item.kind {
            ItemKind::User { .. } => break,
            ItemKind::Tool { item_id, tool }
                if tool.state == ToolState::Completed
                    && (tool.added.is_some()
                        || tool.removed.is_some()
                        || (tool.kind.as_deref() == Some("edit") && tool.path.is_some())) =>
            {
                paths.insert(tool.path.as_deref().unwrap_or(item_id));
                changes.added += tool.added.unwrap_or(0);
                changes.removed += tool.removed.unwrap_or(0);
            }
            _ => {}
        }
    }
    changes.files = paths.len();
    (changes.files > 0).then_some(changes)
}

/// Distinct files changed since the newest user message, with aggregated `+added` / `−removed` per file.
pub fn turn_changed_files(items: &[Item]) -> Vec<FileChange> {
    let mut index_by_path: std::collections::HashMap<String, usize> =
        std::collections::HashMap::new();
    let mut list: Vec<FileChange> = Vec::new();
    // Walk from the newest user prompt forward so files appear in the order the agent edited them.
    let start = items
        .iter()
        .rposition(|item| matches!(item.kind, ItemKind::User { .. }))
        .map_or(0, |at| at + 1);
    for item in &items[start..] {
        let ItemKind::Tool { item_id, tool } = &item.kind else {
            continue;
        };
        if tool.state != ToolState::Completed
            || (tool.added.is_none()
                && tool.removed.is_none()
                && !(tool.kind.as_deref() == Some("edit") && tool.path.is_some()))
        {
            continue;
        }
        let path = tool
            .path
            .clone()
            .filter(|p| !p.is_empty())
            .unwrap_or_else(|| item_id.clone());
        let added = tool.added.unwrap_or(0);
        let removed = tool.removed.unwrap_or(0);
        if let Some(&idx) = index_by_path.get(&path) {
            list[idx].added += added;
            list[idx].removed += removed;
        } else {
            index_by_path.insert(path.clone(), list.len());
            list.push(FileChange {
                path,
                added,
                removed,
            });
        }
    }
    list
}

/// Splits `"src/foo/bar.rs"` into `("bar.rs", Some("src/foo"))` for compact two-tone file rows.
fn split_file_path(path: &str) -> (&str, Option<&str>) {
    match path.rsplit_once(['/', '\\']) {
        Some((dir, name)) if !name.is_empty() => (name, (!dir.is_empty()).then_some(dir)),
        _ => (path, None),
    }
}

/// One mark for a step in the pill and the panel: an open ring waiting, the spinner while it runs, a disc once done.
fn mark(status: PlanStatus, spin: bool, cx: &App) -> AnyElement {
    let accent = cx.theme().primary;
    let disc = div().m(px(1.)).size(px(12.)).flex_none().rounded_full();
    match status {
        PlanStatus::InProgress if spin => Spinner::new()
            .with_size(px(14.))
            .color(accent)
            .isolated("plan:spinner")
            .into_any_element(),
        PlanStatus::InProgress => Icon::new(Glyph::CircleDot)
            .size(px(14.))
            .text_color(accent)
            .into_any_element(),
        PlanStatus::Pending => disc
            .border_1()
            .border_color(cx.theme().muted_foreground)
            .into_any_element(),
        PlanStatus::Completed => disc.bg(accent).into_any_element(),
    }
}

fn panel(
    items: &[PlanItem],
    changes: Option<FileChanges>,
    changed_files: &[FileChange],
    session: &str,
    expected_source: Option<&ExpectedRowSource>,
    running: bool,
    cx: &App,
) -> Div {
    let theme = cx.theme();
    let look = Look::of(cx);
    let (foreground, muted) = (theme.foreground, theme.muted_foreground);
    let (success, danger, hover) = (theme.success, theme.danger, look.fill_hover);
    let steps: Vec<AnyElement> = items
        .iter()
        .map(|item| {
            h_flex()
                .items_start()
                .gap(px(10.))
                .text_color(match item.status {
                    PlanStatus::InProgress => foreground,
                    PlanStatus::Pending => muted,
                    PlanStatus::Completed => muted.opacity(0.7),
                })
                .when(item.status == PlanStatus::InProgress, |step| {
                    step.font_weight(FontWeight::MEDIUM)
                })
                .child(mark(item.status, running, cx))
                .child(div().min_w_0().child(item.text.clone()))
                .into_any_element()
        })
        .collect();
    let file_rows: Vec<AnyElement> = changed_files
        .iter()
        .enumerate()
        .map(|(ix, file)| {
            let (name, dir) = split_file_path(&file.path);
            let open = OpenFile::link(session, &file.path, expected_source.cloned());
            h_flex()
                .id(SharedString::from(format!("plan-file:{ix}")))
                .w_full()
                .min_w_0()
                .items_center()
                .justify_between()
                .gap_3()
                .px_2()
                .py(px(5.))
                .rounded(px(6.))
                .when_some(open, |row, action| {
                    row.cursor_pointer()
                        .hover(move |row| row.bg(hover))
                        .on_click(move |_, window, cx| {
                            window.dispatch_action(Box::new(action.clone()), cx);
                        })
                })
                .child(
                    h_flex()
                        .min_w_0()
                        .flex_1()
                        .items_center()
                        .gap_2()
                        .child(Icon::new(Glyph::File).size(px(13.)).text_color(look.text_3))
                        .child(
                            div()
                                .flex_none()
                                .font_weight(FontWeight::MEDIUM)
                                .text_color(look.text_1)
                                .child(name.to_string()),
                        )
                        .when_some(dir, |left, dir| {
                            left.child(
                                div()
                                    .min_w_0()
                                    .truncate()
                                    .text_role(TextRole::Meta, cx)
                                    .text_color(look.text_3)
                                    .child(dir.to_string()),
                            )
                        }),
                )
                .when(file.added + file.removed > 0, |row| {
                    row.child(
                        h_flex()
                            .flex_none()
                            .gap_2()
                            .text_role(TextRole::Meta, cx)
                            .when(file.added > 0, |counts| {
                                counts.child(
                                    div().text_color(success).child(format!("+{}", file.added)),
                                )
                            })
                            .when(file.removed > 0, |counts| {
                                counts.child(
                                    div().text_color(danger).child(format!("−{}", file.removed)),
                                )
                            }),
                    )
                })
                .into_any_element()
        })
        .collect();
    let has_plan = !steps.is_empty();
    let has_files = !file_rows.is_empty();
    let files_header = changes.map(|summary| {
        let word = if summary.files == 1 { "file" } else { "files" };
        h_flex()
            .w_full()
            .items_center()
            .justify_between()
            .px_2()
            .pb(px(2.))
            .text_role(TextRole::Meta, cx)
            .text_color(look.text_2)
            .child(
                div()
                    .font_weight(FontWeight::MEDIUM)
                    .child(format!("{} {word} changed", summary.files)),
            )
            .when(summary.added + summary.removed > 0, |header| {
                header.child(
                    h_flex()
                        .gap_2()
                        .child(
                            div()
                                .text_color(success)
                                .child(format!("+{}", summary.added)),
                        )
                        .child(
                            div()
                                .text_color(danger)
                                .child(format!("−{}", summary.removed)),
                        ),
                )
            })
    });
    // Fills the chip's width only to centre the panel; the panel alone takes the mouse.
    div()
        .absolute()
        .left_0()
        .right_0()
        .bottom(relative(1.))
        .pb(px(8.))
        .flex()
        .justify_center()
        .child(
            v_flex()
                .occlude()
                .w_full()
                .min_w(px(280.))
                .max_w(px(580.))
                .px(px(12.))
                .py(px(10.))
                .gap(px(8.))
                .rounded(px(12.))
                .border_1()
                .border_color(look.popover_edge)
                .bg(theme.popover)
                .shadow_lg()
                .text_role(TextRole::Body, cx)
                .when(has_plan, |card| {
                    card.child(v_flex().px_1().gap(px(8.)).children(steps))
                })
                .when(has_plan && has_files, |card| {
                    card.child(div().w_full().h(px(1.)).bg(look.hairline))
                })
                .when(has_files, |card| {
                    card.child(
                        v_flex().gap(px(2.)).children(files_header).child(
                            v_flex()
                                .id("plan-changed-files")
                                .max_h(px(260.))
                                .overflow_y_scroll()
                                .gap(px(1.))
                                .children(file_rows),
                        ),
                    )
                }),
        )
}

impl RenderOnce for PlanCard {
    fn render(self, _window: &mut Window, cx: &mut App) -> impl IntoElement {
        let on_action = self.on_action.clone();
        let has_plan = !self.items.is_empty();
        let expandable = has_plan || !self.changed_files.is_empty();
        let current = self.items.get(current_step(&self.items).wrapping_sub(1));
        let step = current.map(|item| {
            (
                mark(item.status, self.running, cx),
                format!("Step {} / {}", current_step(&self.items), self.items.len()),
            )
        });
        let panel = (expandable && self.open).then(|| {
            panel(
                &self.items,
                self.changes,
                &self.changed_files,
                &self.session,
                self.expected_source.as_ref(),
                self.running,
                cx,
            )
        });
        let theme = cx.theme();
        let look = Look::of(cx);
        let (popover, hover, muted) = (theme.popover, look.fill_hover, theme.muted_foreground);
        let (success, danger) = (theme.success, theme.danger);
        let changes = self.changes.map(|changes| {
            let word = if changes.files == 1 { "file" } else { "files" };
            (changes, format!("{} {word} changed", changes.files))
        });
        div()
            .relative()
            .w_full()
            .max_w(chat_column())
            .mx_auto()
            .mb(px(8.))
            .flex()
            .justify_center()
            .children(panel)
            .child(
                h_flex()
                    .id("plan")
                    .min_w_0()
                    .max_w(px(560.))
                    .items_center()
                    .gap(px(8.))
                    .px(px(14.))
                    .py(px(6.))
                    .rounded_full()
                    .border_1()
                    .border_color(look.hairline_strong)
                    .bg(popover)
                    .shadow_sm()
                    .text_role(TextRole::Meta, cx)
                    .when(expandable, |pill| {
                        pill.cursor_pointer()
                            .hover(move |pill| pill.bg(hover))
                            .on_click(move |_, window, cx| {
                                on_action(SessionAction::TogglePlan, window, cx)
                            })
                    })
                    .when_some(step, |pill, (mark, words)| {
                        pill.child(mark).child(div().flex_none().child(words))
                    })
                    .when_some(changes, |pill, (changes, words)| {
                        pill.when(has_plan, |pill| {
                            pill.child(div().text_color(muted).child("·"))
                        })
                        .child(div().min_w_0().truncate().child(words))
                        // A turn that changed files without a diff has no line counts to show.
                        .when(
                            changes.added + changes.removed > 0,
                            |pill| {
                                pill.child(
                                    div()
                                        .text_color(success)
                                        .child(format!("+{}", changes.added)),
                                )
                                .child(
                                    div()
                                        .text_color(danger)
                                        .child(format!("−{}", changes.removed)),
                                )
                            },
                        )
                    })
                    .when(expandable, |pill| {
                        pill.child(
                            Icon::new(if self.open {
                                Glyph::ChevronDown
                            } else {
                                Glyph::ChevronUp
                            })
                            .size(px(12.))
                            .text_color(muted),
                        )
                    }),
            )
    }
}

#[cfg(test)]
#[path = "tests/plan_card_tests.rs"]
mod tests;
