//! Unit tests for `PassthroughSurface` hit-test geometry and `HybridIpcMessage` parsing/validation.

use super::{HoleGeometry, HybridIpcMessage, LogicalRect, is_allowed_external_url};

#[test]
fn passes_through_only_inside_unoccluded_chat_hole() {
    let hole = LogicalRect {
        x: 260.0,
        y: 52.0,
        width: 800.0,
        height: 700.0,
    };
    let popup = LogicalRect {
        x: 300.0,
        y: 60.0,
        width: 240.0,
        height: 220.0,
    };
    let browser_hole = LogicalRect {
        x: 1100.0,
        y: 88.0,
        width: 500.0,
        height: 660.0,
    };
    let geometry = HoleGeometry {
        hole: Some(hole),
        browser_hole: Some(browser_hole),
        occluders: vec![popup],
        drag_rects: vec![LogicalRect {
            x: 420.0,
            y: 0.0,
            width: 300.0,
            height: 44.0,
        }],
    };

    // Inside left SvelteKit sidebar -> stays in WKWebView.
    assert!(!geometry.passes_through(100.0, 200.0));
    // Inside top bar button area (outside drag strip) -> stays in WKWebView.
    assert!(!geometry.passes_through(120.0, 20.0));
    // Inside empty top bar drag strip -> passes through to GPUI native window drag.
    assert!(geometry.passes_through(500.0, 20.0));
    // Inside unoccluded Chat hole -> passes straight through to GPUI SessionPane!
    assert!(geometry.passes_through(700.0, 400.0));
    // Inside unoccluded embedded browser viewport hole -> passes through to child browser WebView!
    assert!(geometry.passes_through(1300.0, 400.0));
    // Inside SvelteKit dropdown floating OVER Chat -> stays in WKWebView!
    assert!(!geometry.passes_through(350.0, 120.0));

    // When Editor/Git tab covers Chat (`hole: None`) -> nothing passes through.
    let editor_mode = HoleGeometry::default();
    assert!(!editor_mode.passes_through(700.0, 400.0));
}

#[test]
fn parses_slot_and_select_session_ipc_messages() {
    let slot: HybridIpcMessage = serde_json::from_str(
        r#"{"t":"slot","hole":{"x":240,"y":48,"width":600,"height":500},"occluders":[{"x":300,"y":50,"width":200,"height":150}],"drag_rects":[{"x":420,"y":0,"width":240,"height":44}]}"#,
    )
    .unwrap();
    assert!(
        matches!(slot, HybridIpcMessage::Slot { hole: Some(_), occluders, drag_rects } if occluders.len() == 1 && drag_rects.len() == 1)
    );

    let pick: HybridIpcMessage =
        serde_json::from_str(r#"{"t":"select_session","id":"sess-42"}"#).unwrap();
    assert_eq!(
        pick,
        HybridIpcMessage::SelectSession {
            id: "sess-42".into(),
            machine: None
        }
    );

    let new_session: HybridIpcMessage = serde_json::from_str(r#"{"t":"new_session"}"#).unwrap();
    assert_eq!(
        new_session,
        HybridIpcMessage::NewSession { project_id: None }
    );

    let new_session_for_project: HybridIpcMessage =
        serde_json::from_str(r#"{"t":"new_session","project_id":"proj-1"}"#).unwrap();
    assert_eq!(
        new_session_for_project,
        HybridIpcMessage::NewSession {
            project_id: Some("proj-1".into()),
        }
    );

    let ready: HybridIpcMessage = serde_json::from_str(r#"{"t":"ready"}"#).unwrap();
    assert_eq!(ready, HybridIpcMessage::Ready);

    let focus_web: HybridIpcMessage = serde_json::from_str(r#"{"t":"focus_web"}"#).unwrap();
    assert_eq!(focus_web, HybridIpcMessage::FocusWeb);

    let open_url: HybridIpcMessage = serde_json::from_str(
        r#"{"t":"open_external_url","url":"https://github.com/login/oauth/authorize?state=abc"}"#,
    )
    .unwrap();
    assert_eq!(
        open_url,
        HybridIpcMessage::OpenExternalUrl {
            url: "https://github.com/login/oauth/authorize?state=abc".into(),
        }
    );

    let signed_in: HybridIpcMessage =
        serde_json::from_str(r#"{"t":"provider_signed_in"}"#).unwrap();
    assert_eq!(signed_in, HybridIpcMessage::ProviderSignedIn);
}

#[test]
fn open_external_url_scheme_allowlist_accepts_only_http_and_https() {
    assert!(is_allowed_external_url(
        "https://github.com/login/oauth/authorize?state=abc"
    ));
    assert!(is_allowed_external_url("http://127.0.0.1:8787/start"));
    for bad in [
        "javascript:alert(1)",
        "file:///etc/passwd",
        "assembly://github-oauth?state=a&code=b",
        "mailto:user@example.com",
        "data:text/html,hi",
        "https://github.com/login\n/evil",
        "https://github.com/login with space",
        "",
    ] {
        assert!(!is_allowed_external_url(bad), "{bad}");
    }
}
