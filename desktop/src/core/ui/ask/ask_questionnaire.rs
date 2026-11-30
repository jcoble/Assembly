//! An ask's interactive control, drawn by the kit's Questionnaire: one question at a time for schema forms, or
//! numbered single-select choices for permission approvals. The kit holds the answers, validation, navigation and
//! keyboard; this maps the agent's schema or options onto it and turns what comes back into the answer the owner sends.
//! Cancel and Skip answer a schema question as a whole, so they stay here, outside the kit.
//!
//! The kit fixes its schema once built. An ask that changes builds a new one in the same render, so no empty frame
//! shows, and carries over the text inputs themselves, the choices still offered and the question on screen. An ask
//! that changes anything but its schema or options builds nothing.

use crate::core::ui::access::Control as _;
use crate::core::ui::access::control_ids::ask_control;
use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::component::input::InputState;
use gpui_kit::component::questionnaire::*;
use gpui_kit::component::{ActiveTheme as _, Sizable as _};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;
use serde_json::{Map, Value, json};
use std::rc::Rc;

use super::answer_words::{is_deny, option_words};
use super::form::AskForm;
use super::payload::{AskInput, AskOption, AskPayload, AskSchema};

#[path = "ask_questionnaire_build.rs"]
mod build;

/// What answering an ask calls: the owner's one answer path.
pub type OnAnswer = Rc<dyn Fn(Value, &mut Window, &mut App)>;

/// A field's heading, marked when it can be left out.
pub fn legend(label: &str, required: bool) -> String {
    if required {
        label.to_string()
    } else {
        format!("{label} (optional)")
    }
}

const FLAG_ON: &str = "yes";
const PERMISSION_ITEM: &str = "permission";

/// A text input and the field its text answers: its own, or a choice's `<name>_custom`.
#[derive(Clone)]
struct TypedField {
    name: String,
    secret: bool,
    input: Entity<InputState>,
}

struct Question {
    name: String,
    label: String,
    required: bool,
    input: AskInput,
    typed: Option<TypedField>,
}

enum Mode {
    Form(Vec<Question>),
    Permission(Vec<AskOption>),
}

pub struct AskQuestionnaire {
    key: String,
    ask: AskPayload,
    mode: Mode,
    state: Entity<QuestionnaireState>,
    on_answer: OnAnswer,
    _submitted: Subscription,
}

impl AskQuestionnaire {
    /// The questionnaire for an open question with fields, or an open permission with options; `None` otherwise.
    pub fn of(
        key: String,
        ask: &AskPayload,
        on_answer: OnAnswer,
        window: &mut Window,
        cx: &mut App,
    ) -> Option<Entity<Self>> {
        if ask.kind == "permission" {
            let options = build::unique_options(&ask.options);
            if options.is_empty() {
                return None;
            }
            return Some(cx.new(|cx| {
                let (options, state) = build::build_permission(&options, cx);
                let _submitted = submitted(&state, window, cx);
                Self {
                    key,
                    ask: ask.clone(),
                    mode: Mode::Permission(options),
                    state,
                    on_answer,
                    _submitted,
                }
            }));
        }
        let fields = ask.schema.as_ref().and_then(AskSchema::of)?;
        Some(cx.new(|cx| {
            let (questions, state) = build::build(&fields, &[], window, cx);
            let _submitted = submitted(&state, window, cx);
            Self {
                key,
                ask: ask.clone(),
                mode: Mode::Form(questions),
                state,
                on_answer,
                _submitted,
            }
        }))
    }

    /// Takes the ask as it now stands. Only a changed schema or option set builds the kit's state again.
    pub fn sync(&mut self, ask: &AskPayload, window: &mut Window, cx: &mut Context<Self>) {
        if ask.kind == "permission" && matches!(self.mode, Mode::Permission(_)) {
            let same = ask.options == self.ask.options;
            self.ask = ask.clone();
            if same {
                return;
            }
            let options = build::unique_options(&ask.options);
            if options.is_empty() {
                return;
            }
            let old = self
                .state
                .read(cx)
                .answer(PERMISSION_ITEM)
                .map(|answer| answer.choices().to_vec());
            let (options, state) = build::build_permission(&options, cx);
            if let Some(previous) = old {
                state.update(cx, |state, cx| {
                    let kept: Vec<_> = previous
                        .into_iter()
                        .filter(|id| state.choice_definition(PERMISSION_ITEM, id).is_some())
                        .collect();
                    if !kept.is_empty() {
                        let _ = state.set_answer(
                            PERMISSION_ITEM,
                            QuestionnaireAnswer::new().with_choices(kept),
                            window,
                            cx,
                        );
                    }
                });
            }
            self._submitted = submitted(&state, window, cx);
            self.mode = Mode::Permission(options);
            self.state = state;
            cx.notify();
            return;
        }
        let same = ask.schema == self.ask.schema;
        let fields = ask.schema.as_ref().and_then(AskSchema::of);
        self.ask = ask.clone();
        let (false, Some(fields), Mode::Form(existing)) = (same, fields, &self.mode) else {
            return;
        };
        let (questions, state) = build::build(&fields, existing, window, cx);
        let (old, current) = {
            let old = self.state.read(cx);
            let answers = (existing.iter())
                .filter_map(|question| Some((question.name.clone(), old.answer(&question.name)?)))
                .collect::<Vec<_>>();
            (answers, old.current_item().cloned())
        };
        state.update(cx, |state, cx| {
            for (name, answer) in old {
                let offered = state.item_definition(&name).map(|item| {
                    let held = item.choices().iter().map(|choice| choice.value().clone());
                    held.filter(|value| answer.choices().contains(value))
                        .collect::<Vec<_>>()
                });
                if let Some(choices) = offered.filter(|choices| !choices.is_empty()) {
                    let picked = QuestionnaireAnswer::new().with_choices(choices);
                    let _ = state.set_answer(&name, picked, window, cx);
                }
            }
            if let Some(current) = current {
                let _ = state.set_current_item(&current, window, cx);
            }
        });
        self._submitted = submitted(&state, window, cx);
        self.mode = Mode::Form(questions);
        self.state = state;
        cx.notify();
    }

    fn questions(&self) -> &[Question] {
        match &self.mode {
            Mode::Form(questions) => questions,
            Mode::Permission(_) => &[],
        }
    }

    /// Next or Continue: an empty question that can be left out moves on, as the old form's Continue did, where the
    /// kit alone would ask for it to be answered or skipped.
    fn advance(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        let state = self.state.clone();
        let Some(current) = state.read(cx).current_item().cloned() else {
            return;
        };
        let _ = state.update(cx, |state, cx| state.clear_external_error(&current, cx));
        if matches!(self.mode, Mode::Permission(_)) {
            state.update(cx, |state, cx| {
                state.confirm_current(window, cx);
            });
            return;
        }
        let Some(question) = self.questions().iter().find(|q| q.name == current.as_ref()) else {
            return;
        };
        // The kit trims what it counts as typed, but spaces are a password: only an empty one is missing.
        if let Some(typed) = question.typed.as_ref().filter(|typed| typed.secret)
            && question.required
            && typed.input.read(cx).value().is_empty()
        {
            let why = format!("{} is required.", question.label);
            let _ = state.update(cx, |state, cx| state.set_external_error(&current, why, cx));
            return;
        }
        state.update(cx, |state, cx| {
            let answered = state.answer(&current).is_some_and(|a| !a.is_empty());
            let required = state.item_state(&current).is_some_and(|i| i.is_required());
            if answered || required {
                state.confirm_current(window, cx);
            } else {
                state.skip_current(window, cx);
            }
        });
    }

    fn finish(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if matches!(self.mode, Mode::Permission(_)) {
            let chosen = self
                .state
                .read(cx)
                .answer(PERMISSION_ITEM)
                .and_then(|answer| answer.choices().first().cloned());
            if let Some(option_id) = chosen {
                (self.on_answer.clone())(json!({ "optionId": option_id }), window, cx);
            }
            return;
        }
        let (picked, texts) = self.filled(cx);
        match AskForm::answer(&self.ask, &picked, texts) {
            Ok(answer) => (self.on_answer.clone())(answer, window, cx),
            Err(why) => self.state.update(cx, |state, cx| {
                if let Some(current) = state.current_item().cloned() {
                    let _ = state.set_external_error(&current, why, cx);
                }
            }),
        }
    }

    /// What was chosen, by field, and each text exactly as typed.
    fn filled(&self, cx: &App) -> (Map<String, Value>, Vec<(String, String)>) {
        let state = self.state.read(cx);
        let (mut picked, mut texts) = (Map::new(), Vec::new());
        for question in self.questions() {
            let answer = state.answer(&question.name).unwrap_or_default();
            let chosen = answer.choices().iter().map(|choice| choice.to_string());
            match question.input {
                AskInput::Flag => {
                    picked.insert(question.name.clone(), json!(!answer.choices().is_empty()));
                }
                AskInput::Many(_) => {
                    picked.insert(question.name.clone(), json!(chosen.collect::<Vec<_>>()));
                }
                AskInput::One(ref choices) => {
                    // Typing "Other" clears the kit's pick, but the backend holds a required field to the schema, so
                    // it still goes on its first choice, as it did before, with the typed text beside it.
                    let held = chosen.into_iter().next().or_else(|| {
                        let first = choices.first().filter(|_| question.required)?;
                        Some(first.value.clone())
                    });
                    if let Some(choice) = held {
                        picked.insert(question.name.clone(), json!(choice));
                    }
                }
                AskInput::Text | AskInput::Secret => {}
            }
            if let Some(typed) = &question.typed {
                texts.push((typed.name.clone(), typed.input.read(cx).value().to_string()));
            }
        }
        (picked, texts)
    }

    /// Enter in a text field does what Continue does, whether or not the field is filled. The kit's own Enter takes X11's
    /// for an unfinished composition, because it carries no character, and does nothing.
    fn enter(&mut self, event: &KeyDownEvent, window: &mut Window, cx: &mut Context<Self>) {
        let keys = &event.keystroke;
        if keys.key != "enter"
            || keys.modifiers.number_of_modifiers() != 0
            || event.is_held
            || !self.state.read(cx).is_current_input_focused(window)
        {
            return;
        }
        window.prevent_default();
        self.advance(window, cx);
    }

    fn is_text_only(&self, name: &str) -> bool {
        (self.questions().iter()).any(|question| {
            question.name == name && matches!(question.input, AskInput::Text | AskInput::Secret)
        })
    }

    fn button(&self, action: &str, label: &'static str) -> Button {
        Button::new(SharedString::from(format!("ask:{}:{action}", self.key)))
            .control(ask_control(&self.key, action), label)
            .small()
            .label(label)
    }

    fn leave(&self, action: &'static str) -> impl Fn(&ClickEvent, &mut Window, &mut App) + 'static {
        let on_answer = self.on_answer.clone();
        move |_, window, cx| on_answer(json!({ "action": action }), window, cx)
    }

    /// An optional single choice can be taken back, as picking it twice used to: the kit's own skip clears it.
    fn can_blank(&self, cx: &App) -> bool {
        let state = self.state.read(cx);
        let Some(current) = state.current_item() else {
            return false;
        };
        (self.questions().iter()).any(|question| {
            question.name == current.as_ref()
                && !question.required
                && matches!(question.input, AskInput::One(_))
        }) && state
            .answer(current)
            .is_some_and(|answer| !answer.choices().is_empty())
    }
}

/// One question's parts; the kit draws only the current one.
fn question_part(state: &Entity<QuestionnaireState>, question: &Question) -> QuestionnaireItem {
    let name = question.name.clone();
    let choices = match &question.input {
        AskInput::One(choices) | AskInput::Many(choices) => build::unique(choices),
        AskInput::Flag => vec![build::flag_choice()],
        AskInput::Text | AskInput::Secret => Vec::new(),
    };
    QuestionnaireItem::new(state, name.clone())
        .child(QuestionnaireTitle::new(state, name.clone()))
        .child(QuestionnaireDescription::new(state, name.clone()))
        .when(!choices.is_empty(), |item| {
            item.child(QuestionnaireChoices::new(state, name.clone()).children(
                choices.iter().map(|choice| {
                    QuestionnaireChoice::new(state, name.clone(), choice.value.clone())
                }),
            ))
        })
        .when(question.typed.is_some(), |item| {
            item.child(QuestionnaireInput::new(state, name.clone()))
        })
        .child(QuestionnaireError::new(state, name))
}

impl Render for AskQuestionnaire {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let state = self.state.clone();
        if let Mode::Permission(options) = &self.mode {
            let danger = cx.theme().danger;
            return div().w_full().child(
                Questionnaire::new(&state).small().child(
                    QuestionnaireItem::new(&state, PERMISSION_ITEM)
                        .child(QuestionnaireChoices::new(&state, PERMISSION_ITEM).children(
                            options.iter().map(|option| {
                                let choice = QuestionnaireChoice::new(
                                    &state,
                                    PERMISSION_ITEM,
                                    option.option_id.clone(),
                                );
                                if is_deny(option) {
                                    choice.child(
                                        div()
                                            .text_sm()
                                            .text_color(danger)
                                            .child(option_words(option)),
                                    )
                                } else {
                                    choice
                                }
                            }),
                        ))
                        .child(QuestionnaireError::new(&state, PERMISSION_ITEM)),
                ),
            );
        }
        let many = state.read(cx).total() > 1;
        let navigation = state.read(cx).navigation_state();
        let on_continue = cx.listener(|form, _: &ClickEvent, window, cx| form.advance(window, cx));
        let on_previous = {
            let state = state.clone();
            move |_: &ClickEvent, window: &mut Window, cx: &mut App| {
                state.update(cx, |state, cx| state.go_previous(window, cx));
            }
        };
        let on_blank = {
            let state = state.clone();
            move |_: &ClickEvent, window: &mut Window, cx: &mut App| {
                state.update(cx, |state, cx| state.skip_current(window, cx));
            }
        };
        let forward = if navigation.is_next_visible() {
            self.button("continue", "Next")
        } else {
            self.button("continue", "Continue")
        };
        div()
            .w_full()
            .capture_key_down(cx.listener(|form, event, window, cx| form.enter(event, window, cx)))
            .child(
                Questionnaire::new(&state)
                    .small()
                    .when(many, |form| form.child(QuestionnaireProgress::new(&state)))
                    .children(
                        (self.questions().iter()).map(|question| question_part(&state, question)),
                    )
                    .child(
                        QuestionnaireActions::new(&state)
                            .flex_wrap()
                            .justify_end()
                            .child(
                                self.button("cancel", "Cancel")
                                    .outline()
                                    .on_click(self.leave("cancel")),
                            )
                            .child(
                                self.button("skip", "Skip")
                                    .outline()
                                    .on_click(self.leave("decline")),
                            )
                            .when(navigation.is_previous_visible(), |actions| {
                                actions.child(
                                    self.button("previous", "Previous")
                                        .outline()
                                        .on_click(on_previous),
                                )
                            })
                            .when(self.can_blank(cx), |actions| {
                                actions.child(
                                    self.button("blank", "Leave blank")
                                        .outline()
                                        .on_click(on_blank),
                                )
                            })
                            .child(forward.primary().on_click(on_continue)),
                    ),
            )
    }
}

fn submitted(
    state: &Entity<QuestionnaireState>,
    window: &mut Window,
    cx: &mut Context<AskQuestionnaire>,
) -> Subscription {
    cx.subscribe_in(
        state,
        window,
        |form, state, event, window, cx| match event {
            QuestionnaireEvent::Submit(_) => form.finish(window, cx),
            // Moving on by keyboard lands in a text-only question ready to type.
            QuestionnaireEvent::CurrentItemChanged {
                current: Some(current),
                ..
            } if form.is_text_only(current) => {
                state.update(cx, |state, cx| state.focus_input(current, window, cx));
            }
            _ => {}
        },
    )
}

#[cfg(test)]
impl AskQuestionnaire {
    pub fn kit_state(&self) -> Entity<QuestionnaireState> {
        self.state.clone()
    }
}

#[cfg(test)]
#[path = "ask_questionnaire_tests.rs"]
mod tests;
