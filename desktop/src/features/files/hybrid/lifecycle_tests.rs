//! Kind 2 regression tests for `HybridFilesPane` lifecycle, lease transfer, search isolation,
//! truncated-parent expansion restoration, and socket disconnect recovery.

use std::collections::HashMap;

use gpui::TestAppContext;
use gpui_kit::{AppContext as _, EmptyView};

use super::pane::{FilesTarget, HybridFilesPane};
use crate::core::socket::connection_state::ConnectionState;
use crate::core::socket::row_source::ExpectedRowSource;
use crate::core::state::folder_touched::FolderTouched;
use crate::core::state::selected_session::SelectedSession;
use crate::features::files::entry::{FileEntry, FileListing, FileOwnership};
use crate::features::files::file_tree::FileTree;

fn entry(path: &str, is_directory: bool) -> FileEntry {
    FileEntry {
        path: path.to_string(),
        name: path.rsplit('/').next().unwrap_or(path).to_string(),
        is_directory,
        excluded: false,
    }
}

fn listing(entries: Vec<FileEntry>, truncated: bool) -> FileListing {
    FileListing {
        entries,
        truncated,
        next_cursor: None,
    }
}

fn with_pane(
    cx: &mut TestAppContext,
    body: impl FnOnce(
        &mut HybridFilesPane,
        &mut gpui_kit::Window,
        &mut gpui_kit::Context<HybridFilesPane>,
    ),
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
        pane.update(cx, |pane, cx| body(pane, window, cx));
    });
}

/// Kind 2 regression test (Codex #2): tree refreshes (`refresh_keeping_state`, `toggle_sort`, `stop_loading`)
/// bump `generation` for tree loads without bumping `target_generation`, so in-flight searches never strand
/// `"Searching…"`, whereas switching targets or hiding bumps `target_generation` and drops stale searches.
#[gpui::test]
fn tree_refresh_and_stop_do_not_strand_active_search(cx: &mut TestAppContext) {
    with_pane(cx, |pane, window, cx| {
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
        dirs.insert("".into(), listing(vec![entry("src", true)], false));
        pane.tree.restore_atomic(dirs, Vec::<String>::new());

        let initial_tree_gen = pane.generation;
        let initial_target_gen = pane.target_generation;
        let search_gen = pane.search.generation;
        assert!(pane.accepts_search_reply(initial_target_gen, search_gen));

        // Tree refreshes (Refresh, Sort, FolderTouched) and Stop bump `generation`, NOT `target_generation`.
        pane.refresh_keeping_state(cx);
        assert_ne!(pane.generation, initial_tree_gen);
        assert_eq!(pane.target_generation, initial_target_gen);
        assert!(pane.accepts_search_reply(initial_target_gen, search_gen));

        let after_refresh_tree_gen = pane.generation;
        pane.stop_loading(cx);
        assert_ne!(pane.generation, after_refresh_tree_gen);
        assert_eq!(pane.target_generation, initial_target_gen);
        assert!(pane.accepts_search_reply(initial_target_gen, search_gen));

        // Switching targets DOES bump `target_generation` so stale search replies from sess-a are dropped.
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
        assert_ne!(pane.target_generation, initial_target_gen);
        assert!(!pane.accepts_search_reply(initial_target_gen, search_gen));

        // Hiding the pane also bumps `target_generation` and rejects in-flight search replies.
        let sess_b_target_gen = pane.target_generation;
        let sess_b_search_gen = pane.search.generation;
        pane.set_visible(false, cx);
        assert_ne!(pane.target_generation, sess_b_target_gen);
        assert!(!pane.accepts_search_reply(sess_b_target_gen, sess_b_search_gen));
    });
}

/// Kind 2 regression test (Codex #3): when a parent directory is `truncated: true` (>500 entries) and omits
/// a saved expanded subfolder from page 1, `restore_atomic` and `merge_listings` preserve that subfolder's
/// expansion because `files/listBatch` returned its listing in `loaded`, while still pruning genuinely missing
/// folders and folders absent from non-truncated parents.
#[test]
fn truncated_parent_preserves_loaded_expanded_subfolder_across_restore_and_merge() {
    let mut tree = FileTree::default();
    let mut dirs = HashMap::new();
    // Root has >500 entries (truncated); page 1 only contains `a-first`, NOT `z-past-500`.
    dirs.insert("".to_string(), listing(vec![entry("a-first", true)], true));
    // `files/listBatch` still returned listings for `z-past-500` and its nested subfolder.
    dirs.insert(
        "z-past-500".to_string(),
        listing(vec![entry("z-past-500/nested", true)], false),
    );
    dirs.insert(
        "z-past-500/nested".to_string(),
        listing(vec![entry("z-past-500/nested/file.rs", false)], false),
    );

    tree.restore_atomic(
        dirs,
        vec![
            "z-past-500".to_string(),
            "z-past-500/nested".to_string(),
            "z-deleted".to_string(),
        ],
    );
    assert_eq!(
        tree.expanded_paths(),
        vec!["z-past-500", "z-past-500/nested"],
        "expanded folders confirmed in batch listings must survive a truncated parent page"
    );

    // Background revalidation with root still truncated must keep both expanded folders intact.
    let mut refresh = HashMap::new();
    refresh.insert("".to_string(), listing(vec![entry("a-first", true)], true));
    refresh.insert(
        "z-past-500".to_string(),
        listing(vec![entry("z-past-500/nested", true)], false),
    );
    tree.merge_listings(refresh, &[]);
    assert_eq!(
        tree.expanded_paths(),
        vec!["z-past-500", "z-past-500/nested"]
    );

    // Once backend reports `z-past-500` in `missing`, both it and its descendant are pruned.
    tree.merge_listings(HashMap::new(), &["z-past-500".to_string()]);
    assert!(tree.expanded_paths().is_empty());

    // Conversely, a non-truncated parent (`truncated: false`) still prunes folders absent from its entries.
    let mut non_trunc = HashMap::new();
    non_trunc.insert("".to_string(), listing(vec![entry("a-first", true)], false));
    non_trunc.insert("ghost".to_string(), listing(vec![], false));
    tree.restore_atomic(non_trunc, vec!["ghost".to_string()]);
    assert!(tree.expanded_paths().is_empty());
}

/// Kind 2 regression test (Codex #4): socket disconnect clears dead connection-owned `lease`, `source`,
/// `owner`, and `search.next_search_id` without waiting for a failed RPC, so reconnect re-acquires them
/// while keeping the already-loaded tree intact.
#[gpui::test]
fn socket_disconnect_invalidates_connection_owned_handles_and_reconnect_keeps_tree(
    cx: &mut TestAppContext,
) {
    with_pane(cx, |pane, window, cx| {
        pane.set_visible(true, cx);
        pane.set_target(
            FilesTarget {
                session_id: Some("rem-01".into()),
                machine: Some("workbox-test".into()),
                checkout_root: None,
                folder_view_id: None,
                read_only_reason: None,
            },
            window,
            cx,
        );
        let mut dirs = HashMap::new();
        dirs.insert("".into(), listing(vec![entry("README.md", false)], false));
        pane.tree.restore_atomic(dirs, Vec::<String>::new());
        pane.lease = Some("lease-live-1".into());
        pane.search.next_search_id = Some("search-cursor-1".into());
        pane.source = Some(ExpectedRowSource {
            machine: "workbox-test-engine".into(),
            generation: 3,
            route_machine: Some("workbox-test".into()),
        });
        pane.owner = Some(FileOwnership {
            machine: "workbox-test-engine".into(),
            checkout_root: "/tmp/remote".into(),
            remote_session_id: "rem-01".into(),
            file: None,
        });

        // Socket disconnect must immediately drop all dead connection-owned handles without blanking the tree.
        pane.on_connection_state(&ConnectionState::Disconnected, cx);
        assert_eq!(pane.lease, None);
        assert_eq!(pane.search.next_search_id, None);
        assert!(pane.source.is_none());
        assert!(pane.owner.is_none());
        assert!(pane.tree.is_root_loaded());

        // Reconnect while tree is already loaded must keep the visible tree intact (revalidate, not blank).
        pane.on_connection_state(
            &ConnectionState::Connected {
                machine: "local-engine".into(),
            },
            cx,
        );
        assert!(pane.tree.is_root_loaded());
    });
}

/// Kind 2 regression test (Codex #1): `adopt_observe_lease` transfers lease ownership onto `pane.lease`
/// immediately upon `acquire_observe` completion (before awaiting `fetch_all_batches`), and rejects/releases
/// leases when the generation is stale or the pane has already hidden or switched.
#[gpui::test]
fn adopt_observe_lease_transfers_ownership_immediately_and_rejects_stale_or_hidden(
    cx: &mut TestAppContext,
) {
    with_pane(cx, |pane, window, cx| {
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
        let live_gen = pane.generation;

        // Live generation adopts the lease immediately so dropping `batch_task` mid-batch releases it.
        assert!(pane.adopt_observe_lease(live_gen, "lease-1".into(), cx));
        assert_eq!(pane.lease.as_deref(), Some("lease-1"));

        // Stale generation (e.g. after a target switch) refuses adoption and keeps the current lease untouched.
        assert!(!pane.adopt_observe_lease(live_gen.wrapping_sub(1), "lease-stale".into(), cx));
        assert_eq!(pane.lease.as_deref(), Some("lease-1"));

        // Hiding the pane releases `lease-1` and rejects any late adoption from the old generation.
        pane.set_visible(false, cx);
        assert_eq!(pane.lease, None);
        assert!(!pane.adopt_observe_lease(live_gen, "lease-late".into(), cx));
        assert_eq!(pane.lease, None);
    });
}
