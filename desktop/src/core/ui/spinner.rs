//! The spinner for running work, used as the kit's is: `Spinner::new().xsmall().color(color)`. It's the kit's mark, turned
//! in steps and ten times a second instead of on every display frame.
//!
//! An animation redraws the whole panel holding it each time it moves, so the kit's spinner, which moves every frame,
//! holds up a core for as long as it's on screen. Running work can stay on screen for hours. Ten ticks a second is what
//! the mark's eight spokes need to read as turning, and every spinner sits at the same place in its turn.

use std::time::Duration;

use gpui_kit::assets::IconName;
use gpui_kit::component::{Icon, Sizable, Size};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

const TICKS_PER_SECOND: f32 = 10.;
/// The mark has this many spokes, so a turn of one looks like it moved on by one.
const SPOKES: f32 = 8.;
/// One full turn, a spoke at each tick.
const TURN: Duration = Duration::from_millis(800);

#[derive(IntoElement)]
pub struct Spinner {
    size: Size,
    color: Option<Hsla>,
    /// When set, runs inside an isolated element-state `Entity` so `gpui-fast`'s splice replays the enclosing view.
    isolated: Option<SharedString>,
}

impl Spinner {
    pub fn new() -> Self {
        Spinner {
            size: Size::Medium,
            color: None,
            isolated: None,
        }
    }

    pub fn color(mut self, color: Hsla) -> Self {
        self.color = Some(color);
        self
    }

    /// Isolates this spinner in its own child `Entity` keyed by `id` so its 10 fps ticks never dirty an outer timeline.
    pub fn isolated(mut self, id: impl Into<SharedString>) -> Self {
        self.isolated = Some(id.into());
        self
    }
}

impl Sizable for Spinner {
    fn with_size(mut self, size: impl Into<Size>) -> Self {
        self.size = size.into();
        self
    }
}

/// How far round the mark sits, in whole spokes.
fn stepped(turned: f32) -> f32 {
    (turned * SPOKES).floor() / SPOKES
}

fn animated_icon(size: Size, color: Option<Hsla>) -> AnyElement {
    Icon::new(IconName::Loader)
        .with_size(size)
        .when_some(color, |icon, color| icon.text_color(color))
        .with_animation(
            "spinner",
            Animation::new(TURN)
                .repeat_synced()
                .with_max_fps(TICKS_PER_SECOND),
            |icon, turned| icon.transform(Transformation::rotate(percentage(stepped(turned)))),
        )
        .into_any_element()
}

struct SpinnerView {
    size: Size,
    color: Option<Hsla>,
}

impl Render for SpinnerView {
    fn render(&mut self, _window: &mut Window, _cx: &mut Context<Self>) -> impl IntoElement {
        animated_icon(self.size, self.color)
    }
}

impl RenderOnce for Spinner {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let Some(id) = self.isolated else {
            return animated_icon(self.size, self.color);
        };
        let size = self.size;
        let color = self.color;
        let key: ElementId = SharedString::from(format!("spinner:{id}")).into();
        // Stored in element state without subscribing the parent view so `gpui-fast`'s retained splice only repaints
        // this 12x12 spinner entity on each tick.
        let view = window.with_global_id(key, |global_id, window| {
            window.with_element_state(global_id, |state: Option<Entity<SpinnerView>>, _window| {
                let entity = match state {
                    Some(entity) => {
                        let needs_update = {
                            let current = entity.read(cx);
                            current.size != size || current.color != color
                        };
                        if needs_update {
                            entity.update(cx, |view, _| {
                                view.size = size;
                                view.color = color;
                            });
                        }
                        entity
                    }
                    None => cx.new(|_| SpinnerView { size, color }),
                };
                (entity.clone(), entity)
            })
        });
        view.into_any_element()
    }
}

#[cfg(test)]
#[path = "spinner_tests.rs"]
mod tests;
