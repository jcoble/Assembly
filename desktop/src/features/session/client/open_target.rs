//! Builds the backend's `sessions/open_target` call and checks its answer, for opening a session's pane
//! (`pane_open_read`) and a native subagent's details (`native_details`). The answer names where the session's rows
//! come from, whether it is read-only, and the session's saved draft. Recorded checkout metadata grants no
//! filesystem authority.
use crate::core::{
    engine::{EngineRefusal, SessionKey},
    intents::session_open::{SessionOpenRequest, SessionOpenTarget},
    socket::row_source::ExpectedRowSource,
};
use crate::features::session::composer::composer_view::SavedDraft;
use serde::Deserialize;
use serde_json::{Value, json};

/// What opening a session found: which session it is, where its rows come from, and what the pane starts with.
pub(crate) struct OpenTarget {
    pub key: SessionKey,
    pub source: ExpectedRowSource,
    pub read_only: bool,
    #[cfg_attr(
        not(test),
        expect(
            dead_code,
            reason = "Opening decides from the read itself; only tests look at this."
        )
    )]
    pub has_history_rows: bool,
    pub recorded_checkout_root: Option<String>,
    /// The session's saved draft, read with the open from the machine it runs on; an older remote's answer carries none.
    pub saved_draft: Option<SavedDraft>,
    /// True when serving a cached remote transcript from local SQLite while its remote machine is offline.
    pub offline_cached: bool,
    /// True once local cache coverage has reached at least 20% (or is not needed, e.g. local sessions).
    pub history_ready: bool,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Read {
    kind: String,
    machine: String,
    generation: u64,
    route_machine: Option<String>,
    session_id: String,
    parent_session_id: Option<String>,
    item_id: Option<String>,
    seq: Option<i64>,
    payload_session_id: Option<String>,
    read_only: bool,
    has_history_rows: bool,
    original_key: Key,
    request_id: u64,
    checkout_root: Option<String>,
    expected_source: ExpectedRowSource,
    transcript_only: bool,
    #[serde(default)]
    draft: Option<SavedDraft>,
    #[serde(default)]
    offline_cached: bool,
    #[serde(default)]
    history_ready: Option<bool>,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Key {
    machine: String,
    id: String,
}

pub(crate) fn build_args(
    request: &SessionOpenRequest,
    serial: u64,
) -> Result<Value, EngineRefusal> {
    request.validate_shape()?;
    let kind = kind(&request.target);
    let mut args = json!({"kind":kind,"machine":request.key.machine,"session":request.key.id,"requestId":serial});
    if let SessionOpenTarget::Native {
        parent,
        item_id,
        seq,
        payload_session_id,
    } = &request.target
    {
        args["parent"] = json!({"machine":parent.machine,"id":parent.id});
        args["itemId"] = json!(item_id);
        args["seq"] = json!(seq);
        args["payloadSessionId"] = json!(payload_session_id);
    }
    Ok(args)
}

pub(crate) fn parse_response(
    value: Value,
    request: &SessionOpenRequest,
    serial: u64,
) -> Result<OpenTarget, EngineRefusal> {
    request.validate_shape()?;
    let read: Read = serde_json::from_value(value)
        .map_err(|error| refused("invalid_open_target_reply", &error.to_string()))?;
    let source = &read.expected_source;
    let tuple_valid = if matches!(request.target, SessionOpenTarget::Cached { .. }) {
        read.offline_cached
            && read.read_only
            && source.generation == 0
            && source
                .route_machine
                .as_ref()
                .is_some_and(|route| !route.is_empty())
    } else if source.generation == 0 {
        source.route_machine.is_none()
    } else {
        source
            .route_machine
            .as_ref()
            .is_some_and(|route| !route.is_empty())
    };
    if read.kind != kind(&request.target)
        || read.machine != request.key.machine
        || read.session_id.is_empty()
        || read.request_id != serial
        || read.original_key.machine != request.key.machine
        || read.original_key.id != request.key.id
        || source.machine != read.machine
        || source.generation != read.generation
        || source.route_machine != read.route_machine
        || !tuple_valid
    {
        return Err(refused(
            "source_changed",
            "The selected session source or request changed.",
        ));
    }
    if read.transcript_only
        != read
            .checkout_root
            .as_ref()
            .is_none_or(|root| root.trim().is_empty())
    {
        return Err(refused(
            "invalid_open_target_reply",
            "The recorded checkout metadata is inconsistent.",
        ));
    }
    match &request.target {
        SessionOpenTarget::Native {
            parent,
            item_id,
            seq,
            payload_session_id,
        } => {
            if read.parent_session_id.as_deref() != Some(parent.id.as_str())
                || read.item_id.as_ref() != Some(item_id)
                || read.seq != Some(*seq)
                || read.payload_session_id.as_ref() != Some(payload_session_id)
                || !read.read_only
            {
                return Err(refused(
                    "native_card_changed",
                    "The recorded native card changed.",
                ));
            }
            if !read.has_history_rows || read.session_id == parent.id {
                return Err(refused(
                    "native_history_unavailable",
                    "Readable native history is unavailable.",
                ));
            }
        }
        SessionOpenTarget::Engine | SessionOpenTarget::Historical => {
            if read.session_id != request.key.id
                || read.read_only != matches!(request.target, SessionOpenTarget::Historical)
                || read.item_id.is_some()
                || read.seq.is_some()
                || read.payload_session_id.is_some()
            {
                return Err(refused(
                    "source_changed",
                    "The selected session identity or disposition changed.",
                ));
            }
        }
        SessionOpenTarget::Cached { route_machine } => {
            if read.session_id != request.key.id
                || !read.read_only
                || !read.offline_cached
                || read.route_machine.as_deref() != Some(route_machine.as_str())
                || read.item_id.is_some()
                || read.seq.is_some()
                || read.payload_session_id.is_some()
            {
                return Err(refused(
                    "source_changed",
                    "The cached session identity or disposition changed.",
                ));
            }
        }
    }
    Ok(OpenTarget {
        key: SessionKey {
            machine: read.machine,
            id: read.session_id,
        },
        source: read.expected_source,
        read_only: read.read_only,
        has_history_rows: read.has_history_rows,
        recorded_checkout_root: read.checkout_root,
        saved_draft: read.draft.filter(|_| !read.read_only),
        offline_cached: read.offline_cached,
        history_ready: read.history_ready.unwrap_or(true),
    })
}

/// Validates a `sessions/open_cached` reply for an offline remote session and returns both the derived canonical
/// `SessionOpenRequest` (keyed by the cached durable remote engine ID) and its validated `OpenTarget`.
pub(crate) fn parse_cached_response(
    value: Value,
    route_machine: &str,
    session_id: &str,
    request_id: String,
    serial: u64,
) -> Result<(SessionOpenRequest, OpenTarget), EngineRefusal> {
    let read: Read = serde_json::from_value(value.clone())
        .map_err(|error| refused("invalid_open_target_reply", &error.to_string()))?;
    if read.machine.trim().is_empty() || read.session_id != session_id {
        return Err(refused(
            "source_changed",
            "The cached session identity or owner changed.",
        ));
    }
    let request = SessionOpenRequest {
        key: SessionKey {
            machine: read.machine,
            id: read.session_id,
        },
        request_id,
        target: SessionOpenTarget::Cached {
            route_machine: route_machine.to_string(),
        },
    };
    let target = parse_response(value, &request, serial)?;
    Ok((request, target))
}

fn kind(target: &SessionOpenTarget) -> &'static str {
    match target {
        SessionOpenTarget::Engine => "engine",
        SessionOpenTarget::Native { .. } => "native",
        SessionOpenTarget::Historical => "historical",
        SessionOpenTarget::Cached { .. } => "cached",
    }
}
fn refused(code: &str, message: &str) -> EngineRefusal {
    EngineRefusal {
        code: code.into(),
        message: message.into(),
    }
}
