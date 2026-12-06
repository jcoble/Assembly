//! Typed views of actual Engine display rows. Missing presentation stays unavailable;
//! canonical answer bytes and transport provenance are never reconstructed by the UI.
use super::{EngineItem, EngineKey, SessionKey};
use crate::core::ui::ask::presentation::NeedPresentation;
use serde::Deserialize;
use serde_json::Value;

#[derive(Clone, Debug, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CommandOrigin {
    pub channel: String,
    pub device_id: Option<String>,
    pub surface: Option<String>,
}

#[derive(Clone, Debug, PartialEq)]
pub enum NeedAnswerDisplay {
    Pending,
    Complete { answer: Value, text: Option<String> },
    Omitted { utf8_bytes: u64 },
    Unavailable,
}

/// What a need says when its input mode has no controls here, or it has no presentation at all.
pub const NO_ANSWER_CONTROLS: &str = "Answer controls are unavailable for this item.";

/// What a question says after a revision of an earlier approval closed it (`state` is `superseded`).
pub const WORK_REDONE: &str = "Closed: the work it follows is being redone";

#[derive(Clone, Debug)]
pub struct NeedItem {
    pub key: EngineKey,
    pub version: i64,
    pub session: SessionKey,
    // The Engine's read model; nothing shows a need's run yet.
    #[allow(dead_code)]
    pub run_id: Option<String>,
    // The Engine's read model; nothing shows a need's step yet.
    #[allow(dead_code)]
    pub step_id: Option<String>,
    pub addressee_session_id: Option<String>,
    pub addressee_machine: Option<String>,
    /// The engine's word that the person answers this, not a session.
    pub for_owner: bool,
    // The Engine's read model; nothing links a need to its chat row yet.
    #[allow(dead_code)]
    pub chat_row_id: Option<String>,
    pub kind: String,
    pub text: Option<String>,
    pub display_number: Option<i64>,
    pub presentation: Option<NeedPresentation>,
    pub state: String,
    pub answer: Option<Value>,
    pub answer_text: Option<String>,
    pub answer_complete: Option<bool>,
    pub answer_utf8_bytes: Option<u64>,
    pub answered_by: Option<String>,
    // Build Board (tsk-1656) reads this, so an expect would fail once it merges.
    #[allow(dead_code)]
    pub answered_ms: Option<i64>,
    pub answered_origin: Option<CommandOrigin>,
    #[cfg_attr(not(test), allow(dead_code))]
    pub created_ms: Option<i64>,
    #[cfg_attr(not(test), allow(dead_code))]
    pub updated_ms: Option<i64>,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NeedFields {
    session_id: String,
    run_id: Option<String>,
    step_id: Option<String>,
    addressee_session_id: Option<String>,
    addressee_machine: Option<String>,
    #[serde(default)]
    for_owner: bool,
    chat_row_id: Option<String>,
    kind: String,
    text: Option<String>,
    display_number: Option<i64>,
    state: String,
    answer: Option<Value>,
    answer_text: Option<String>,
    answer_complete: Option<bool>,
    answer_utf8_bytes: Option<u64>,
    answered_by: Option<String>,
    answered_ms: Option<i64>,
    answered_origin: Option<CommandOrigin>,
    created_ms: Option<i64>,
    updated_ms: Option<i64>,
}
impl NeedItem {
    pub fn addressee(&self) -> Option<SessionKey> {
        let machine = self
            .addressee_machine
            .as_ref()
            .filter(|value| !value.is_empty())?;
        let id = self
            .addressee_session_id
            .as_ref()
            .filter(|value| !value.is_empty())?;
        Some(SessionKey {
            machine: machine.clone(),
            id: id.clone(),
        })
    }

    pub fn of(item: &EngineItem) -> Option<Self> {
        if item.key.kind != "needs_me"
            || item.value["entityKind"] != "needs_me"
            || item.value["machine"].as_str() != Some(item.key.machine.as_str())
            || item.value["id"].as_str() != Some(item.key.id.as_str())
            || item.value["version"].as_i64() != Some(item.version)
        {
            return None;
        }
        let row: NeedFields = serde_json::from_value(item.value.clone()).ok()?;
        Some(Self {
            key: item.key.clone(),
            version: item.version,
            session: SessionKey {
                machine: item.key.machine.clone(),
                id: row.session_id,
            },
            run_id: row.run_id,
            step_id: row.step_id,
            addressee_session_id: row.addressee_session_id,
            addressee_machine: row.addressee_machine,
            for_owner: row.for_owner,
            chat_row_id: row.chat_row_id,
            kind: row.kind,
            text: row.text,
            display_number: row.display_number,
            presentation: serde_json::from_value(item.value.clone()).ok(),
            state: row.state,
            answer: row.answer,
            answer_text: row.answer_text,
            answer_complete: row.answer_complete,
            answer_utf8_bytes: row.answer_utf8_bytes,
            answered_by: row.answered_by,
            answered_ms: row.answered_ms,
            answered_origin: row.answered_origin,
            created_ms: row.created_ms,
            updated_ms: row.updated_ms,
        })
    }
    pub fn presentation_notice(&self) -> Option<&'static str> {
        self.presentation
            .as_ref()
            .filter(|p| {
                matches!(
                    p.input_mode.as_str(),
                    "permission" | "form" | "text" | "choice"
                )
            })
            .is_none()
            .then_some(NO_ANSWER_CONTROLS)
    }
    pub fn answer_display(&self) -> NeedAnswerDisplay {
        match (
            self.answer_complete,
            self.answer.as_ref(),
            self.answer_utf8_bytes,
        ) {
            (Some(true), Some(answer), _) => NeedAnswerDisplay::Complete {
                answer: answer.clone(),
                text: self.answer_text.clone(),
            },
            (Some(false), _, Some(utf8_bytes)) => NeedAnswerDisplay::Omitted { utf8_bytes },
            (None, None, _) if self.state == "open" => NeedAnswerDisplay::Pending,
            _ => NeedAnswerDisplay::Unavailable,
        }
    }
    pub fn answer_notice(&self) -> Option<String> {
        match self.answer_display() {
            NeedAnswerDisplay::Omitted { utf8_bytes } => Some(format!(
                "Answer exceeds the display limit ({utf8_bytes} bytes)."
            )),
            NeedAnswerDisplay::Unavailable if self.state == "answered" => {
                Some("Answer details are unavailable.".into())
            }
            _ => None,
        }
    }
}

/// An Engine-owned session display, distinct from persisted provider-native cards.
#[derive(Clone, Debug)]
pub struct SessionItem {
    pub key: EngineKey,
    pub version: i64,
    pub parent_id: Option<String>,
    pub parent_machine: Option<String>,
    pub run_id: Option<String>,
    pub title: Option<String>,
    pub provider: String,
    // Build Board (tsk-1656) reads this, so an expect would fail once it merges.
    #[allow(dead_code)]
    pub model: Option<String>,
    /// Recorded owner working directory; this is display data, never a filesystem root grant.
    pub folder: String,
    pub state: String,
    pub activity_state: String,
    pub epoch: i64,
    /// The agent reported it can take a message mid-turn. An older owner that never said reads as no.
    pub can_steer: bool,
    #[cfg_attr(not(test), allow(dead_code))]
    pub task_url: Option<String>,
    #[cfg_attr(not(test), allow(dead_code))]
    pub project_id: Option<String>,
    #[cfg_attr(not(test), allow(dead_code))]
    pub branch: Option<String>,
    #[cfg_attr(not(test), allow(dead_code))]
    pub created_ms: Option<i64>,
    #[cfg_attr(not(test), allow(dead_code))]
    pub updated_ms: Option<i64>,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SessionFields {
    parent_id: Option<String>,
    parent_machine: Option<String>,
    run_id: Option<String>,
    title: Option<String>,
    provider: String,
    model: Option<String>,
    folder: String,
    state: String,
    activity_state: String,
    epoch: i64,
    #[serde(default)]
    can_steer: bool,
    task_url: Option<String>,
    project_id: Option<String>,
    branch: Option<String>,
    created_ms: Option<i64>,
    updated_ms: Option<i64>,
}
impl SessionItem {
    pub fn of(item: &EngineItem) -> Option<Self> {
        if item.key.kind != "session"
            || item.value["entityKind"] != "session"
            || item.value["machine"].as_str() != Some(item.key.machine.as_str())
            || item.value["id"].as_str() != Some(item.key.id.as_str())
            || item.value["version"].as_i64() != Some(item.version)
        {
            return None;
        }
        let row: SessionFields = serde_json::from_value(item.value.clone()).ok()?;
        Some(Self {
            key: item.key.clone(),
            version: item.version,
            parent_id: row.parent_id,
            parent_machine: row.parent_machine,
            run_id: row.run_id,
            title: row.title,
            provider: row.provider,
            model: row.model,
            folder: row.folder,
            state: row.state,
            activity_state: row.activity_state,
            epoch: row.epoch,
            can_steer: row.can_steer,
            task_url: row.task_url,
            project_id: row.project_id,
            branch: row.branch,
            created_ms: row.created_ms,
            updated_ms: row.updated_ms,
        })
    }
    pub fn session_key(&self) -> SessionKey {
        SessionKey {
            machine: self.key.machine.clone(),
            id: self.key.id.clone(),
        }
    }
}

/// A pull request the engine recorded for a run. The observed state wins over what an agent reported.
#[cfg_attr(not(test), allow(dead_code))]
#[derive(Clone, Debug, PartialEq)]
pub struct PrItem {
    pub key: EngineKey,
    pub version: i64,
    pub run_id: Option<String>,
    pub owner_session_id: Option<String>,
    pub repo: String,
    pub number: Option<i64>,
    pub head: Option<String>,
    pub state: String,
    pub observed_head: Option<String>,
    pub url: Option<String>,
}
#[cfg_attr(not(test), allow(dead_code))]
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PrFields {
    run_id: Option<String>,
    owner_session_id: Option<String>,
    repo: String,
    number: Option<i64>,
    head: Option<String>,
    state: String,
    observed_head: Option<String>,
    url: Option<String>,
}
#[cfg_attr(not(test), allow(dead_code))]
impl PrItem {
    pub fn of(item: &EngineItem) -> Option<Self> {
        if item.key.kind != "pr"
            || item.value["entityKind"] != "pr"
            || item.value["machine"].as_str() != Some(item.key.machine.as_str())
            || item.value["id"].as_str() != Some(item.key.id.as_str())
            || item.value["version"].as_i64() != Some(item.version)
        {
            return None;
        }
        let row: PrFields = serde_json::from_value(item.value.clone()).ok()?;
        Some(Self {
            key: item.key.clone(),
            version: item.version,
            run_id: row.run_id,
            owner_session_id: row.owner_session_id,
            repo: row.repo,
            number: row.number,
            head: row.head,
            state: row.state,
            observed_head: row.observed_head,
            url: row.url,
        })
    }
    /// What the row shows: `repo#12`, or the repo alone before it has a number.
    pub fn label(&self) -> String {
        match self.number {
            Some(number) => format!("{}#{number}", self.repo),
            None => self.repo.clone(),
        }
    }
}
