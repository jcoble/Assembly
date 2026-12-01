//! `TurnFoldRow` is a finished turn's collapsible tool-work group: a full-width subtle hairline above a pinned
//! header ("Worked for 25s  Ran a command" left, rotating chevron right) and, when opened, a capped scrollable box
//! holding all of the turn's tool calls together at uniform pitch so expanding work never bounces Chat's scrollbar.
//! Replaces chat/TurnFold.svelte.

use crate::core::theme::grow::faded;
use crate::core::theme::look::Look;
use crate::core::theme::text::{TextRole, TextRoleExt as _};
use gpui_kit::component::{h_flex, v_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use std::time::Instant;

use super::grow::{chevron, grow, turn};
use super::session_action::{OnAction, SessionAction};
use crate::components::scroll_box::CappedScrollBox;
use crate::features::session::model::fold::Fold;
use crate::features::session::model::turn_line::worked_for;

/// The right-aligned chevron size on the flat fold bar.
const FOLD_ICON: Pixels = px(13.);
/// Maximum height of an expanded tool-work group before inner scrolling kicks in (9 × 30 px uniform step rows).
const FOLD_BODY_MAX_HEIGHT: Pixels = px(270.);

#[derive(IntoElement)]
pub struct TurnFoldRow {
    pub fold: Fold,
    pub open: bool,
    /// When it was last opened or shut: its chevron and inner tool box animate from then.
    pub toggled_at: Option<Instant>,
    /// Folded tool/work rows rendered together inside the capped scrollable box while open or closing.
    pub rows: Vec<AnyElement>,
    pub on_action: OnAction,
}

/// Capitalizes the leading character of a work summary phrase (e.g. "ran a command" -> "Ran a command").
fn capitalize(text: &str) -> String {
    let mut chars = text.chars();
    (chars.next().into_iter())
        .flat_map(char::to_uppercase)
        .chain(chars)
        .collect()
}

/// "Worked for 42s · edited 2 files", or either half alone; the summary leading starts with a capital.
pub fn heading(fold: &Fold) -> String {
    let worked = fold
        .duration_ms
        .map(|ms| format!("Worked for {}", worked_for(ms)));
    let summary = Some(fold.summary.clone()).filter(|summary| !summary.is_empty());
    match (worked, summary) {
        (Some(worked), Some(summary)) => format!("{worked} · {summary}"),
        (Some(text), None) => text,
        (None, Some(summary)) => capitalize(&summary),
        (None, None) => "Worked".to_string(),
    }
}

impl RenderOnce for TurnFoldRow {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let look = Look::of(cx);
        let run_id = self.fold.run_id.clone();
        let grown = turn(self.open, self.toggled_at, window, cx);
        let chevron = chevron(grown.0).size(FOLD_ICON).text_color(look.text_3);
        let on_action = self.on_action.clone();
        // Split duration and summary so the row reads cleanly as "Worked for 25s  Ran a command" with no pill chrome.
        let heading = heading(&self.fold);
        let (lead, rest) = match heading.split_once(" · ") {
            Some((lead, rest)) => (lead.to_string(), Some(capitalize(rest))),
            None => (heading, None),
        };
        let has_rows = !self.rows.is_empty();
        let body = has_rows.then(|| {
            let list = div()
                .w_full()
                .ml(px(6.))
                .pl(px(12.))
                .py(px(5.))
                .border_l_1()
                .border_color(look.hairline)
                .child(
                    CappedScrollBox::new(
                        SharedString::from(format!("fold-list:{run_id}")),
                        FOLD_BODY_MAX_HEIGHT,
                    )
                    .gap(px(0.))
                    .children(self.rows),
                );
            grow(
                SharedString::from(format!("fold-body:{run_id}")),
                grown,
                self.open,
                faded(grown.0),
                list,
                window,
                cx,
            )
        });
        v_flex()
            .w_full()
            .child(
                h_flex()
                    .id(SharedString::from(format!("fold:{run_id}")))
                    .w_full()
                    .h(px(40.))
                    .border_t_1()
                    .border_color(look.hairline)
                    .items_center()
                    .justify_between()
                    .gap_2()
                    .cursor_pointer()
                    .text_role(TextRole::Meta, cx)
                    .text_color(look.text_3)
                    .hover(|row| row.text_color(look.text_1))
                    .on_click(move |_, window, cx| {
                        let run_id = run_id.clone();
                        on_action(SessionAction::ToggleFold { run_id }, window, cx)
                    })
                    .child(
                        h_flex()
                            .min_w_0()
                            .gap(px(8.))
                            .child(div().flex_none().text_color(look.text_2).child(lead))
                            .when_some(rest, |row, summary| {
                                row.child(div().min_w_0().truncate().child(summary))
                            }),
                    )
                    .child(div().flex_none().child(chevron)),
            )
            .children(body)
    }
}

#[cfg(test)]
#[path = "turn_fold_row_tests.rs"]
mod tests;
