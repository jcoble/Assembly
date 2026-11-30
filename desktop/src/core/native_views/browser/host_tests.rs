//! Focused Kind 1 (security, cleanup, bounded capture) and Kind 3 (browser host lifecycle IPC round-trip) tests
//! for `BrowserHost`. Uses a headless `FakeBrowserSurface` and `FakeEmitter` so tests verify real GPUI task
//! ownership and cancellation without launching GTK or AppKit.

use std::cell::RefCell;
use std::rc::Rc;
use std::time::Duration;

use futures_channel::mpsc::UnboundedSender;
use futures_channel::oneshot;
use gpui::TestAppContext;
use gpui_kit::{App, AppContext as _, EmptyView, Window};
use serde_json::{Value, json};

use super::BrowserHost;
use crate::core::native_views::browser::host_state::BrowserEventEmitter;
use crate::core::native_views::browser::protocol::{
    BrowserBounds, BrowserBoundsInput, BrowserCommand, BrowserCommandError, BrowserErrorCode,
    BrowserNavigationInput, BrowserPickerInput, BrowserPickerMode, BrowserRect,
    BrowserRectInspectionInput, BrowserTabInput, BrowserTarget, BrowserViewport,
    BrowserViewportInput, BrowserWorkspaceTarget,
};
use crate::core::native_views::browser::surface::{
    BrowserLoadPhase, BrowserSurface, BrowserSurfaceEvent, BrowserSurfaceFactory,
};
use crate::core::native_views::browser::validation::{
    MAX_CAPTURE_BYTES, normalize_browser_url, validate_capture_png, validate_external_browser_url,
};
use crate::core::native_views::passthrough_surface::LogicalRect;

/// Minimal valid 1x1 PNG bytes for capture contract tests.
const SAMPLE_PNG: &[u8] = &[
    0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, b'I', b'H', b'D', b'R', 0, 0, 0,
    1, 0, 0, 0, 1, 8, 2, 0, 0, 0, 144, 119, 83, 222, 0, 0, 0, 0, b'I', b'E', b'N', b'D', 174, 66,
    96, 130,
];

#[derive(Default)]
pub(super) struct FakeSurfaceLog {
    pub(super) calls: Vec<String>,
    pub(super) created_bounds: Vec<Option<BrowserBounds>>,
    pub(super) closed: usize,
    pub(super) hidden: usize,
    pub(super) inspect_reply: Option<String>,
    pub(super) snapshot_reply: Option<Result<(Vec<u8>, u32, u32), String>>,
    pub(super) hold_snapshot: bool,
    pub(super) events_tx: Option<UnboundedSender<BrowserSurfaceEvent>>,
}

struct FakeBrowserSurface {
    log: Rc<RefCell<FakeSurfaceLog>>,
    /// Kept alive when `hold_snapshot` is true so tests can prove tab close cancels pending capture tasks.
    held_snapshots: Vec<oneshot::Sender<Result<(Vec<u8>, u32, u32), String>>>,
}

impl BrowserSurface for FakeBrowserSurface {
    fn set_bounds(&mut self, bounds: BrowserBounds) -> Result<(), BrowserCommandError> {
        self.log.borrow_mut().calls.push(format!(
            "bounds:{:.0},{:.0},{:.0}x{:.0}",
            bounds.x, bounds.y, bounds.width, bounds.height
        ));
        Ok(())
    }

    fn show(&mut self) -> Result<(), BrowserCommandError> {
        self.log.borrow_mut().calls.push("show".into());
        Ok(())
    }

    fn hide(&mut self) -> Result<(), BrowserCommandError> {
        let mut log = self.log.borrow_mut();
        log.calls.push("hide".into());
        log.hidden += 1;
        Ok(())
    }

    fn close(&mut self) -> Result<(), BrowserCommandError> {
        let mut log = self.log.borrow_mut();
        log.calls.push("close".into());
        log.closed += 1;
        Ok(())
    }

    fn navigate(&mut self, url: &str, generation: u64) -> Result<(), BrowserCommandError> {
        self.log
            .borrow_mut()
            .calls
            .push(format!("navigate:{generation}:{url}"));
        Ok(())
    }

    fn reload(&mut self) -> Result<(), BrowserCommandError> {
        self.log.borrow_mut().calls.push("reload".into());
        Ok(())
    }

    fn go_back(&mut self) -> Result<(), BrowserCommandError> {
        self.log.borrow_mut().calls.push("back".into());
        Ok(())
    }

    fn go_forward(&mut self) -> Result<(), BrowserCommandError> {
        self.log.borrow_mut().calls.push("forward".into());
        Ok(())
    }

    fn history_state(&self) -> Option<(bool, bool)> {
        Some((true, false))
    }

    fn eval(&self, script: &str) -> Result<(), BrowserCommandError> {
        self.log.borrow_mut().calls.push(format!("eval:{script}"));
        Ok(())
    }

    fn eval_with_callback(
        &self,
        script: &str,
    ) -> Result<oneshot::Receiver<String>, BrowserCommandError> {
        let (tx, rx) = oneshot::channel();
        let reply = self.log.borrow().inspect_reply.clone();
        self.log
            .borrow_mut()
            .calls
            .push(format!("eval_cb:{script}"));
        if let Some(reply) = reply {
            let _ = tx.send(reply);
        }
        Ok(rx)
    }

    fn snapshot(
        &self,
    ) -> Result<oneshot::Receiver<Result<(Vec<u8>, u32, u32), String>>, BrowserCommandError> {
        let (tx, rx) = oneshot::channel();
        let mut log = self.log.borrow_mut();
        log.calls.push("snapshot".into());
        if log.hold_snapshot {
            // Intentionally drop or park via an error-free pending channel; tests inspect cancellation on close.
            let _ = &self.held_snapshots;
            std::mem::forget(tx);
            return Ok(rx);
        }
        if let Some(reply) = log.snapshot_reply.clone() {
            let _ = tx.send(reply);
        }
        Ok(rx)
    }

    fn open_devtools(&self) -> Result<(), BrowserCommandError> {
        self.log.borrow_mut().calls.push("devtools".into());
        Ok(())
    }
}

pub(super) struct FakeFactory(pub(super) Rc<RefCell<FakeSurfaceLog>>);

impl BrowserSurfaceFactory for FakeFactory {
    fn create(
        &self,
        input: &BrowserTabInput,
        _initial_url: Option<&str>,
        events: UnboundedSender<BrowserSurfaceEvent>,
        _window: &mut Window,
        _cx: &App,
    ) -> Result<Box<dyn BrowserSurface>, BrowserCommandError> {
        let mut log = self.0.borrow_mut();
        log.events_tx = Some(events);
        log.created_bounds.push(input.bounds);
        log.calls.push("create".into());
        drop(log);
        Ok(Box::new(FakeBrowserSurface {
            log: self.0.clone(),
            held_snapshots: Vec::new(),
        }))
    }
}

#[derive(Default)]
pub(super) struct FakeEmitterState {
    pub(super) events: Vec<Value>,
    pub(super) holes: Vec<Option<LogicalRect>>,
    pub(super) external_urls: Vec<String>,
}

pub(super) struct FakeEmitter(pub(super) Rc<RefCell<FakeEmitterState>>);

impl BrowserEventEmitter for FakeEmitter {
    fn push_event(&self, payload: Value, _cx: &App) {
        self.0.borrow_mut().events.push(payload);
    }

    fn set_browser_hole(&self, rect: Option<LogicalRect>, _cx: &App) {
        self.0.borrow_mut().holes.push(rect);
    }

    fn open_external_url(&self, url: String, _window: &mut Window, _cx: &mut App) {
        self.0.borrow_mut().external_urls.push(url);
    }
}

/// Kind 1 safety test: URL scheme allowlists enforce `http`/`https` only for `openExternal` and refuse unsafe
/// schemes, credentials, and control characters for `navigateTab`.
#[test]
fn url_allowlists_reject_unsafe_schemes_and_credentials() {
    assert_eq!(
        normalize_browser_url("https://example.com/docs", false).unwrap(),
        Some("https://example.com/docs".into())
    );
    assert_eq!(
        normalize_browser_url("http://127.0.0.1:5180/", false).unwrap(),
        Some("http://127.0.0.1:5180/".into())
    );
    for bad in [
        "javascript:alert(1)",
        "data:text/html,<h1>x</h1>",
        "https://user:pass@example.com/",
        "file://remote-host/etc/passwd",
        "https://example.com/\nbad",
        "",
    ] {
        assert_eq!(
            normalize_browser_url(bad, false).unwrap_err().code,
            BrowserErrorCode::InvalidUrl,
            "navigate should reject {bad}"
        );
    }

    assert_eq!(
        validate_external_browser_url("https://example.com/app").unwrap(),
        "https://example.com/app"
    );
    for bad in [
        "file:///tmp/run.command",
        "file://localhost/tmp/test.html",
        "javascript:alert(1)",
        "assembly://notion-oauth?state=1&code=2",
        "https://user:pass@example.com/",
        "about:blank",
    ] {
        assert_eq!(
            validate_external_browser_url(bad).unwrap_err().code,
            BrowserErrorCode::InvalidUrl,
            "openExternal should reject {bad}"
        );
    }
}

/// Kind 1 edge-case test: captured viewport PNGs enforce non-empty magic bytes and the 16 MiB size ceiling.
#[test]
fn capture_validation_enforces_png_magic_and_size_bound() {
    assert!(validate_capture_png(SAMPLE_PNG, 1, 1).is_ok());
    assert_eq!(
        validate_capture_png(b"not-a-png", 10, 10).unwrap_err().code,
        BrowserErrorCode::Native
    );
    assert_eq!(
        validate_capture_png(SAMPLE_PNG, 0, 10).unwrap_err().code,
        BrowserErrorCode::Native
    );
    let mut oversized = SAMPLE_PNG.to_vec();
    oversized.resize(MAX_CAPTURE_BYTES + 1, 0);
    assert_eq!(
        validate_capture_png(&oversized, 100, 100).unwrap_err().code,
        BrowserErrorCode::CaptureTooLarge
    );
}

/// Kind 3 contract test: full browser host lifecycle (`create` -> `bounds` -> `navigate` -> `viewport` ->
/// `inspectRect` -> `captureViewport` -> `openExternal` -> `hideWorkspace` -> `closeTab`) updates `browser_hole`,
/// forwards responses/events, and disposes cleanly.
#[gpui::test]
fn browser_host_lifecycle_round_trip(cx: &mut TestAppContext) {
    let surface_log = Rc::new(RefCell::new(FakeSurfaceLog {
        inspect_reply: Some(
            json!({
                "status": "selected",
                "url": "https://example.com/dashboard",
                "title": "Dashboard",
                "selector": "main > button#save",
                "role": "button",
                "accessibleName": "Save",
                "textSnippet": "Save changes",
                "rect": { "x": 12.0, "y": 24.0, "width": 96.0, "height": 32.0 },
                "classes": ["btn", "primary"],
                "classCount": 2
            })
            .to_string(),
        ),
        snapshot_reply: Some(Ok((SAMPLE_PNG.to_vec(), 800, 600))),
        ..Default::default()
    }));
    let emitter_state = Rc::new(RefCell::new(FakeEmitterState::default()));

    let (_, win_cx) = cx.add_window_view(|window, cx| {
        let content = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(content, window, cx)
    });

    let host = win_cx.update(|window, cx| {
        cx.new(|cx| {
            BrowserHost::with_parts(
                Box::new(FakeFactory(surface_log.clone())),
                Box::new(FakeEmitter(emitter_state.clone())),
                Duration::from_millis(200),
                Duration::from_millis(500),
                window,
                cx,
            )
        })
    });

    let send = |win_cx: &mut gpui::VisualTestContext, id: u64, cmd: BrowserCommand| {
        win_cx.update(|window, cx| {
            host.update(cx, |host, cx| host.handle_command(id, cmd, window, cx));
        });
    };

    // 1. Create tab + place bounds.
    send(
        win_cx,
        1,
        BrowserCommand::CreateTab(BrowserTabInput {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 1,
            url: "https://example.com/".into(),
            bounds: None,
            viewport: None,
            profile_id: None,
        }),
    );
    send(
        win_cx,
        2,
        BrowserCommand::SetTabBounds(BrowserBoundsInput {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 1,
            bounds: BrowserBounds {
                x: 600.0,
                y: 88.0,
                width: 800.0,
                height: 700.0,
            },
        }),
    );
    assert_eq!(
        emitter_state.borrow().holes.last().copied().flatten(),
        Some(LogicalRect {
            x: 600.0,
            y: 88.0,
            width: 800.0,
            height: 700.0,
        })
    );

    // 2. Navigate (advances generation to 2) + surface page-load notification + viewport preset.
    send(
        win_cx,
        3,
        BrowserCommand::NavigateTab(BrowserNavigationInput {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 2,
            url: "https://example.com/dashboard".into(),
        }),
    );
    send(
        win_cx,
        4,
        BrowserCommand::SetTabViewport(BrowserViewportInput {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 2,
            viewport: BrowserViewport {
                preset: Some("tablet".into()),
                width: Some(768.0),
                height: Some(600.0),
            },
        }),
    );
    if let Some(tx) = surface_log.borrow().events_tx.clone() {
        let _ = tx.unbounded_send(BrowserSurfaceEvent::PageLoad {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 2,
            phase: BrowserLoadPhase::Finished,
            url: "https://example.com/dashboard".into(),
        });
    }
    win_cx.run_until_parked();

    // 3. Inspect DOM rect + capture viewport PNG + open external URL.
    send(
        win_cx,
        5,
        BrowserCommand::InspectRect(BrowserRectInspectionInput {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 2,
            rect: BrowserRect {
                x: 20.0,
                y: 30.0,
                width: 1.0,
                height: 1.0,
            },
        }),
    );
    send(
        win_cx,
        6,
        BrowserCommand::CaptureViewport(BrowserTarget {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 2,
        }),
    );
    send(
        win_cx,
        7,
        BrowserCommand::OpenExternal(BrowserTarget {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 2,
        }),
    );
    win_cx.run_until_parked();

    // 4. Hide workspace clears `browser_hole`; close tab disposes native surface cleanly.
    send(
        win_cx,
        8,
        BrowserCommand::HideWorkspace(BrowserWorkspaceTarget {
            workspace_id: "ws-1".into(),
        }),
    );
    assert_eq!(emitter_state.borrow().holes.last().copied().flatten(), None);

    send(
        win_cx,
        9,
        BrowserCommand::CloseTab(BrowserTarget {
            workspace_id: "ws-1".into(),
            tab_id: "tab-1".into(),
            generation: 2,
        }),
    );

    let events = emitter_state.borrow().events.clone();
    let inspect_resp = events
        .iter()
        .find(|e| e["type"] == "browserResponse" && e["requestId"] == 5)
        .expect("inspectRect response");
    assert_eq!(inspect_resp["ok"], true);
    assert_eq!(inspect_resp["result"]["selector"], "main > button#save");

    let capture_resp = events
        .iter()
        .find(|e| e["type"] == "browserResponse" && e["requestId"] == 6)
        .expect("captureViewport response");
    assert_eq!(capture_resp["ok"], true);
    assert_eq!(capture_resp["result"]["mimeType"], "image/png");
    assert_eq!(capture_resp["result"]["width"], 800);

    assert_eq!(
        emitter_state.borrow().external_urls,
        vec!["https://example.com/dashboard".to_string()]
    );
    assert!(events.iter().any(|e| e["type"] == "browserNavigation"));
    assert!(events.iter().any(|e| e["type"] == "browserTabClosed"));
    assert_eq!(surface_log.borrow().closed, 1);
    win_cx.update(|_, cx| assert_eq!(host.read(cx).live_tab_count(), 0));
}

/// Kind 1 cancellation & cleanup test: hiding a workspace or closing a tab disposes armed element-picker tasks,
/// cancels in-flight capture tasks with an error response, and releases the native surface.
#[gpui::test]
fn hide_and_close_dispose_picker_and_inflight_tasks(cx: &mut TestAppContext) {
    let surface_log = Rc::new(RefCell::new(FakeSurfaceLog {
        hold_snapshot: true,
        ..Default::default()
    }));
    let emitter_state = Rc::new(RefCell::new(FakeEmitterState::default()));

    let (_, win_cx) = cx.add_window_view(|window, cx| {
        let content = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(content, window, cx)
    });

    let host = win_cx.update(|window, cx| {
        cx.new(|cx| {
            BrowserHost::with_parts(
                Box::new(FakeFactory(surface_log.clone())),
                Box::new(FakeEmitter(emitter_state.clone())),
                Duration::from_millis(200),
                Duration::from_secs(5),
                window,
                cx,
            )
        })
    });

    win_cx.update(|window, cx| {
        host.update(cx, |host, cx| {
            host.handle_command(
                1,
                BrowserCommand::CreateTab(BrowserTabInput {
                    workspace_id: "ws-clean".into(),
                    tab_id: "tab-clean".into(),
                    generation: 1,
                    url: "https://example.com/".into(),
                    bounds: None,
                    viewport: None,
                    profile_id: None,
                }),
                window,
                cx,
            );
            host.handle_command(
                2,
                BrowserCommand::ArmElementPicker(BrowserPickerInput {
                    workspace_id: "ws-clean".into(),
                    tab_id: "tab-clean".into(),
                    generation: 1,
                    mode: BrowserPickerMode::Annotation,
                }),
                window,
                cx,
            );
            assert!(host.has_active_picker("ws-clean", "tab-clean"));

            // Hiding the workspace must cancel the picker and drop its task immediately.
            host.handle_command(
                3,
                BrowserCommand::HideWorkspace(BrowserWorkspaceTarget {
                    workspace_id: "ws-clean".into(),
                }),
                window,
                cx,
            );
            assert!(!host.has_active_picker("ws-clean", "tab-clean"));

            // Start an in-flight capture and close the tab before it finishes.
            host.handle_command(
                4,
                BrowserCommand::CaptureViewport(BrowserTarget {
                    workspace_id: "ws-clean".into(),
                    tab_id: "tab-clean".into(),
                    generation: 1,
                }),
                window,
                cx,
            );
            assert_eq!(host.inflight_task_count("ws-clean", "tab-clean"), 1);

            host.handle_command(
                5,
                BrowserCommand::CloseTab(BrowserTarget {
                    workspace_id: "ws-clean".into(),
                    tab_id: "tab-clean".into(),
                    generation: 1,
                }),
                window,
                cx,
            );
            assert_eq!(host.live_tab_count(), 0);
        });
    });

    assert_eq!(surface_log.borrow().closed, 1);
    assert!(
        emitter_state
            .borrow()
            .events
            .iter()
            .any(|e| e["type"] == "browserResponse" && e["requestId"] == 4 && e["ok"] == false),
        "closing a tab must immediately fail and cancel any in-flight capture request"
    );
}
