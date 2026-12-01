//! Kind 1 unit tests for `HybridFilesPane`: atomic batched restore, stale generation dropping on rapid session
//! switches, empty-folder expand/collapse, descendant load cancellation on collapse, bounded LRU cache eviction,
//! and workspace snapshot merging compatible with legacy `TreeSnapshot`.

use std::collections::HashMap;

use gpui::TestAppContext;
use gpui_kit::{AppContext as _, EmptyView};
use serde_json::json;

use super::cache::{CachedWorkspace, FilesTreeCache, MAX_TOTAL_ENTRIES, MAX_WORKSPACES};
use super::pane::{FilesTarget, HybridFilesPane};
use super::persistence::{FilesTreePrefs, merge_workspace_snapshot, parse_workspace_tree};
use super::rpc::{is_missing_list_batch_error, should_invalidate_source};
use crate::core::socket::call_failure::CallFailure;
use crate::core::socket::error_code::ErrorCode;
use crate::core::state::folder_touched::FolderTouched;
use crate::core::state::selected_session::SelectedSession;
use crate::core::state::workspace_panes::WorkspaceKey;
use crate::features::files::entry::{FileEntry, FileListing};
use crate::features::files::file_tree::{FileTree, HybridRow};
use crate::features::files::tree_codec::TreeSnapshot;

fn entry(path: &str, is_directory: bool) -> FileEntry {
    FileEntry {
        path: path.to_string(),
        name: path.rsplit('/').next().unwrap_or(path).to_string(),
        is_directory,
        excluded: false,
    }
}

fn listing(entries: Vec<FileEntry>) -> FileListing {
    FileListing {
        entries,
        truncated: false,
        next_cursor: None,
    }
}

fn shape(tree: &FileTree) -> Vec<String> {
    tree.hybrid_rows()
        .iter()
        .map(|row| match row {
            HybridRow::Entry { entry, depth, open } => format!(
                "{}{}{}",
                "  ".repeat(*depth),
                entry.name,
                match (entry.is_directory, open) {
                    (true, true) => "/ v",
                    (true, false) => "/",
                    _ => "",
                }
            ),
            HybridRow::Empty { depth } => format!("{}(empty)", "  ".repeat(*depth)),
            HybridRow::Loading { depth } => format!("{}...", "  ".repeat(*depth)),
            HybridRow::Failed { depth, message } => format!("{}! {message}", "  ".repeat(*depth)),
            HybridRow::Truncated { depth, .. } => format!("{}+", "  ".repeat(*depth)),
        })
        .collect()
}

#[test]
fn atomic_batched_restore_applies_all_expanded_folders_together_and_prunes_missing() {
    let mut tree = FileTree::default();
    let mut dirs = HashMap::new();
    dirs.insert(
        "".to_string(),
        listing(vec![entry("src", true), entry("README.md", false)]),
    );
    dirs.insert(
        "src".to_string(),
        listing(vec![entry("src/nested", true), entry("src/main.rs", false)]),
    );
    dirs.insert(
        "src/nested".to_string(),
        listing(vec![entry("src/nested/leaf.rs", false)]),
    );

    tree.restore_atomic(
        dirs,
        vec![
            "src".to_string(),
            "src/nested".to_string(),
            "deleted-folder".to_string(),
        ],
    );

    assert_eq!(
        shape(&tree),
        vec![
            "src/ v",
            "  nested/ v",
            "    leaf.rs",
            "  main.rs",
            "README.md",
        ]
    );
    assert_eq!(tree.expanded_paths(), vec!["src", "src/nested"]);
}

#[test]
fn empty_directory_stays_expandable_and_collapsible_with_empty_child_row() {
    let mut tree = FileTree::default();
    tree.start();
    tree.loaded(
        "",
        Ok(listing(vec![entry("empty", true), entry("a.txt", false)])),
    );

    assert_eq!(tree.toggle("empty"), Some("empty".to_string()));
    assert_eq!(shape(&tree), vec!["empty/ v", "  ...", "a.txt"]);

    tree.loaded("empty", Ok(listing(vec![])));
    assert_eq!(shape(&tree), vec!["empty/ v", "  (empty)", "a.txt"]);
    assert_eq!(tree.entry_state("empty"), Some((true, true)));

    // Collapsing removes the empty child row and leaves the folder cleanly re-expandable.
    assert_eq!(tree.toggle("empty"), None);
    assert_eq!(shape(&tree), vec!["empty/", "a.txt"]);
    assert_eq!(tree.toggle("empty"), Some("empty".to_string()));
}

#[gpui::test]
fn stale_generation_reply_is_dropped_on_rapid_session_switch_and_collapse_cancels_descendants(
    cx: &mut TestAppContext,
) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        let _ = FolderTouched::global(cx);
    });
    let (_, cx) = cx.add_window_view(|window, cx| {
        let content = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(content, window, cx)
    });

    let pane = cx.update(|window, cx| cx.new(|cx| HybridFilesPane::new(window, cx)));
    cx.update(|window, cx| {
        pane.update(cx, |pane, cx| {
            pane.set_visible(true, cx);
            pane.set_target(
                FilesTarget {
                    session_id: Some("sess-a".into()),
                    machine: Some("local".into()),
                    checkout_root: Some("/repo-a".into()),
                    folder_view_id: None,
                    read_only_reason: None,
                },
                window,
                cx,
            );
            let stale_gen = pane.generation;
            assert!(pane.accepts_reply(stale_gen));

            // Rapidly switch to sess-b before sess-a's async replies return.
            pane.set_target(
                FilesTarget {
                    session_id: Some("sess-b".into()),
                    machine: Some("local".into()),
                    checkout_root: Some("/repo-b".into()),
                    folder_view_id: None,
                    read_only_reason: None,
                },
                window,
                cx,
            );
            assert!(
                !pane.accepts_reply(stale_gen),
                "stale async reply from sess-a must be dropped after switching to sess-b"
            );
            assert!(pane.accepts_reply(pane.generation));

            // Verify collapsing a folder drops loaded descendants and cancels in-flight descendant load tasks.
            let mut dirs = HashMap::new();
            dirs.insert(
                "".into(),
                listing(vec![entry("src", true), entry("other", true)]),
            );
            dirs.insert("src".into(), listing(vec![entry("src/sub", true)]));
            dirs.insert(
                "src/sub".into(),
                listing(vec![entry("src/sub/a.rs", false)]),
            );
            pane.tree
                .restore_atomic(dirs, vec!["src".into(), "src/sub".into()]);

            pane.loads
                .insert("src".into(), cx.spawn(async move |_, _| {}));
            pane.loads
                .insert("src/sub".into(), cx.spawn(async move |_, _| {}));
            pane.loads
                .insert("other".into(), cx.spawn(async move |_, _| {}));

            assert_eq!(pane.tree.toggle("src"), None);
            pane.cancel_descendant_loads("src");

            assert!(!pane.loads.contains_key("src"));
            assert!(!pane.loads.contains_key("src/sub"));
            assert!(
                pane.loads.contains_key("other"),
                "unrelated folder loads must remain untouched"
            );
            assert!(pane.tree.expanded_paths().is_empty());

            // Hiding the pane rejects any in-flight generation immediately.
            let active_gen = pane.generation;
            pane.set_visible(false, cx);
            assert!(!pane.accepts_reply(active_gen));
            assert!(pane.loads.is_empty());
        });
    });
}

#[test]
fn lru_cache_evicts_past_max_workspaces_and_max_total_entries() {
    let mut cache = FilesTreeCache::default();
    let make_ws = |count: usize| {
        let entries = (0..count)
            .map(|i| entry(&format!("f{i}.txt"), false))
            .collect();
        let mut map = HashMap::new();
        map.insert(String::new(), listing(entries));
        CachedWorkspace::new(map, vec![], None, 0.0, true, false)
    };

    // Exceed MAX_WORKSPACES (6) with small workspaces -> oldest evicted in LRU order.
    for i in 0..(MAX_WORKSPACES + 2) {
        cache.put(format!("ws-{i}"), make_ws(10));
    }
    assert_eq!(cache.len(), MAX_WORKSPACES);
    assert_eq!(
        cache.keys(),
        vec!["ws-2", "ws-3", "ws-4", "ws-5", "ws-6", "ws-7"]
    );

    // Touch ws-2 so it becomes MRU, then insert ws-8 -> ws-3 is evicted instead of ws-2.
    assert!(cache.get("ws-2").is_some());
    cache.put("ws-8".into(), make_ws(10));
    assert!(cache.get("ws-3").is_none());
    assert!(cache.get("ws-2").is_some());

    // Exceed MAX_TOTAL_ENTRIES (2,000) across 3 large workspaces -> oldest evicted to stay <= 2,000.
    let mut bounded = FilesTreeCache::default();
    bounded.put("big-1".into(), make_ws(900));
    bounded.put("big-2".into(), make_ws(900));
    assert_eq!(bounded.total_entries(), 1_800);
    bounded.put("big-3".into(), make_ws(900));
    assert!(bounded.total_entries() <= MAX_TOTAL_ENTRIES);
    assert_eq!(bounded.keys(), vec!["big-2", "big-3"]);

    // Single workspace larger than MAX_TOTAL_ENTRIES is skipped so total_entries never breaches cap.
    bounded.put("huge".into(), make_ws(MAX_TOTAL_ENTRIES + 50));
    assert!(bounded.total_entries() <= MAX_TOTAL_ENTRIES);
    assert!(bounded.get("huge").is_none());
}

#[test]
fn workspace_merge_preserves_other_fields_and_keeps_tree_compatible_with_tree_snapshot() {
    let existing = json!({
        "version": 1,
        "files": [{ "path": "src/lib.rs", "pinned": true }],
        "activePath": "src/lib.rs",
        "chat": { "offset": 42, "following": true }
    });
    let tree = TreeSnapshot {
        expanded_paths: vec!["src".into(), "../bad".into(), "src".into()],
        selected_path: Some("src/lib.rs".into()),
        scroll: -120.5,
    };
    let prefs = FilesTreePrefs {
        include_excluded: false,
        descending: true,
    };

    let merged = merge_workspace_snapshot(Some(existing), &tree, prefs);
    assert_eq!(merged["activePath"], "src/lib.rs");
    assert_eq!(merged["chat"]["offset"], 42);

    // `tree` strictly deserializes as legacy `TreeSnapshot` (which has `#[serde(deny_unknown_fields)]`).
    let parsed_legacy: TreeSnapshot =
        serde_json::from_value(merged["tree"].clone()).expect("tree matches legacy TreeSnapshot");
    assert_eq!(parsed_legacy.expanded_paths, vec!["src"]);
    assert_eq!(parsed_legacy.selected_path.as_deref(), Some("src/lib.rs"));
    assert_eq!(parsed_legacy.scroll, -120.5);

    let (parsed_tree, parsed_prefs) = parse_workspace_tree(Some(&merged));
    assert_eq!(parsed_tree.expanded_paths, vec!["src"]);
    assert_eq!(parsed_prefs, Some(prefs));
}

#[test]
fn hybrid_files_toolbar_icons_are_bundled_in_app_assets() {
    use crate::core::assets::AppAssets;
    use gpui_kit::AssetSource as _;
    use gpui_kit::assets::IconName;

    for icon in [
        IconName::FilePlus,
        IconName::ArrowDownAZ,
        IconName::ArrowUpZA,
    ] {
        let path = icon.path();
        let svg = AppAssets.load(&path).expect("loads").expect("bundled");
        assert!(svg.starts_with(b"<svg"), "{path} must load as an SVG");
    }
}

/// Kind 2 regression test: fallback to single-dir `files/list` triggers ONLY when an older backend rejects
/// `files/listBatch` with `ErrorCode::NotFound` naming `listBatch`, never on normal folder/source failures.
#[test]
fn older_remote_missing_list_batch_triggers_fallback_only_for_not_found_list_batch() {
    assert!(is_missing_list_batch_error(&CallFailure {
        code: ErrorCode::NotFound,
        message: "there's no call files/listBatch".into(),
    }));
    assert!(!is_missing_list_batch_error(&CallFailure {
        code: ErrorCode::Failed,
        message: "there's no call files/listBatch".into(),
    }));
    assert!(!is_missing_list_batch_error(&CallFailure {
        code: ErrorCode::NotFound,
        message: "that folder isn't there".into(),
    }));
}

/// Kind 2 regression test: stale remote source/reconnect refusals clear cached `source`/`owner` so Retry
/// resolves a fresh `ExpectedRowSource`, while normal filesystem errors leave the valid source cached.
#[test]
fn source_invalidation_detects_reconnect_and_stale_source_errors() {
    for failure in [
        CallFailure {
            code: ErrorCode::Refused {
                code: "source_changed".into(),
            },
            message: "The file source changed.".into(),
        },
        CallFailure {
            code: ErrorCode::ConnectionLost,
            message: "connection lost".into(),
        },
        CallFailure {
            code: ErrorCode::Unreachable {
                machine: "workbox-test".into(),
            },
            message: "machine unreachable".into(),
        },
        CallFailure {
            code: ErrorCode::Failed,
            message: "The file connection closed (files_scope_changed)".into(),
        },
        CallFailure {
            code: ErrorCode::Failed,
            message: "the owning machine is disconnected".into(),
        },
    ] {
        assert!(
            should_invalidate_source(&failure),
            "expected source invalidation for {failure:?}"
        );
    }

    assert!(!should_invalidate_source(&CallFailure {
        code: ErrorCode::Failed,
        message: "that folder isn't there".into(),
    }));
}

/// Kind 2 regression test: scrolling > 1px arms `needs_scroll_flush` even without `save_dirty`, and
/// outgoing session `flush_tasks` survive rapid session switches until completion or `shutdown`.
#[gpui::test]
fn scroll_only_change_arms_flush_and_outgoing_flushes_survive_session_switch(
    cx: &mut TestAppContext,
) {
    cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        let _ = FolderTouched::global(cx);
    });
    let (_, cx) = cx.add_window_view(|window, cx| {
        let content = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(content, window, cx)
    });

    let pane = cx.update(|window, cx| cx.new(|cx| HybridFilesPane::new(window, cx)));
    cx.update(|window, cx| {
        pane.update(cx, |pane, cx| {
            pane.set_visible(true, cx);
            pane.set_target(
                FilesTarget {
                    session_id: Some("sess-a".into()),
                    machine: Some("local".into()),
                    checkout_root: Some("/repo-a".into()),
                    folder_view_id: None,
                    read_only_reason: None,
                },
                window,
                cx,
            );
            let mut dirs = HashMap::new();
            dirs.insert("".into(), listing(vec![entry("a.rs", false)]));
            pane.tree.restore_atomic(dirs, Vec::<String>::new());
            pane.last_saved_scroll_y = 0.0;
            pane.set_scroll_y(0.0);
            assert!(!pane.needs_scroll_flush());

            // Scrolling > 1px without setting `save_dirty` must arm scroll-only persistence on switch/hide.
            pane.set_scroll_y(-48.0);
            assert!(!pane.save_dirty);
            assert!(pane.needs_scroll_flush());

            // Simulate an in-flight outgoing flush for sess-a; switching to sess-b must NOT drop it.
            let key_a = WorkspaceKey {
                machine: "local".into(),
                session_id: "sess-a".into(),
                checkout_root: "/repo-a".into(),
            };
            pane.flush_tasks
                .insert(key_a.clone(), cx.spawn(async move |_, _| {}));
            pane.set_target(
                FilesTarget {
                    session_id: Some("sess-b".into()),
                    machine: Some("local".into()),
                    checkout_root: Some("/repo-b".into()),
                    folder_view_id: None,
                    read_only_reason: None,
                },
                window,
                cx,
            );
            assert!(
                pane.flush_tasks.contains_key(&key_a),
                "switching to sess-b must not cancel sess-a's outgoing save flush"
            );

            // Shutting down the pane cancels and clears all outgoing flush tasks cleanly.
            pane.shutdown(cx);
            assert!(pane.flush_tasks.is_empty());
        });
    });
}

/// Kind 2 regression test: mirrored remote sessions whose local `session_info.checkout_root` is `NULL`
/// fall back to `FileOwnership.checkout_root` for `effective_checkout_root()` and `effective_workspace_key()`,
/// and retain that resolved `owner` across warm LRU session switches.
#[gpui::test]
fn mirrored_remote_session_uses_owner_checkout_root_and_preserves_owner_across_warm_switch(
    cx: &mut TestAppContext,
) {
    use crate::features::files::entry::FileOwnership;

    cx.update(|cx| {
        gpui_kit::init(cx);
        SelectedSession::init(cx);
        let _ = FolderTouched::global(cx);
    });
    let (_, cx) = cx.add_window_view(|window, cx| {
        let content = cx.new(|_| EmptyView);
        gpui_kit::base::Root::new(content, window, cx)
    });

    let pane = cx.update(|window, cx| cx.new(|cx| HybridFilesPane::new(window, cx)));
    cx.update(|window, cx| {
        pane.update(cx, |pane, cx| {
            let remote_target = FilesTarget {
                session_id: Some("rem-verify-01".into()),
                machine: Some("workbox-test".into()),
                checkout_root: None,
                folder_view_id: None,
                read_only_reason: None,
            };
            pane.set_visible(true, cx);
            pane.set_target(remote_target.clone(), window, cx);
            assert_eq!(pane.effective_checkout_root(), None);
            assert_eq!(pane.effective_workspace_key(), None);

            // Simulate `files/owner` completing during cold load for the mirrored remote session.
            let mut dirs = HashMap::new();
            dirs.insert("".into(), listing(vec![entry("README.md", false)]));
            pane.owner = Some(FileOwnership {
                machine: "workbox-test-engine".into(),
                checkout_root: "/tmp/remote-repo".into(),
                remote_session_id: "rem-verify-01".into(),
                file: None,
            });
            pane.tree.restore_atomic(dirs, Vec::<String>::new());

            assert_eq!(pane.effective_checkout_root(), Some("/tmp/remote-repo"));
            assert_eq!(
                pane.effective_workspace_key(),
                Some(WorkspaceKey {
                    machine: "workbox-test".into(),
                    session_id: "rem-verify-01".into(),
                    checkout_root: "/tmp/remote-repo".into(),
                })
            );

            // Switch away to a local session, then switch back (warm cache hit): `owner` must be restored
            // immediately on frame 1 so `openFile` and `workspaces/save` keep `/tmp/remote-repo`.
            pane.set_target(
                FilesTarget {
                    session_id: Some("local-01".into()),
                    machine: Some("local".into()),
                    checkout_root: Some("/local-repo".into()),
                    folder_view_id: None,
                    read_only_reason: None,
                },
                window,
                cx,
            );
            assert_eq!(pane.effective_checkout_root(), Some("/local-repo"));

            pane.set_target(remote_target, window, cx);
            assert_eq!(pane.effective_checkout_root(), Some("/tmp/remote-repo"));
            assert_eq!(
                pane.effective_workspace_key(),
                Some(WorkspaceKey {
                    machine: "workbox-test".into(),
                    session_id: "rem-verify-01".into(),
                    checkout_root: "/tmp/remote-repo".into(),
                })
            );

            // Folder views never persist workspace snapshots even when `owner` is present.
            pane.set_target(
                FilesTarget {
                    session_id: None,
                    machine: Some("workbox-test".into()),
                    checkout_root: Some("/tmp/remote-repo".into()),
                    folder_view_id: Some("view:7031:2f746d70".into()),
                    read_only_reason: None,
                },
                window,
                cx,
            );
            assert_eq!(pane.effective_workspace_key(), None);
        });
    });
}
