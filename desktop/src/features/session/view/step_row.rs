//! `StepRow` is one step on a 22 px line at 13 px, muted, as the approved mock's `.tl`: its sign (a spinner while it
//! runs, then its kind's 14 px icon, faint, or a check or a cross once done, a still dot for one left unfinished), its
//! title and summary (in the code face), the chevron after them for a step that opens, faint, and at the right its line
//! counts and how long it ran. A failed step reads in the danger colour.
//! The running step's title shimmers once as it starts. A tool call's line is one, in the timeline and in a running turn's activity
//! card; a workflow run's steps can be drawn with it too. Section 11's StepRow.

use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::core::ui::shimmer::Shimmer;
use crate::core::ui::spinner::Spinner;
use gpui_kit::assets::IconName as Glyph;
use gpui_kit::component::{ActiveTheme as _, Icon, Sizable as _, h_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use super::grow::chevron;
use crate::features::session::model::turn_line::worked_for;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StepState {
    Running,
    Done,
    Failed,
    /// Started, but what ran it has ended: a tool call in a stopped turn.
    Unfinished,
}

#[derive(IntoElement)]
pub struct StepRow {
    pub id: SharedString,
    pub state: StepState,
    /// Shown in place of the done, failed or unfinished mark.
    pub glyph: Option<Glyph>,
    pub title: SharedString,
    pub summary: Option<SharedString>,
    /// What clicking the summary does, drawn as a link: a tool call's file. The click doesn't reach the row under it.
    pub summary_action: Option<Box<dyn Action>>,
    /// After the summary: a tool call's line counts.
    pub tags: Vec<AnyElement>,
    /// How long it ran, in ms; `None` where times aren't shown.
    pub took_ms: Option<i64>,
    /// How far its chevron has turned, for a step that opens.
    pub chevron: Option<f32>,
}

impl RenderOnce for StepRow {
    fn render(self, _window: &mut Window, cx: &mut App) -> impl IntoElement {
        let theme = cx.theme();
        let muted = theme.muted_foreground;
        let faint = muted.opacity(0.65);
        let failed = self.state == StepState::Failed;
        let mark = |mark: Glyph, color: Hsla| match self.glyph {
            Some(glyph) => (Icon::new(glyph).size(px(14.)))
                .text_color(if failed { color } else { faint })
                .into_any_element(),
            None => (Icon::new(mark).xsmall())
                .text_color(color)
                .into_any_element(),
        };
        let sign = match self.state {
            StepState::Running => (Spinner::new()
                .xsmall()
                .color(theme.success)
                .isolated(format!("{}:spinner", self.id)))
            .into_any_element(),
            StepState::Done => mark(Glyph::CircleCheck, theme.success),
            StepState::Failed => mark(Glyph::CircleX, theme.danger),
            StepState::Unfinished => mark(Glyph::Dot, muted),
        };
        let title = if self.state == StepState::Running {
            // Once, when it starts, inside its own isolated entity so a step running for hours adds zero steady CPU.
            Shimmer::new(format!("{}:shimmer", self.id), self.title)
                .once(true)
                .into_any_element()
        } else {
            div().child(self.title).into_any_element()
        };
        let summary = div()
            .min_w_0()
            .truncate()
            .font_family(theme.mono_font_family.clone())
            .text_role(TextRole::Meta, cx)
            .child(self.summary.unwrap_or_default());
        let summary = match self.summary_action {
            None => summary.into_any_element(),
            Some(action) => {
                let id = SharedString::from(format!("{}:summary", self.id));
                summary
                    .id(id.clone())
                    .debug_selector(move || id.to_string())
                    .text_color(theme.link)
                    .cursor_pointer()
                    .on_click(move |_, window, cx| {
                        cx.stop_propagation();
                        window.dispatch_action(action.boxed_clone(), cx);
                    })
                    .into_any_element()
            }
        };
        let line = self.id.clone();
        h_flex()
            .id(self.id)
            .debug_selector(move || line.to_string())
            .h(px(22.))
            .gap_2()
            .text_role(TextRole::Body, cx)
            .text_color(if failed { theme.danger } else { muted })
            .child(sign)
            .child(div().flex_none().child(title))
            .child(summary)
            .children(
                (self.chevron.map(chevron))
                    .map(|chevron| chevron.text_color(if failed { theme.danger } else { faint })),
            )
            .child(div().flex_1())
            .child(
                h_flex()
                    .flex_none()
                    .gap_2()
                    .text_role(TextRole::Meta, cx)
                    .children(self.tags),
            )
            .when_some(self.took_ms, |line, ms| {
                line.child(
                    div()
                        .flex_none()
                        .text_role(TextRole::Meta, cx)
                        .child(worked_for(ms)),
                )
            })
    }
}
