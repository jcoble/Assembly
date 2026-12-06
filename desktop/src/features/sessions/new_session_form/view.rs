//! Renders `NewSessionForm` either centered inside the Chat pane (`in_center`) or compact inside
//! a dialog, anchoring `ProjectChooser` in a floating GPUI Kit `Popover` with zero hero shift.

use super::{DraftEvent, NewSessionForm};
use crate::core::state::machines::THIS_MACHINE;
use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::core::ui::access::control_ids::{composer as composer_ids, new_session as ids};
use crate::core::ui::access::{Control as _, Named as _};
use gpui_kit::assets::IconName;
use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::component::popover::Popover;
use gpui_kit::component::{ActiveTheme as _, Disableable as _, Icon, Sizable as _, h_flex, v_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

/// Width of the floating Composer project picker popover.
const PROJECT_PICKER_WIDTH: Pixels = px(300.);

impl NewSessionForm {
    /// A draft for the Chat pane: the heading and composer centred, with the note and the discard button over them.
    pub fn in_center(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let mut form = Self::new(window, cx);
        form.centered = true;
        form
    }

    pub fn focus_start(&self, window: &mut Window, cx: &mut Context<Self>) {
        self.start_composer
            .update(cx, |composer, cx| composer.focus_input(window, cx));
    }

    /// Syncs the project picker popover's open state and focuses its filter field on open.
    fn set_chooser_open(&mut self, open: bool, window: &mut Window, cx: &mut Context<Self>) {
        let next = open && self.attempt.is_none();
        self.chooser_open = next;
        if next {
            self.project_chooser
                .update(cx, |chooser, cx| chooser.focus_search(window, cx));
        }
        cx.notify();
    }

    /// Wraps a project trigger button in a floating GPUI Kit `Popover` so opening the picker
    /// anchors cleanly below the trigger without shifting the centered hero heading.
    fn project_popover(&self, trigger: Button, cx: &mut Context<Self>) -> impl IntoElement + use<> {
        let chooser = self.project_chooser.clone();
        let filter_focus = chooser.read(cx).filter_focus(cx);
        let open = self.chooser_open && self.attempt.is_none();
        Popover::new("new-session-project-picker")
            .anchor(Anchor::TopLeft)
            .p_0()
            .w(PROJECT_PICKER_WIDTH)
            .open(open)
            .track_focus(&filter_focus)
            .on_open_change(cx.listener(|form, open: &bool, window, cx| {
                form.set_chooser_open(*open, window, cx);
            }))
            .trigger(trigger)
            .content(move |_, _, _| chooser.clone())
    }

    /// Why the agent can't be used, that its settings are loading, the last error, and a start left to reconcile.
    fn notices(&self, cx: &mut Context<Self>) -> Vec<AnyElement> {
        let (muted, danger) = (cx.theme().muted_foreground, cx.theme().danger);
        let line = |color: Hsla, words: SharedString| {
            div()
                .text_role(TextRole::Meta, cx)
                .text_color(color)
                .child(words)
                .into_any_element()
        };
        let mut notices = Vec::new();
        if !self.auth_error.is_empty() {
            notices.push(
                div()
                    .text_role(TextRole::Body, cx)
                    .text_color(danger)
                    .child(self.auth_error.clone())
                    .into_any_element(),
            );
        }
        if self.discovering {
            notices.push(line(muted, "Loading agent settings…".into()));
        }
        if !self.error.is_empty() {
            notices.push(line(danger, self.error.clone()));
        }
        if self.backend_connected
            && !self.loading
            && self.agents.is_empty()
            && self.attempt.is_none()
        {
            notices.push(
                h_flex()
                    .flex_wrap()
                    .items_center()
                    .justify_center()
                    .gap(px(6.))
                    .when(self.error.is_empty(), |row| {
                        row.child(line(muted, self.missing_provider_prompt()))
                    })
                    .child(
                        div().debug_selector(|| "new:setup-providers".into()).child(
                            Button::new("new:setup-providers")
                                .control(ids::SETUP_PROVIDERS, "Set up providers")
                                .ghost()
                                .compact()
                                .label("Set up providers →")
                                .on_click(|_, _, cx| {
                                    crate::features::shell::hybrid_frame::push_open_settings(
                                        "plugins", cx,
                                    );
                                }),
                        ),
                    )
                    .into_any_element(),
            );
        }
        if self.attempt.is_some() && !self.starting {
            notices.push(
                Button::new("new:reconcile")
                    .ghost()
                    .label("Reconcile original start")
                    .on_click(cx.listener(|form, _, _, cx| form.reconcile_start(cx)))
                    .into_any_element(),
            );
        }
        notices
    }

    /// The project, in the heading's words: its name on a tinted chip with a chevron.
    fn project_trigger(&self, cx: &mut Context<Self>) -> Button {
        let name = self
            .selected_project
            .as_ref()
            .map_or_else(|| "No project".to_string(), |project| project.title.clone());
        Button::new("new:project-choice")
            .control(composer_ids::PROJECT_PICKER, format!("Project: {name}"))
            .ghost()
            .compact()
            .h_auto()
            .px(px(10.))
            .py(px(2.))
            .rounded(px(8.))
            .bg(cx.theme().foreground.opacity(0.09))
            .disabled(self.attempt.is_some())
            .child(
                h_flex()
                    .items_center()
                    .gap(px(5.))
                    .text_role(TextRole::Hero, cx)
                    .font_weight(FontWeight::EXTRA_BOLD)
                    .child(name)
                    .child(Icon::new(IconName::ChevronDown).size(px(16.)).opacity(0.7)),
            )
    }

    fn centered_view(&mut self, cx: &mut Context<Self>) -> AnyElement {
        let heading = |words: &'static str, trigger, end: &'static str, cx: &App| {
            h_flex()
                .flex_wrap()
                .items_center()
                .justify_center()
                .gap(px(8.))
                .text_role(TextRole::Hero, cx)
                .font_weight(FontWeight::EXTRA_BOLD)
                .child(words)
                .child(trigger)
                .when(!end.is_empty(), |row| row.child(end))
        };
        let trigger = self.project_popover(self.project_trigger(cx), cx);
        let title = match self.selected_project {
            Some(_) => heading("Assemble in", trigger, "", cx),
            None => heading("Assemble something new", trigger, "", cx),
        };
        let notices = self.notices(cx);
        v_flex()
            .size_full()
            .child(
                h_flex()
                    .justify_end()
                    .gap(px(8.))
                    .pt(px(6.))
                    .pr(px(10.))
                    .pb(px(2.))
                    .pl(px(14.))
                    .child(
                        Button::new("new:discard")
                            .named("Discard this draft")
                            .ghost()
                            .small()
                            .icon(IconName::X)
                            .tooltip("Discard this draft")
                            .disabled(self.attempt.is_some())
                            .on_click(cx.listener(|_, _, _, cx| cx.emit(DraftEvent::Discard))),
                    ),
            )
            .child(
                v_flex()
                    .flex_1()
                    .min_h_0()
                    .items_center()
                    .justify_end()
                    .gap(px(6.))
                    .px(px(24.))
                    .pb(px(16.))
                    .child(div().track_focus(&self.chooser_focus).child(title))
                    .children(notices),
            )
            .child(self.start_composer.clone())
            .child(div().flex_1())
            .into_any_element()
    }

    fn dialog_view(&mut self, cx: &mut Context<Self>) -> AnyElement {
        let label = self.selected_project.as_ref().map_or_else(
            || "No project".to_string(),
            |project| {
                let machine = if project.machine == "local" {
                    THIS_MACHINE
                } else {
                    &project.machine
                };
                format!("{} · {machine}", project.title)
            },
        );
        let trigger = Button::new("new:project-choice")
            .control(composer_ids::PROJECT_PICKER, format!("Project: {label}"))
            .label(label)
            .disabled(self.attempt.is_some());
        let chooser = self.project_popover(trigger, cx);
        let notices = self.notices(cx);
        v_flex()
            .gap_2()
            .p_3()
            .border_b_1()
            .border_color(cx.theme().border)
            .child(div().track_focus(&self.chooser_focus).child(chooser))
            .children(notices)
            .child(self.start_composer.clone())
            .into_any_element()
    }
}

impl Render for NewSessionForm {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        if self.centered {
            self.centered_view(cx)
        } else {
            self.dialog_view(cx)
        }
    }
}
