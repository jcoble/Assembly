//! Unit tests for `PassthroughSurface` hit-test geometry and `HybridIpcMessage` parsing/validation.

use super::{
    HoleGeometry, HybridHostEvent, HybridIpcMessage, LogicalRect, is_allowed_external_url,
};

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
        files_hole: None,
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
fn passes_through_multi_hole_chat_files_and_browser_respecting_occluders() {
    let geometry = HoleGeometry {
        hole: Some(LogicalRect {
            x: 240.0,
            y: 52.0,
            width: 600.0,
            height: 700.0,
        }),
        files_hole: Some(LogicalRect {
            x: 1400.0,
            y: 88.0,
            width: 290.0,
            height: 660.0,
        }),
        browser_hole: Some(LogicalRect {
            x: 860.0,
            y: 88.0,
            width: 520.0,
            height: 660.0,
        }),
        occluders: vec![LogicalRect {
            x: 1450.0,
            y: 160.0,
            width: 190.0,
            height: 200.0,
        }],
        drag_rects: Vec::new(),
    };

    assert!(geometry.passes_through(400.0, 300.0));
    assert!(geometry.passes_through(1000.0, 300.0));
    assert!(geometry.passes_through(1420.0, 120.0));
    // Floating SvelteKit context menu over Files takes precedence over files_hole.
    assert!(!geometry.passes_through(1500.0, 240.0));
    // Right-panel tab header above files_hole stays in WKWebView.
    assert!(!geometry.passes_through(1500.0, 60.0));
}

#[test]
fn parses_slot_and_select_session_ipc_messages() {
    let slot: HybridIpcMessage = serde_json::from_str(
        r#"{"t":"slot","hole":{"x":240,"y":48,"width":600,"height":500},"occluders":[{"x":300,"y":50,"width":200,"height":150}],"drag_rects":[{"x":420,"y":0,"width":240,"height":44}]}"#,
    )
    .unwrap();
    assert!(
        matches!(slot, HybridIpcMessage::Slot { hole: Some(_), files_hole: None, occluders, drag_rects } if occluders.len() == 1 && drag_rects.len() == 1)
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
        HybridIpcMessage::NewSession {
            project_id: None,
            folder: None,
        }
    );

    let new_session_for_project: HybridIpcMessage =
        serde_json::from_str(r#"{"t":"new_session","project_id":"proj-1"}"#).unwrap();
    assert_eq!(
        new_session_for_project,
        HybridIpcMessage::NewSession {
            project_id: Some("proj-1".into()),
            folder: None,
        }
    );

    let new_session_for_worktree: HybridIpcMessage = serde_json::from_str(
        r#"{"t":"new_session","project_id":"proj-1","folder":"/dev/worktrees/feat-verify-wt"}"#,
    )
    .unwrap();
    assert_eq!(
        new_session_for_worktree,
        HybridIpcMessage::NewSession {
            project_id: Some("proj-1".into()),
            folder: Some("/dev/worktrees/feat-verify-wt".into()),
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

    let changed: HybridIpcMessage = serde_json::from_str(r#"{"t":"providers_changed"}"#).unwrap();
    assert_eq!(changed, HybridIpcMessage::ProvidersChanged);

    let created: HybridIpcMessage = serde_json::from_str(
        r#"{"t":"project_created","project_id":"proj-9","machine":"workbox-test","title":"Assembly Core"}"#,
    )
    .unwrap();
    assert_eq!(
        created,
        HybridIpcMessage::ProjectCreated {
            project_id: "proj-9".into(),
            machine: "workbox-test".into(),
            title: "Assembly Core".into(),
        }
    );
}

#[test]
fn parses_files_slot_and_files_command_ipc_messages() {
    let slot: HybridIpcMessage = serde_json::from_str(
        r#"{"t":"slot","hole":{"x":240,"y":48,"width":600,"height":500},"files_hole":{"x":1400,"y":84,"width":300,"height":600},"occluders":[],"drag_rects":[]}"#,
    )
    .unwrap();
    assert!(matches!(
        slot,
        HybridIpcMessage::Slot {
            hole: Some(_),
            files_hole: Some(_),
            ..
        }
    ));

    let set_files: HybridIpcMessage = serde_json::from_str(
        r#"{"t":"set_files_target","session_id":"sess-42","machine":"workbox-test","checkout_root":"/repo","folder_view_id":null,"read_only_reason":"busy"}"#,
    )
    .unwrap();
    assert_eq!(
        set_files,
        HybridIpcMessage::SetFilesTarget {
            session_id: Some("sess-42".into()),
            machine: Some("workbox-test".into()),
            checkout_root: Some("/repo".into()),
            folder_view_id: None,
            read_only_reason: Some("busy".into()),
        }
    );

    assert_eq!(
        serde_json::from_str::<HybridIpcMessage>(r#"{"t":"focus_files_filter"}"#).unwrap(),
        HybridIpcMessage::FocusFilesFilter
    );
    assert_eq!(
        serde_json::from_str::<HybridIpcMessage>(r#"{"t":"refresh_files"}"#).unwrap(),
        HybridIpcMessage::RefreshFiles
    );
    assert_eq!(
        serde_json::from_str::<HybridIpcMessage>(
            r#"{"t":"files_command","action":"rename","path":"src/a.rs","destination":"src/b.rs"}"#
        )
        .unwrap(),
        HybridIpcMessage::FilesCommand {
            action: "rename".into(),
            path: Some("src/a.rs".into()),
            destination: Some("src/b.rs".into()),
        }
    );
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

#[test]
fn serializes_open_settings_and_chat_focused_outbound_events() {
    let open_settings =
        serde_json::to_value(HybridHostEvent::OpenSettings { section: "plugins" }).unwrap();
    assert_eq!(
        open_settings,
        serde_json::json!({
            "type": "openSettings",
            "section": "plugins",
        })
    );

    let chat_focused = serde_json::to_value(HybridHostEvent::ChatFocused).unwrap();
    assert_eq!(
        chat_focused,
        serde_json::json!({
            "type": "chatFocused",
        })
    );
}
