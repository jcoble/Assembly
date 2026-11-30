//! The spinner for running work, used as the kit's is: `Spinner::new().xsmall().color(color)`. It's the kit's mark, turned
//! in steps and ten times a second instead of on every display frame.
//!
//! An animation redraws the whole panel holding it each time it moves, so the kit's spinner, which moves every frame,
//! holds up a core for as long as it's on screen. Running work can stay on screen for hours. Ten ticks a second is what
//! the mark's eight spokes need to read as turning, and every spinner sits at the same place in its turn.

use std::sync::{Arc, OnceLock};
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

/// Number of frames in each 32-frame horizontal WebP neon `WorkingSpinner` sprite strip (8 fps over 4 s).
const WORKING_FRAMES: usize = 32;
const WORKING_FPS: f32 = 8.;
const WORKING_CYCLE: Duration = Duration::from_secs(4);

const WORKING_STRIPS: [&[u8]; 16] = [
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyroscope.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-armillary.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-cross.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-riders.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-precess.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-toy.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-linked.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-ripple.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-torus.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/gyro-cascade.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/cube.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/octahedron.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/tetrahedron.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/icosahedron.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/star.webp"),
    include_bytes!("../../../../web/src/shared/ui/working-spinner/frames/dna.webp"),
];

fn working_strip(seed: &str) -> Arc<Image> {
    static IMAGES: OnceLock<Vec<Arc<Image>>> = OnceLock::new();
    let strips = IMAGES.get_or_init(|| {
        WORKING_STRIPS
            .iter()
            .map(|bytes| Arc::new(Image::from_bytes(ImageFormat::Webp, bytes.to_vec())))
            .collect()
    });
    let mut hash: u32 = 0;
    for byte in seed.bytes() {
        hash = hash.wrapping_mul(31).wrapping_add(u32::from(byte));
    }
    strips[(hash as usize) % strips.len()].clone()
}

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

/// Native GPUI port of `WorkingSpinner.svelte`: picks one of the 16 neon 32-frame WebP sprite strips from `seed`,
/// caches its decoded GPU texture once, and steps at 8 fps inside an isolated `gpui-fast` child `Entity` so enclosing
/// chat/composer views take zero re-renders. Stops on frame 0 under Reduce Motion and drops automatically on unmount.
#[derive(IntoElement)]
pub struct WorkingSpinner {
    id: SharedString,
    seed: SharedString,
    size: Pixels,
}

impl WorkingSpinner {
    pub fn new(id: impl Into<SharedString>, size: Pixels) -> Self {
        let id = id.into();
        Self {
            seed: id.clone(),
            id,
            size,
        }
    }

    pub fn seed(mut self, seed: impl Into<SharedString>) -> Self {
        self.seed = seed.into();
        self
    }
}

struct WorkingSpinnerView {
    strip: Arc<Image>,
    size: Pixels,
}

impl Render for WorkingSpinnerView {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        // Match `WorkingSpinner.svelte`: each frame holds a 14 px drawing plus 3 px of glow per side (`20 / 14`).
        let frame_px = self.size * (20. / 14.);
        let bleed_px = self.size * (-3. / 14.);
        let strip_w = frame_px * (WORKING_FRAMES as f32);
        let strip = self.strip.clone();
        let reduced = cx.reduce_motion();
        div()
            .relative()
            .flex_none()
            .w(frame_px)
            .h(frame_px)
            .m(bleed_px)
            .overflow_hidden()
            .child(if reduced {
                img(strip)
                    .absolute()
                    .top_0()
                    .left_0()
                    .w(strip_w)
                    .h(frame_px)
                    .into_any_element()
            } else {
                div()
                    .absolute()
                    .top_0()
                    .left_0()
                    .w(strip_w)
                    .h(frame_px)
                    .child(img(strip).w(strip_w).h(frame_px))
                    .with_animation(
                        "working-spinner-strip",
                        Animation::new(WORKING_CYCLE)
                            .repeat_synced()
                            .with_max_fps(WORKING_FPS),
                        move |el, delta| {
                            let frame = ((delta * (WORKING_FRAMES as f32)).floor() as usize)
                                .min(WORKING_FRAMES - 1);
                            el.left(-frame_px * (frame as f32))
                        },
                    )
                    .into_any_element()
            })
    }
}

impl RenderOnce for WorkingSpinner {
    fn render(self, window: &mut Window, cx: &mut App) -> impl IntoElement {
        let size = self.size;
        let strip = working_strip(&self.seed);
        let key: ElementId = SharedString::from(format!("working-spinner:{}", self.id)).into();
        let view = window.with_global_id(key, |global_id, window| {
            window.with_element_state(
                global_id,
                |state: Option<Entity<WorkingSpinnerView>>, _window| {
                    let entity = match state {
                        Some(entity) => {
                            let needs_update = {
                                let current = entity.read(cx);
                                current.size != size || !Arc::ptr_eq(&current.strip, &strip)
                            };
                            if needs_update {
                                entity.update(cx, |view, _| {
                                    view.size = size;
                                    view.strip = strip.clone();
                                });
                            }
                            entity
                        }
                        None => cx.new(|_| WorkingSpinnerView {
                            strip: strip.clone(),
                            size,
                        }),
                    };
                    (entity.clone(), entity)
                },
            )
        });
        view.into_any_element()
    }
}

#[cfg(test)]
#[path = "spinner_tests.rs"]
mod tests;
