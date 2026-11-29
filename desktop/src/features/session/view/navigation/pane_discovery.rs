//! One optional current-route discovery phase inside the SAME pending-open supersession lifetime.
use super::{
    SessionPane,
    opening::{ConnectionCut, call_refusal, refused},
};
use crate::core::{
    engine::SessionKey,
    intents::session_open::{SessionOpenRequest, SessionOpenTarget},
};
use crate::features::session::client::{open_target, source_resolution};
use gpui_kit::*;
use serde_json::json;
impl SessionPane {
    pub fn request_current_route(
        &mut self,
        route: Option<String>,
        session: String,
        request_id: String,
        target: SessionOpenTarget,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.cancel_preparation(
            refused("cancelled", "The open was superseded by a newer request."),
            cx,
        );
        if session.is_empty()
            || request_id.is_empty()
            || matches!(&target, SessionOpenTarget::Native { .. })
        {
            self.unknown_open_result(request_id,refused("bad_args","Current-route discovery requires an explicit Engine or historical session request."),cx);
            return;
        }
        let args = match source_resolution::build_args(route.as_deref()) {
            Ok(args) => args,
            Err(error) => {
                self.unknown_open_result(request_id, error, cx);
                return;
            }
        };
        let cut = match ConnectionCut::capture(cx) {
            Ok(cut) => cut,
            Err(error) => {
                self.unknown_open_result(request_id, error, cx);
                return;
            }
        };
        let Some(serial) = self.open_serial.checked_add(1) else {
            self.unknown_open_result(
                request_id,
                refused("open_limit", "Session open generation exhausted."),
                cx,
            );
            return;
        };
        self.open_serial = serial;
        self.install_pending(None, request_id, cut, serial, window, cx);
        // A rail pick: what is typed from now on belongs to the picked session, before the open has found its owner.
        // The click that picked it focused the rail, so the draft takes the keys back; a historical open has no draft.
        let engine = matches!(&target, SessionOpenTarget::Engine);
        self.composer.update(cx, |composer, cx| {
            composer.park(session.clone(), None, window, cx);
            if engine {
                composer.focus_input(window, cx);
            }
        });
        let call = self
            .client
            .call("sessions", "resolve_source", args, None, cx);
        let read = cx.spawn(async move |pane, cx| {
            let answer = call.await.map_err(call_refusal);
            let mut resolved_source = None;
            let mut try_cached = false;
            let proceed = pane
                .update(cx, |pane, cx| {
                    if !pane.preparation_current(serial, cx) {
                        pane.refuse_replaced_preparation(serial, cx);
                        return false;
                    }
                    let pending = pane.pending_open.as_ref().expect("current discovery");
                    let local = pending.cut.local_engine(cx);
                    let source = answer.and_then(|value| {
                        source_resolution::parse_reply(value, route.as_deref(), local.as_deref())
                    });
                    match source {
                        Ok(source) => {
                            resolved_source = Some(source);
                            true
                        }
                        Err(error)
                            if error.code == "source_changed"
                                && route.is_some()
                                && matches!(
                                    &target,
                                    SessionOpenTarget::Engine | SessionOpenTarget::Historical
                                ) =>
                        {
                            // Remote route is currently offline: try opening the local SQLite cached copy read-only.
                            try_cached = true;
                            true
                        }
                        Err(error) => {
                            pane.cancel_preparation(error, cx);
                            false
                        }
                    }
                })
                .unwrap_or(false);
            if !proceed {
                return;
            }
            if let Some(source) = resolved_source {
                let _ = pane.update(cx, |pane, cx| {
                    if !pane.preparation_current(serial, cx) {
                        pane.refuse_replaced_preparation(serial, cx);
                        return;
                    }
                    let request_id = pane
                        .pending_open
                        .as_ref()
                        .expect("current discovery")
                        .request_id
                        .clone();
                    let request = SessionOpenRequest {
                        key: SessionKey {
                            machine: source.machine.clone(),
                            id: session,
                        },
                        request_id,
                        target,
                    };
                    pane.composer
                        .update(cx, |composer, _| composer.parked_owner(request.key.clone()));
                    let pending = pane
                        .pending_open
                        .as_mut()
                        .expect("same discovery generation");
                    pending.classify_online = matches!(&request.target, SessionOpenTarget::Engine);
                    pending.request = Some(request);
                    pending.discovered_source = Some(source);
                    // No new request serial: cancellation/replacement still owns the entire preparation.
                    pane.start_target_read(serial, cx);
                });
                return;
            }
            if try_cached {
                let route_machine = route.expect("remote route present");
                let cached_call = pane
                    .update(cx, |pane, cx| {
                        if !pane.preparation_current(serial, cx) {
                            return None;
                        }
                        Some(pane.client.call(
                            "sessions",
                            "open_cached",
                            json!({
                                "routeMachine": route_machine,
                                "session": session,
                                "requestId": serial,
                            }),
                            None,
                            cx,
                        ))
                    })
                    .ok()
                    .flatten();
                let Some(cached_call) = cached_call else {
                    return;
                };
                let cached_answer = cached_call.await.map_err(call_refusal);
                let _ = pane.update(cx, |pane, cx| {
                    if !pane.preparation_current(serial, cx) {
                        pane.refuse_replaced_preparation(serial, cx);
                        return;
                    }
                    let request_id = pane
                        .pending_open
                        .as_ref()
                        .expect("current cached discovery")
                        .request_id
                        .clone();
                    let parsed = cached_answer.and_then(|value| {
                        open_target::parse_cached_response(
                            value,
                            &route_machine,
                            &session,
                            request_id,
                            serial,
                        )
                    });
                    match parsed {
                        Ok((request, open_target)) => {
                            let pending =
                                pane.pending_open.as_mut().expect("same cached generation");
                            pending.classify_online = false;
                            pending.request = Some(request);
                            pending.discovered_source = Some(open_target.source.clone());
                            pane.install_target_and_subscribe(serial, open_target, cx);
                        }
                        Err(error) => {
                            pane.cancel_preparation(error, cx);
                        }
                    }
                });
            }
        });
        self.pending_open
            .as_mut()
            .expect("installed discovery")
            .read = Some(read);
    }
}
