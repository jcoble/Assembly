//! Async element-picker polling, DOM rect inspection, viewport PNG capture, and page-load/title event handling
//! for `BrowserHost`. Split out of `browser/host.rs` to keep every file concise and single-purpose.

use std::future::Future;
use std::task::Poll;
use std::time::Duration;

use base64::Engine as _;
use base64::engine::general_purpose::STANDARD;
use gpui_kit::*;
use serde_json::json;

use super::host::BrowserHost;
use super::host_state::{BrowserTab, PickerState, emit_err};
use super::protocol::{
    BrowserCaptureResult, BrowserCommandError, BrowserElementMetadata, BrowserElementSelectedEvent,
    BrowserErrorCode, BrowserPickerInput, BrowserPickerStatus, BrowserRectInspectionInput,
    BrowserTabNavigationEvent, BrowserTarget,
};
use super::surface::{BrowserLoadPhase, BrowserSurfaceEvent};
use super::validation::{
    MAX_ACCESSIBLE_NAME_CHARS, MAX_CLASS_NAME_BYTES, MAX_CLASSES, MAX_SELECTOR_BYTES,
    MAX_TEXT_CHARS, MAX_TITLE_BYTES, bounded_chars, bounded_utf8_bytes, browser_source_hash,
    capture_source_hash, metadata_from_payload, normalize_browser_url, parse_picker_payload,
    sanitize_rect, title_from_url, validate_capture_png, validate_external_browser_url,
    validate_inspection_rect,
};

const INSPECTOR_POLL_SCRIPT: &str =
    "JSON.stringify(window.__assemblyBrowserInspector?.take?.() ?? null)";
const INSPECTOR_ARM_SCRIPT: &str = "window.__assemblyBrowserInspector?.arm?.();";
const PICKER_POLL_INTERVAL: Duration = Duration::from_millis(80);

impl BrowserHost {
    pub(super) fn reload_tab(&mut self, target: BrowserTarget) -> Result<(), BrowserCommandError> {
        self.require_tab_mut(&target)?.surface.reload()
    }

    pub(super) fn go_back(&mut self, target: BrowserTarget) -> Result<(), BrowserCommandError> {
        let tab = self.require_tab_mut(&target)?;
        tab.surface.go_back()?;
        tab.can_go_forward = true;
        Ok(())
    }

    pub(super) fn go_forward(&mut self, target: BrowserTarget) -> Result<(), BrowserCommandError> {
        let tab = self.require_tab_mut(&target)?;
        tab.surface.go_forward()?;
        tab.can_go_back = true;
        Ok(())
    }

    pub(super) fn open_devtools(
        &mut self,
        target: BrowserTarget,
    ) -> Result<(), BrowserCommandError> {
        self.require_tab_mut(&target)?.surface.open_devtools()
    }

    pub(super) fn open_external(
        &mut self,
        target: BrowserTarget,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) -> Result<(), BrowserCommandError> {
        let raw_url = self.require_tab(&target)?.url.clone();
        let safe_url = validate_external_browser_url(&raw_url)?;
        self.emitter.open_external_url(safe_url, window, cx);
        Ok(())
    }

    /// Arms the DOM element picker inside the target tab and stores a cancellable GPUI poll `Task` on that tab.
    pub(super) fn arm_picker(
        &mut self,
        input: BrowserPickerInput,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) -> Result<(), BrowserCommandError> {
        let target = BrowserTarget {
            workspace_id: input.workspace_id,
            tab_id: input.tab_id,
            generation: input.generation,
        };
        self.next_picker_epoch = self.next_picker_epoch.saturating_add(1);
        let epoch = self.next_picker_epoch;
        let inspect_timeout = self.inspect_timeout;
        let tab = self.require_tab_mut(&target)?;
        tab.surface.eval(INSPECTOR_ARM_SCRIPT)?;
        tab.picker = Some(PickerState {
            generation: target.generation,
            epoch,
        });
        let poll_target = target.clone();
        tab.picker_task = Some(cx.spawn_in(window, async move |this, cx| {
            loop {
                cx.background_executor().timer(PICKER_POLL_INTERVAL).await;
                let poll_rx = this.update(cx, |host, _| {
                    let tab = host.tab_with_active_picker(&poll_target, epoch)?;
                    Some(tab.surface.eval_with_callback(INSPECTOR_POLL_SCRIPT))
                });
                let Ok(Some(eval_result)) = poll_rx else {
                    return;
                };
                let Ok(rx) = eval_result else {
                    let _ = this.update(cx, |host, cx| {
                        host.emit_picker_unavailable(
                            &poll_target,
                            epoch,
                            "inspector-unavailable",
                            cx,
                        );
                    });
                    return;
                };
                let Some(Ok(raw)) =
                    with_timeout(rx, cx.background_executor().timer(inspect_timeout)).await
                else {
                    continue;
                };
                let trimmed = raw.trim();
                if trimmed.is_empty() || trimmed == "null" || trimmed == "\"null\"" {
                    continue;
                }
                let _ = this.update(cx, |host, cx| {
                    host.complete_picker(&poll_target, epoch, trimmed, cx);
                });
                return;
            }
        }));
        Ok(())
    }

    /// Cancels an armed element picker and drops its polling `Task`.
    pub(super) fn cancel_picker(
        &mut self,
        target: BrowserTarget,
    ) -> Result<(), BrowserCommandError> {
        let tab = self.require_tab_mut(&target)?;
        tab.cancel_picker_state();
        Ok(())
    }

    /// Queries bounded DOM element metadata under a viewport rectangle and replies asynchronously on `request_id`.
    pub(super) fn inspect_rect(
        &mut self,
        request_id: u64,
        input: BrowserRectInspectionInput,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let rect = match validate_inspection_rect(input.rect) {
            Ok(rect) => rect,
            Err(error) => return emit_err(&*self.emitter, request_id, error, cx),
        };
        let target = BrowserTarget {
            workspace_id: input.workspace_id,
            tab_id: input.tab_id,
            generation: input.generation,
        };
        let coordinates = serde_json::to_string(&[rect.x, rect.y, rect.width, rect.height])
            .expect("finite browser rect serializes");
        let script = format!(
            "JSON.stringify(window.__assemblyBrowserInspector?.inspectRect?.(...{coordinates}) ?? null)"
        );
        let rx = match self
            .require_tab_mut(&target)
            .and_then(|tab| tab.surface.eval_with_callback(&script))
        {
            Ok(rx) => rx,
            Err(error) => return emit_err(&*self.emitter, request_id, error, cx),
        };
        let timeout = self.inspect_timeout;
        let done_target = target.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let received = with_timeout(rx, cx.background_executor().timer(timeout)).await;
            let _ = this.update(cx, |host, cx| {
                host.remove_inflight(&done_target, request_id);
                let answer = match received {
                    None => Err(BrowserCommandError::new(
                        BrowserErrorCode::Native,
                        "Timed out waiting for page metadata",
                    )),
                    Some(Err(_)) => Err(BrowserCommandError::new(
                        BrowserErrorCode::Native,
                        "The page metadata query ended without an answer",
                    )),
                    Some(Ok(raw)) => host.finish_inspect_rect(&done_target, &raw),
                };
                host.respond(request_id, answer, cx);
            });
        });
        if let Ok(tab) = self.require_tab_mut(&target) {
            tab.inflight_tasks.insert(request_id, task);
        }
    }

    fn finish_inspect_rect(
        &self,
        target: &BrowserTarget,
        raw: &str,
    ) -> Result<Option<BrowserElementMetadata>, BrowserCommandError> {
        let payload = parse_picker_payload(raw)?;
        if payload.status == BrowserPickerStatus::Unavailable {
            return Ok(None);
        }
        let current_url = &self.require_tab(target)?.url;
        let page_url = payload
            .url
            .as_deref()
            .and_then(|url| normalize_browser_url(url, false).ok().flatten());
        if page_url.as_deref() != Some(current_url.as_str()) {
            return Err(BrowserCommandError::new(
                BrowserErrorCode::InvalidPickerPayload,
                "The inspected page changed before metadata was returned",
            ));
        }
        Ok(Some(metadata_from_payload(payload)))
    }

    /// Captures a bounded PNG screenshot of the live browser tab viewport for `AnnotationCanvas`.
    pub(super) fn capture_viewport(
        &mut self,
        request_id: u64,
        target: BrowserTarget,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let rx = match self
            .require_tab_mut(&target)
            .and_then(|tab| tab.surface.snapshot())
        {
            Ok(rx) => rx,
            Err(error) => return emit_err(&*self.emitter, request_id, error, cx),
        };
        let timeout = self.snapshot_timeout;
        let done_target = target.clone();
        let task = cx.spawn_in(window, async move |this, cx| {
            let received = with_timeout(rx, cx.background_executor().timer(timeout)).await;
            let _ = this.update(cx, |host, cx| {
                host.remove_inflight(&done_target, request_id);
                let answer = match received {
                    None => Err(BrowserCommandError::new(
                        BrowserErrorCode::Native,
                        "Timed out waiting for the page snapshot",
                    )),
                    Some(Err(_)) => Err(BrowserCommandError::new(
                        BrowserErrorCode::Native,
                        "The page snapshot ended without an answer",
                    )),
                    Some(Ok(Err(message))) => {
                        Err(BrowserCommandError::new(BrowserErrorCode::Native, message))
                    }
                    Some(Ok(Ok((bytes, width, height)))) => {
                        host.finish_capture(&done_target, &bytes, width, height)
                    }
                };
                host.respond(request_id, answer, cx);
            });
        });
        if let Ok(tab) = self.require_tab_mut(&target) {
            tab.inflight_tasks.insert(request_id, task);
        }
    }

    fn finish_capture(
        &self,
        target: &BrowserTarget,
        bytes: &[u8],
        width: u32,
        height: u32,
    ) -> Result<BrowserCaptureResult, BrowserCommandError> {
        self.require_tab(target)?;
        validate_capture_png(bytes, width, height)?;
        Ok(BrowserCaptureResult {
            mime_type: "image/png".into(),
            bytes_base64: STANDARD.encode(bytes),
            width,
            height,
            source_hash: capture_source_hash(&target.tab_id, target.generation, bytes),
        })
    }

    /// Processes asynchronous page-load and document-title updates pushed from native WebKit callbacks.
    pub(super) fn handle_surface_event(&mut self, event: BrowserSurfaceEvent, cx: &App) {
        match event {
            BrowserSurfaceEvent::PageLoad {
                workspace_id,
                tab_id,
                generation,
                phase,
                url,
            } => {
                let Some(tab) = self
                    .workspaces
                    .get_mut(&workspace_id)
                    .and_then(|ws| ws.tabs.get_mut(&tab_id))
                else {
                    return;
                };
                if tab.generation != generation {
                    return;
                }
                let Ok(normalized) = normalize_browser_url(&url, true) else {
                    return;
                };
                let resolved_url = normalized.unwrap_or_default();
                let url_changed = resolved_url != tab.url;
                if url_changed {
                    // Cancel any armed picker and clear stale page title immediately when the
                    // page starts or completes navigation/redirect to a different URL.
                    tab.cancel_picker_state();
                    tab.url = resolved_url.clone();
                    tab.title = title_from_url(Some(&resolved_url));
                }
                if phase != BrowserLoadPhase::Finished {
                    return;
                }
                if tab.title.is_empty() || tab.title == "New browser tab" {
                    tab.title = title_from_url(Some(&resolved_url));
                }
                if let Some((back, forward)) = tab.surface.history_state() {
                    tab.can_go_back = back;
                    tab.can_go_forward = forward;
                }
                let event = navigation_event(tab);
                self.push_navigation(event, cx);
            }
            BrowserSurfaceEvent::TitleChanged {
                workspace_id,
                tab_id,
                generation,
                title,
            } => {
                let Some(tab) = self
                    .workspaces
                    .get_mut(&workspace_id)
                    .and_then(|ws| ws.tabs.get_mut(&tab_id))
                else {
                    return;
                };
                if tab.generation != generation {
                    return;
                }
                tab.title = bounded_chars(&title, MAX_TITLE_BYTES)
                    .unwrap_or_else(|| title_from_url(Some(&tab.url)));
                if let Some((back, forward)) = tab.surface.history_state() {
                    tab.can_go_back = back;
                    tab.can_go_forward = forward;
                }
                let event = navigation_event(tab);
                self.push_navigation(event, cx);
            }
        }
    }

    fn push_navigation(&self, event: BrowserTabNavigationEvent, cx: &App) {
        self.emitter.push_event(
            json!({
                "type": "browserNavigation",
                "event": event,
            }),
            cx,
        );
    }

    fn complete_picker(&mut self, target: &BrowserTarget, epoch: u64, raw: &str, cx: &App) {
        let payload = match parse_picker_payload(raw) {
            Ok(payload) => payload,
            Err(_) => {
                self.emit_picker_unavailable(target, epoch, "invalid-inspector-payload", cx);
                return;
            }
        };
        let Some(tab) = self.tab_with_active_picker(target, epoch) else {
            return;
        };
        tab.picker = None;
        tab.picker_task = None;
        let mut event = BrowserElementSelectedEvent {
            workspace_id: tab.workspace_id.clone(),
            tab_id: tab.tab_id.clone(),
            generation: tab.generation,
            status: payload.status,
            reason: payload
                .reason
                .as_deref()
                .and_then(|reason| bounded_chars(reason, 200)),
            url: None,
            title: None,
            selector: None,
            accessible_name: None,
            text_snippet: None,
            rect: None,
            classes: Vec::new(),
            class_count: 0,
            source_hash: String::new(),
        };
        if payload.status == BrowserPickerStatus::Unavailable {
            event.reason = event
                .reason
                .or_else(|| Some("inspector-unavailable".into()));
            event.url = (!tab.url.is_empty()).then(|| tab.url.clone());
            event.title = (!tab.title.is_empty()).then(|| tab.title.clone());
        } else {
            let payload_url = payload
                .url
                .as_deref()
                .and_then(|url| normalize_browser_url(url, false).ok().flatten());
            if payload_url.is_none() {
                event.status = BrowserPickerStatus::Unavailable;
                event.reason = Some("unsafe-page-url".into());
            } else if payload_url.as_deref() != Some(tab.url.as_str()) {
                event.status = BrowserPickerStatus::Unavailable;
                event.reason = Some("page-changed".into());
            } else {
                event.url = payload_url;
                event.title = bounded_chars(
                    payload.title.as_deref().unwrap_or_default(),
                    MAX_TITLE_BYTES,
                );
                event.selector =
                    bounded_utf8_bytes(payload.selector.as_deref(), MAX_SELECTOR_BYTES);
                event.accessible_name = bounded_chars(
                    payload.accessible_name.as_deref().unwrap_or_default(),
                    MAX_ACCESSIBLE_NAME_CHARS,
                );
                event.text_snippet = bounded_chars(
                    payload.text_snippet.as_deref().unwrap_or_default(),
                    MAX_TEXT_CHARS,
                );
                event.rect = sanitize_rect(payload.rect);
                event.classes = payload
                    .classes
                    .into_iter()
                    .take(MAX_CLASSES)
                    .filter_map(|name| bounded_utf8_bytes(Some(&name), MAX_CLASS_NAME_BYTES))
                    .collect();
                event.class_count = payload
                    .class_count
                    .min(MAX_CLASSES)
                    .max(event.classes.len());
                event.source_hash = browser_source_hash(&event);
            }
        }
        self.emitter.push_event(
            json!({ "type": "browserElementSelected", "event": event }),
            cx,
        );
    }

    fn emit_picker_unavailable(
        &mut self,
        target: &BrowserTarget,
        epoch: u64,
        reason: &str,
        cx: &App,
    ) {
        let Some(tab) = self.tab_with_active_picker(target, epoch) else {
            return;
        };
        tab.picker = None;
        tab.picker_task = None;
        let event = BrowserElementSelectedEvent {
            workspace_id: tab.workspace_id.clone(),
            tab_id: tab.tab_id.clone(),
            generation: tab.generation,
            status: BrowserPickerStatus::Unavailable,
            reason: bounded_chars(reason, 200),
            url: (!tab.url.is_empty()).then(|| tab.url.clone()),
            title: (!tab.title.is_empty()).then(|| tab.title.clone()),
            selector: None,
            accessible_name: None,
            text_snippet: None,
            rect: None,
            classes: Vec::new(),
            class_count: 0,
            source_hash: String::new(),
        };
        self.emitter.push_event(
            json!({ "type": "browserElementSelected", "event": event }),
            cx,
        );
    }

    fn tab_with_active_picker(
        &mut self,
        target: &BrowserTarget,
        epoch: u64,
    ) -> Option<&mut BrowserTab> {
        let tab = self
            .workspaces
            .get_mut(&target.workspace_id)?
            .tabs
            .get_mut(&target.tab_id)?;
        let active = tab.picker.is_some_and(|p| {
            p.generation == target.generation
                && p.epoch == epoch
                && tab.generation == target.generation
        });
        active.then_some(tab)
    }

    fn remove_inflight(&mut self, target: &BrowserTarget, request_id: u64) {
        if let Some(tab) = self
            .workspaces
            .get_mut(&target.workspace_id)
            .and_then(|ws| ws.tabs.get_mut(&target.tab_id))
        {
            tab.inflight_tasks.remove(&request_id);
        }
    }
}

fn navigation_event(tab: &BrowserTab) -> BrowserTabNavigationEvent {
    BrowserTabNavigationEvent {
        workspace_id: tab.workspace_id.clone(),
        tab_id: tab.tab_id.clone(),
        generation: tab.generation,
        url: tab.url.clone(),
        title: tab.title.clone(),
        can_go_back: tab.can_go_back,
        can_go_forward: tab.can_go_forward,
    }
}

async fn with_timeout<T, Fut, Timer>(future: Fut, timeout: Timer) -> Option<T>
where
    Fut: Future<Output = T>,
    Timer: Future<Output = ()>,
{
    let mut future = std::pin::pin!(future);
    let mut timeout = std::pin::pin!(timeout);
    std::future::poll_fn(|cx| {
        if let Poll::Ready(value) = future.as_mut().poll(cx) {
            return Poll::Ready(Some(value));
        }
        if timeout.as_mut().poll(cx).is_ready() {
            return Poll::Ready(None);
        }
        Poll::Pending
    })
    .await
}
