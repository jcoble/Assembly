//! Regression tests for Linux X11 `LinuxShapeState` re-entrant `Slot` IPC locking and cutout geometry.

use std::sync::{Arc, Mutex};

use super::{LinuxShapeState, XRectangle, build_shape_rects};
use crate::core::native_views::passthrough_surface::{HoleGeometry, LogicalRect};

fn rect_contains_point(rects: &[XRectangle], x: i32, y: i32) -> bool {
    rects.iter().any(|r| {
        let rx = i32::from(r.x);
        let ry = i32::from(r.y);
        let rw = i32::from(r.width);
        let rh = i32::from(r.height);
        x >= rx && x < rx + rw && y >= ry && y < ry + rh
    })
}

/// Kind 1 / Kind 2 regression test: `LinuxShapeState::apply_with` must drop its `geometry` lock BEFORE pumping
/// GTK events so a back-to-back `Slot` IPC callback that locks `ipc_geometry` re-entrantly cannot deadlock.
#[test]
fn apply_releases_geometry_lock_before_pumping_reentrant_slot_ipc() {
    let geometry = Arc::new(Mutex::new(HoleGeometry {
        hole: Some(LogicalRect {
            x: 240.0,
            y: 44.0,
            width: 500.0,
            height: 800.0,
        }),
        files_hole: None,
        browser_hole: Some(LogicalRect {
            x: 750.0,
            y: 88.0,
            width: 600.0,
            height: 756.0,
        }),
        occluders: Vec::new(),
        drag_rects: Vec::new(),
    }));
    let state = LinuxShapeState::new(geometry.clone());
    state.set_size(Some((1710, 990)));

    let mut applied_count = 0usize;
    let mut reentrant_writes = 0usize;
    let ipc_geometry = geometry.clone();

    state.apply_with(
        |rects| {
            // Even while applying X11 rectangles, the shared mutex must already be released.
            assert!(
                ipc_geometry.try_lock().is_ok(),
                "geometry mutex must not be held across X11 shape application"
            );
            applied_count = rects.len();
        },
        || {
            // Simulate a back-to-back `Slot` IPC message firing synchronously inside `gtk::main_iteration_do`.
            let mut guard = ipc_geometry
                .try_lock()
                .expect("geometry mutex must be released before pump_events to avoid X11 deadlock");
            guard.hole = Some(LogicalRect {
                x: 260.0,
                y: 44.0,
                width: 480.0,
                height: 800.0,
            });
            guard.occluders.push(LogicalRect {
                x: 760.0,
                y: 90.0,
                width: 240.0,
                height: 200.0,
            });
            reentrant_writes += 1;
        },
    );

    assert!(applied_count > 0);
    assert_eq!(reentrant_writes, 1);
    let updated = geometry.lock().unwrap();
    assert_eq!(updated.hole.unwrap().x, 260.0);
    assert_eq!(updated.occluders.len(), 1);
}

/// Kind 1 geometry test: XShape cutout punches both the Chat slot and embedded browser viewport while keeping
/// floating SvelteKit occluders (menus, popovers, drag shields) solid on top of both.
#[test]
fn shape_rects_cut_chat_and_browser_holes_while_preserving_occluders() {
    let geometry = HoleGeometry {
        hole: Some(LogicalRect {
            x: 240.0,
            y: 44.0,
            width: 500.0,
            height: 800.0,
        }),
        files_hole: None,
        browser_hole: Some(LogicalRect {
            x: 760.0,
            y: 88.0,
            width: 600.0,
            height: 756.0,
        }),
        occluders: vec![LogicalRect {
            x: 1100.0,
            y: 100.0,
            width: 220.0,
            height: 180.0,
        }],
        drag_rects: Vec::new(),
    };

    let rects = build_shape_rects(1710, 990, &geometry);

    // Sidebar and browser toolbar stay solid in the shell WebView.
    assert!(rect_contains_point(&rects, 100, 300));
    assert!(rect_contains_point(&rects, 900, 60));
    // Unoccluded Chat hole and unoccluded browser viewport hole are cut out.
    assert!(!rect_contains_point(&rects, 400, 300));
    assert!(!rect_contains_point(&rects, 900, 300));
    // Floating SvelteKit popover menu over the browser viewport is unioned back on top.
    assert!(rect_contains_point(&rects, 1200, 180));
}

/// Kind 1 geometry test: XShape cutout punches Chat, Files, and Browser holes simultaneously while floating
/// SvelteKit occluders stay solid on top of `#native-files-slot`.
#[test]
fn shape_rects_cut_multi_hole_including_files_hole_while_preserving_occluders() {
    let geometry = HoleGeometry {
        hole: Some(LogicalRect {
            x: 240.0,
            y: 44.0,
            width: 500.0,
            height: 800.0,
        }),
        files_hole: Some(LogicalRect {
            x: 1400.0,
            y: 88.0,
            width: 280.0,
            height: 756.0,
        }),
        browser_hole: Some(LogicalRect {
            x: 760.0,
            y: 88.0,
            width: 600.0,
            height: 756.0,
        }),
        occluders: vec![LogicalRect {
            x: 1450.0,
            y: 200.0,
            width: 190.0,
            height: 220.0,
        }],
        drag_rects: Vec::new(),
    };

    let rects = build_shape_rects(1710, 990, &geometry);

    assert!(rect_contains_point(&rects, 1500, 60));
    assert!(!rect_contains_point(&rects, 400, 300));
    assert!(!rect_contains_point(&rects, 900, 300));
    assert!(!rect_contains_point(&rects, 1420, 120));
    assert!(rect_contains_point(&rects, 1520, 300));
}

/// Kind 2 regression test: parent GPUI X11 window ID extraction and lock-free `LinuxShapeState` storage
/// preserve valid XCB/Xlib handles while rejecting zero/non-X11 handles so `focus_parent_window` targets
/// GPUI's top-level X11 window rather than WebKitGTK's child container.
#[test]
fn linux_shape_state_stores_parent_x11_window_id_from_xcb_and_xlib_handles() {
    use std::num::NonZeroU32;

    use raw_window_handle::{RawWindowHandle, XcbWindowHandle, XlibWindowHandle};

    use super::raw_handle_x11_id;

    let xcb = RawWindowHandle::Xcb(XcbWindowHandle::new(NonZeroU32::new(0x0040_0007).unwrap()));
    assert_eq!(raw_handle_x11_id(xcb), Some(0x0040_0007));

    let xlib_valid = RawWindowHandle::Xlib(XlibWindowHandle::new(0x0080_0012));
    assert_eq!(raw_handle_x11_id(xlib_valid), Some(0x0080_0012));

    let xlib_zero = RawWindowHandle::Xlib(XlibWindowHandle::new(0));
    assert_eq!(raw_handle_x11_id(xlib_zero), None);

    let state = LinuxShapeState::new(Arc::new(Mutex::new(HoleGeometry::default())));
    assert_eq!(state.parent_xid(), None);
    state.set_parent_xid(raw_handle_x11_id(xcb));
    assert_eq!(state.parent_xid(), Some(0x0040_0007));
    state.set_parent_xid(None);
    assert_eq!(state.parent_xid(), None);
}

/// Kind 2 regression test: stripping and restoring WebKitGTK's X11 + GDK key-event masks removes only
/// `KeyPressMask | KeyReleaseMask`, leaves pointer/button masks intact so clicking back into WebKitGTK
/// triggers `FocusWeb`, and preserves original saved bits across idempotent repeated disables.
#[test]
fn shell_key_mask_strip_and_restore_preserves_pointer_masks_and_handles_repeated_disable() {
    use std::ffi::c_long;

    use crate::core::native_views::linux_focus::{
        GDK_KEY_EVENT_MASK, ShellKeyMaskState, X11_KEY_EVENT_MASK, restore_gdk_key_mask,
        restore_x11_key_mask, strip_gdk_key_mask, strip_x11_key_mask,
    };

    const BUTTON_PRESS_MASK: c_long = 1 << 2;
    const POINTER_MOTION_MASK: c_long = 1 << 6;
    const STRUCTURE_NOTIFY_MASK: c_long = 1 << 17;
    const ORIGINAL_X11: c_long =
        X11_KEY_EVENT_MASK | BUTTON_PRESS_MASK | POINTER_MOTION_MASK | STRUCTURE_NOTIFY_MASK;

    let (stripped, cleared) = strip_x11_key_mask(ORIGINAL_X11);
    assert_eq!(cleared, X11_KEY_EVENT_MASK);
    assert_eq!(stripped & X11_KEY_EVENT_MASK, 0);
    assert_eq!(
        stripped,
        BUTTON_PRESS_MASK | POINTER_MOTION_MASK | STRUCTURE_NOTIFY_MASK
    );

    // Second strip while already disabled reports zero newly cleared bits; tracker OR-merges so
    // saved bits are never overwritten by 0.
    let mut tracker = ShellKeyMaskState::default();
    tracker.record_x11(0xa00002, cleared);
    let (stripped_again, cleared_again) = strip_x11_key_mask(stripped);
    assert_eq!(cleared_again, 0);
    assert_eq!(stripped_again, stripped);
    tracker.record_x11(0xa00002, cleared_again);

    // Track a child window discovered on a second disable pass plus a do_not_propagate bit.
    tracker.record_x11(0xa00009, 1 << 0);
    tracker.record_dont_propagate(0xa00002, X11_KEY_EVENT_MASK);

    let drained_x11 = tracker.drain_x11();
    assert_eq!(drained_x11.len(), 2);
    let saved_root = drained_x11
        .iter()
        .find(|(xid, _)| *xid == 0xa00002)
        .map(|(_, bits)| *bits);
    assert_eq!(saved_root, Some(X11_KEY_EVENT_MASK));
    assert_eq!(
        restore_x11_key_mask(stripped, saved_root.unwrap()),
        ORIGINAL_X11
    );
    assert!(tracker.drain_x11().is_empty());
    assert_eq!(
        tracker.drain_dont_propagate(),
        vec![(0xa00002, X11_KEY_EVENT_MASK)]
    );

    // GDK EventMask strip & restore preserves pointer/button bits while clearing & restoring key bits.
    let gdk_original = GDK_KEY_EVENT_MASK
        .union(gdk::EventMask::BUTTON_PRESS_MASK)
        .union(gdk::EventMask::POINTER_MOTION_MASK);
    let (gdk_stripped, gdk_cleared) = strip_gdk_key_mask(gdk_original);
    assert_eq!(gdk_cleared, GDK_KEY_EVENT_MASK);
    assert!(!gdk_stripped.intersects(GDK_KEY_EVENT_MASK));
    assert!(gdk_stripped.contains(gdk::EventMask::BUTTON_PRESS_MASK));
    assert!(gdk_stripped.contains(gdk::EventMask::POINTER_MOTION_MASK));
    assert_eq!(
        restore_gdk_key_mask(gdk_stripped, gdk_cleared),
        gdk_original
    );
}
