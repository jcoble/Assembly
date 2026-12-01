//! Schema and permission builders for `AskQuestionnaire`. Kept separate from `ask_questionnaire.rs` so state
//! construction and rendering each stay compact.

use gpui_kit::component::input::InputState;
use gpui_kit::component::questionnaire::*;
use gpui_kit::*;
use serde_json::Value;

use super::super::answer_words::option_words;
use super::super::form::AskForm;
use super::super::payload::{AskChoice, AskField, AskInput, AskOption, AskSchema};
use super::{FLAG_ON, PERMISSION_ITEM, Question, TypedField, legend};

/// The kit refuses a schema that repeats a choice; an agent's is not to be trusted that far.
pub(super) fn unique(choices: &[AskChoice]) -> Vec<AskChoice> {
    let mut seen = Vec::new();
    (choices.iter())
        .filter(|choice| {
            let new = !seen.contains(&&choice.value);
            if new {
                seen.push(&choice.value);
            }
            new
        })
        .cloned()
        .collect()
}

/// Deduplicates permission options by `option_id` while preserving the provider's order.
pub(super) fn unique_options(options: &[AskOption]) -> Vec<AskOption> {
    let mut seen = Vec::new();
    (options.iter())
        .filter(|option| {
            let new = !seen.contains(&&option.option_id);
            if new {
                seen.push(&option.option_id);
            }
            new
        })
        .cloned()
        .collect()
}

pub(super) fn flag_choice() -> AskChoice {
    AskChoice {
        value: FLAG_ON.into(),
        title: Some("Yes".into()),
        description: None,
    }
}

/// Builds a single-item GPUIKit `QuestionnaireState` for a permission ask's allow/deny options with number shortcuts.
pub(super) fn build_permission(
    options: &[AskOption],
    cx: &mut App,
) -> (Vec<AskOption>, Entity<QuestionnaireState>) {
    let options = unique_options(options);
    let choices = options.iter().map(|option| {
        QuestionnaireChoiceDefinition::new(option.option_id.clone(), option_words(option))
    });
    let item = QuestionnaireItemDefinition::new(PERMISSION_ITEM, "Approval needed")
        .with_required(true)
        .with_choices(choices);
    let state = cx.new(|cx| {
        QuestionnaireState::new(vec![item], cx)
            .expect("permission option ids are unique")
            .with_shortcuts(QuestionnaireShortcutMode::Numbers)
    });
    (options, state)
}

fn typed_field(
    name: String,
    secret: bool,
    placeholder: &'static str,
    old: &[Question],
    window: &mut Window,
    cx: &mut App,
) -> TypedField {
    let kept = (old.iter())
        .filter_map(|question| question.typed.as_ref())
        .find(|typed| typed.name == name && typed.secret == secret)
        .map(|typed| typed.input.clone());
    let input = kept.unwrap_or_else(|| {
        cx.new(|cx| {
            InputState::new(window, cx)
                .masked(secret)
                .placeholder(placeholder)
        })
    });
    TypedField {
        name,
        secret,
        input,
    }
}

/// The questions of a schema, and the kit's state for them. `<name>_custom` beside a field with choices is that
/// field's free-text answer, not a question of its own.
pub(super) fn build(
    fields: &AskSchema,
    old: &[Question],
    window: &mut Window,
    cx: &mut App,
) -> (Vec<Question>, Entity<QuestionnaireState>) {
    let has_choices = |name: &str| {
        (fields.properties.iter()).any(|(field, about)| {
            field == name && matches!(about.input(), AskInput::One(_) | AskInput::Many(_))
        })
    };
    let (mut questions, mut items) = (Vec::new(), Vec::new());
    for (name, field) in &fields.properties {
        let parent = name.strip_suffix("_custom");
        if parent.is_some_and(has_choices) && field.input() == AskInput::Text {
            continue;
        }
        let input = field.input();
        let other = format!("{name}_custom");
        let typed = match input {
            AskInput::Text | AskInput::Secret => {
                let placeholder = if parent.is_some() { "Other" } else { "" };
                let secret = input == AskInput::Secret;
                Some(typed_field(
                    name.clone(),
                    secret,
                    placeholder,
                    old,
                    window,
                    cx,
                ))
            }
            AskInput::One(_) | AskInput::Many(_) => (fields.properties.iter())
                .any(|(field, about)| *field == other && about.input() == AskInput::Text)
                .then(|| typed_field(other, false, "Other", old, window, cx)),
            AskInput::Flag => None,
        };
        let required = fields.required.contains(name);
        let label = field.title.clone().unwrap_or_else(|| name.clone());
        items.push(definition(
            name,
            &label,
            required,
            field,
            &input,
            typed.as_ref(),
        ));
        questions.push(Question {
            name: name.clone(),
            label,
            required,
            input,
            typed,
        });
    }
    let state = cx.new(|cx| {
        QuestionnaireState::new(items, cx)
            .expect("names and choices are unique, one default each")
            .with_shortcuts(QuestionnaireShortcutMode::Numbers)
    });
    (questions, state)
}

fn definition(
    name: &str,
    label: &str,
    required: bool,
    field: &AskField,
    input: &AskInput,
    typed: Option<&TypedField>,
) -> QuestionnaireItemDefinition {
    let heading = legend(label, required);
    let mut item = QuestionnaireItemDefinition::new(name.to_string(), heading.clone());
    if let Some(description) = field.description.clone() {
        item = item.with_description(description);
    }
    if let Some(typed) = typed {
        item = item.with_input(QuestionnaireInputDefinition::new(
            typed.input.clone(),
            heading,
        ));
    }
    match input {
        // A required choice starts on its first, as the old form's did: an answer the box shows is an answer it sends.
        AskInput::One(choices) => {
            item.with_required(required)
                .with_choices(unique(choices).iter().enumerate().map(|(at, choice)| {
                    choice_definition(choice).with_default_selected(required && at == 0)
                }))
        }
        AskInput::Many(choices) => item
            .with_required(required)
            .with_multiple(true)
            .with_choices(unique(choices).iter().map(choice_definition)),
        // A check box always answers, so the kit never needs it filled.
        AskInput::Flag => {
            let on = field.default.as_ref().and_then(Value::as_bool) == Some(true);
            item.with_multiple(true)
                .with_choice(choice_definition(&flag_choice()).with_default_selected(on))
        }
        // The kit counts spaces as nothing, so `advance` checks a password itself.
        AskInput::Secret => item,
        AskInput::Text if field.numeric() => {
            let whole = field.kind.as_deref() == Some("integer");
            let why: SharedString = format!("{label} must be a number.").into();
            item.with_required(required).with_validator(move |answer| {
                let typed = answer.answer().freeform().map_or("", |text| text.trim());
                match AskForm::number(typed, whole) {
                    Some(_) => Ok(()),
                    None => Err(why.clone()),
                }
            })
        }
        AskInput::Text => item.with_required(required),
    }
}

fn choice_definition(choice: &AskChoice) -> QuestionnaireChoiceDefinition {
    let label = choice.title.clone().unwrap_or(choice.value.clone());
    let definition = QuestionnaireChoiceDefinition::new(choice.value.clone(), label);
    match choice.description.clone() {
        Some(description) => definition.with_description(description),
        None => definition,
    }
}
