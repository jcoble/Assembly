//! Kind 1/2 regression tests for `BrowserHost` review findings:
//! - Initial `createTab` bounds immediately configure `browser_hole` and hide previously visible tabs across workspaces.
//! - Stale-generation `closeTab` is rejected without destroying a navigated tab.
//! - In-page navigations and redirects cancel any armed element picker and reset stale page titles.

use std::cell::RefCell;
use std::rc::Rc;
use std::time::Duration;

use gpui::TestAppContext;
use gpui_kit::{AppContext as _, EmptyView};

use super::BrowserHost;
use super::tests::{FakeEmitter, FakeEmitterState, FakeFactory, FakeSurfaceLog};
use crate::core::native_views::browser::protocol::{
    BrowserBounds, BrowserCommand, BrowserNavigationInput, BrowserPickerInput, BrowserPickerMode,
    BrowserTabInput, BrowserTarget,
};
use crate::core::native_views::browser::surface::{BrowserLoadPhase, BrowserSurfaceEvent};
use crate::core::native_views::passthrough_surface::LogicalRect;

/// Kind 1/2 regression: `createTab` with initial bounds immediately publishes `browser_hole` and hides
/// previously visible tabs across workspaces so at most one native browser surface is visible at once.
#[gpui::test]
fn create_tab_applies_initial_bounds_and_hides_previously_visible_tabs_across_workspaces(
    cx: &mut TestAppContext,
) {
    let surface_log = Rc::new(RefCell::new(FakeSurfaceLog::default()));
    let emitter_state = Rc::new(RefCell::new(FakeEmitterState::default()));

    let (_, win_cx) = cx.add_window_view(|_, _| EmptyView);
    let host = win_cx.update(|window, cx| {
        cx.new(|cx| {
            BrowserHost::with_parts(
                Box::new(FakeFactory(surface_log.clone())),
                Box::new(FakeEmitter(emitter_state.clone())),
                Duration::from_millis(200),
                Duration::from_millis(200),
                window,
                cx,
            )
        })
    });

    let first_bounds = BrowserBounds {
        x: 640.0,
        y: 80.0,
        width: 500.0,
        height: 400.0,
    };
    let second_bounds = BrowserBounds {
        x: 700.0,
        y: 96.0,
        width: 600.0,
        height: 480.0,
    };

    win_cx.update(|window, cx| {
        host.update(cx, |host, cx| {
            // Creating tab-1 in ws-1 with initial bounds publishes browser_hole immediately.
            host.handle_command(
                1,
                BrowserCommand::CreateTab(BrowserTabInput {
                    workspace_id: "ws-1".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                    url: "https://one.example/".into(),
                    bounds: Some(first_bounds),
                    viewport: None,
                    profile_id: None,
                }),
                window,
                cx,
            );
            assert!(host.is_tab_visible("ws-1", "tab-1"));
            assert_eq!(
                emitter_state.borrow().holes.last().copied().flatten(),
                Some(LogicalRect {
                    x: 640.0,
                    y: 80.0,
                    width: 500.0,
                    height: 400.0,
                })
            );

            // Creating tab-2 in another workspace ws-2 hides tab-1 and updates browser_hole deterministically.
            host.handle_command(
                2,
                BrowserCommand::CreateTab(BrowserTabInput {
                    workspace_id: "ws-2".into(),
                    tab_id: "tab-2".into(),
                    generation: 1,
                    url: "https://two.example/".into(),
                    bounds: Some(second_bounds),
                    viewport: None,
                    profile_id: None,
                }),
                window,
                cx,
            );
            assert!(!host.is_tab_visible("ws-1", "tab-1"));
            assert!(host.is_tab_visible("ws-2", "tab-2"));
            assert_eq!(surface_log.borrow().created_bounds.len(), 2);
            assert_eq!(surface_log.borrow().created_bounds[0], Some(first_bounds));
            assert_eq!(surface_log.borrow().created_bounds[1], Some(second_bounds));
            assert_eq!(
                emitter_state.borrow().holes.last().copied().flatten(),
                Some(LogicalRect {
                    x: 700.0,
                    y: 96.0,
                    width: 600.0,
                    height: 480.0,
                })
            );

            // Showing tab-1 again hides tab-2 in ws-2 and switches browser_hole back to tab-1.
            host.handle_command(
                3,
                BrowserCommand::ShowTab(BrowserTarget {
                    workspace_id: "ws-1".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                }),
                window,
                cx,
            );
            assert!(host.is_tab_visible("ws-1", "tab-1"));
            assert!(!host.is_tab_visible("ws-2", "tab-2"));
            assert_eq!(
                emitter_state.borrow().holes.last().copied().flatten(),
                Some(LogicalRect {
                    x: 640.0,
                    y: 80.0,
                    width: 500.0,
                    height: 400.0,
                })
            );
        });
    });
}

/// Kind 1/2 regression: a stale-generation `closeTab` command must be rejected and leave a navigated tab alive.
#[gpui::test]
fn close_tab_rejects_stale_generation_and_preserves_navigated_tab(cx: &mut TestAppContext) {
    let surface_log = Rc::new(RefCell::new(FakeSurfaceLog::default()));
    let emitter_state = Rc::new(RefCell::new(FakeEmitterState::default()));

    let (_, win_cx) = cx.add_window_view(|_, _| EmptyView);
    let host = win_cx.update(|window, cx| {
        cx.new(|cx| {
            BrowserHost::with_parts(
                Box::new(FakeFactory(surface_log.clone())),
                Box::new(FakeEmitter(emitter_state.clone())),
                Duration::from_millis(200),
                Duration::from_millis(200),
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
                    workspace_id: "ws-close".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                    url: "https://one.example/".into(),
                    bounds: None,
                    viewport: None,
                    profile_id: None,
                }),
                window,
                cx,
            );
            host.handle_command(
                2,
                BrowserCommand::NavigateTab(BrowserNavigationInput {
                    workspace_id: "ws-close".into(),
                    tab_id: "tab-1".into(),
                    generation: 2,
                    url: "https://two.example/".into(),
                }),
                window,
                cx,
            );
            // Delayed close for generation 1 must fail with staleGeneration and keep tab-1 alive.
            host.handle_command(
                3,
                BrowserCommand::CloseTab(BrowserTarget {
                    workspace_id: "ws-close".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                }),
                window,
                cx,
            );
            assert_eq!(host.live_tab_count(), 1);
            assert_eq!(surface_log.borrow().closed, 0);

            // Current generation 2 closes cleanly.
            host.handle_command(
                4,
                BrowserCommand::CloseTab(BrowserTarget {
                    workspace_id: "ws-close".into(),
                    tab_id: "tab-1".into(),
                    generation: 2,
                }),
                window,
                cx,
            );
            assert_eq!(host.live_tab_count(), 0);
            assert_eq!(surface_log.borrow().closed, 1);
        });
    });

    let events = emitter_state.borrow().events.clone();
    let stale_reply = events
        .iter()
        .find(|e| e["type"] == "browserResponse" && e["requestId"] == 3)
        .expect("stale close response");
    assert_eq!(stale_reply["ok"], false);
    assert_eq!(stale_reply["code"], "staleGeneration");

    let ok_reply = events
        .iter()
        .find(|e| e["type"] == "browserResponse" && e["requestId"] == 4)
        .expect("current close response");
    assert_eq!(ok_reply["ok"], true);
}

/// Kind 1/2 regression: in-page navigation or redirect cancels any armed element picker and replaces
/// a previous page's title even when the destination page has no `<title>` tag.
#[gpui::test]
fn in_page_navigation_cancels_armed_picker_and_resets_stale_title(cx: &mut TestAppContext) {
    let surface_log = Rc::new(RefCell::new(FakeSurfaceLog::default()));
    let emitter_state = Rc::new(RefCell::new(FakeEmitterState::default()));

    let (_, win_cx) = cx.add_window_view(|_, _| EmptyView);
    let host = win_cx.update(|window, cx| {
        cx.new(|cx| {
            BrowserHost::with_parts(
                Box::new(FakeFactory(surface_log.clone())),
                Box::new(FakeEmitter(emitter_state.clone())),
                Duration::from_millis(200),
                Duration::from_millis(200),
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
                    workspace_id: "ws-nav".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                    url: "https://old.example/page".into(),
                    bounds: None,
                    viewport: None,
                    profile_id: None,
                }),
                window,
                cx,
            );
            host.handle_surface_event(
                BrowserSurfaceEvent::TitleChanged {
                    workspace_id: "ws-nav".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                    title: "Old Page Title".into(),
                },
                cx,
            );
            host.handle_command(
                2,
                BrowserCommand::ArmElementPicker(BrowserPickerInput {
                    workspace_id: "ws-nav".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                    mode: BrowserPickerMode::Annotation,
                }),
                window,
                cx,
            );
            assert!(host.has_active_picker("ws-nav", "tab-1"));

            // In-page link navigation starts -> cancels armed picker and clears stale title immediately.
            host.handle_surface_event(
                BrowserSurfaceEvent::PageLoad {
                    workspace_id: "ws-nav".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                    phase: BrowserLoadPhase::Started,
                    url: "https://untitled.example/next".into(),
                },
                cx,
            );
            assert!(!host.has_active_picker("ws-nav", "tab-1"));

            // Destination finishes without a `<title>` -> navigation event reports new host, not "Old Page Title".
            host.handle_surface_event(
                BrowserSurfaceEvent::PageLoad {
                    workspace_id: "ws-nav".into(),
                    tab_id: "tab-1".into(),
                    generation: 1,
                    phase: BrowserLoadPhase::Finished,
                    url: "https://untitled.example/next".into(),
                },
                cx,
            );
        });
    });

    let events = emitter_state.borrow().events.clone();
    let last_nav = events
        .iter()
        .rev()
        .find(|e| e["type"] == "browserNavigation")
        .expect("navigation event emitted on finish");
    assert_eq!(last_nav["event"]["url"], "https://untitled.example/next");
    assert_eq!(last_nav["event"]["title"], "untitled.example");
}
