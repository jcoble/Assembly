//! The quiet kit icon `Button` a tile uses: no fill at rest, the kit's ghost hover, round, 32 by 32 with a 16px icon
//! in text-3 (used by the session header's toggles). Callers add their name, tooltip and click.

use gpui_kit::assets::IconName;
use gpui_kit::component::Icon;
use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::*;

use crate::core::theme::look::Look;
use crate::core::theme::metrics::{BUTTON_HEIGHT, CORNER_PILL};

/// An icon button's icon, as the rule sheet sizes it.
const ICON_SIZE: Pixels = px(16.);

/// A 32px icon-only quiet button in text-3.
pub fn quiet_icon_button(id: impl Into<ElementId>, icon: IconName, cx: &App) -> Button {
    Button::new(id)
        .ghost()
        .size(BUTTON_HEIGHT)
        .px_0()
        .rounded(CORNER_PILL)
        .text_color(Look::of(cx).text_3)
        .child(Icon::new(icon).size(ICON_SIZE))
}
