//! `ActivityCard` is a running turn's tool calls as one compact bar/card at the foot of the timeline: a shimmering
//! "Working for 12s · 3 steps" status line with its active steps directly beneath. When the turn ends this card
//! unmounts (stopping the shimmer cleanly so idle CPU stays at zero) and its tool work folds under "Worked for…".

use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::core::ui::shimmer::Shimmer;
use crate::core::ui::spinner::Spinner;
use gpui_kit::component::{ActiveTheme as _, Sizable as _, h_flex, v_flex};
use gpui_kit::*;

#[derive(IntoElement)]
pub struct ActivityCard {
    pub steps: Vec<AnyElement>,
    /// "Working for 3s", "Working for 2m 5s · 3 steps", or "Working for 2m 41s · Step 3 of 5".
    pub footer: String,
}

impl RenderOnce for ActivityCard {
    fn render(self, _window: &mut Window, cx: &mut App) -> impl IntoElement {
        let theme = cx.theme();
        let status = h_flex()
            .items_center()
            .gap_2()
            .text_role(TextRole::Meta, cx)
            .text_color(theme.muted_foreground)
            .child(
                Spinner::new()
                    .xsmall()
                    .color(theme.muted_foreground)
                    .isolated("activity:spinner"),
            )
            .child(Shimmer::new("activity:working", self.footer));
        v_flex()
            .mx_4()
            .px_3()
            .py_2()
            .gap_1()
            .rounded(px(12.))
            .bg(theme.group_box)
            .child(status)
            .children(self.steps)
    }
}
