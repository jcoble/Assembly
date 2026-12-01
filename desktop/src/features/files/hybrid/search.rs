//! Native `files/search` filtering for `HybridFilesPane`.
//!
//! Debounces typing by 150ms, fetches paginated `mode: "name"` matches over `SocketClient`, and always releases
//! the server-side `searchId` cursor (`files/releaseSearch`) when cleared, changed, hidden, or switched. Clearing
//! the filter returns immediately to the intact expanded `FileTree` and scroll offset with zero refetch.

use std::collections::HashSet;
use std::time::Duration;

use gpui_kit::component::input::{InputEvent, InputState};
use gpui_kit::*;
use serde_json::json;

use super::pane::HybridFilesPane;
use super::rpc::should_invalidate_source;
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::socket::client::SocketClient;
use crate::core::socket::outcome::Outcome;
use crate::features::files::entry::{NameMatch, SearchResult};

/// Delay after the last keystroke before sending `files/search`.
pub const SEARCH_DEBOUNCE: Duration = Duration::from_millis(150);
const SEARCH_PAGE_SIZE: u32 = 100;

/// Owned filter input, results, pagination cursor, and cancellable search task for `HybridFilesPane`.
pub struct HybridFilesSearch {
    pub input: Entity<InputState>,
    pub query: String,
    pub matches: Vec<NameMatch>,
    pub next_search_id: Option<String>,
    pub loading: bool,
    pub skipped: usize,
    pub truncated: bool,
    pub error: Option<String>,
    /// Holds the 150ms debounce timer and in-flight `files/search` call; dropping cancels both.
    pub task: Option<Task<()>>,
    pub generation: u64,
    _input_sub: Subscription,
}

impl HybridFilesSearch {
    /// Creates the filter `InputState` and wires `InputEvent::Change` to `HybridFilesPane::on_filter_changed`.
    pub fn new(window: &mut Window, cx: &mut Context<HybridFilesPane>) -> Self {
        let input = cx.new(|cx| InputState::new(window, cx).placeholder("Filter files"));
        let _input_sub = cx.subscribe_in(&input, window, |pane, input, event, _, cx| {
            if let InputEvent::Change = event {
                let query = input.read(cx).value().trim().to_string();
                pane.on_filter_changed(query, cx);
            }
        });
        Self {
            input,
            query: String::new(),
            matches: Vec::new(),
            next_search_id: None,
            loading: false,
            skipped: 0,
            truncated: false,
            error: None,
            task: None,
            generation: 0,
            _input_sub,
        }
    }

    pub fn is_active(&self) -> bool {
        !self.query.is_empty()
    }
}

impl HybridFilesPane {
    /// Moves native focus from `WKWebView` into GPUI and focuses the filter `Input`.
    pub fn focus_filter(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        SharedWebView::focus_parent(cx);
        self.search
            .input
            .update(cx, |input, cx| input.focus(window, cx));
        cx.notify();
    }

    /// Clears the active filter text and results, releasing any backend cursor so the tree shows immediately.
    pub(super) fn clear_search(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.release_search(cx);
        self.search.generation = self.search.generation.wrapping_add(1);
        self.search.query.clear();
        self.search.matches.clear();
        self.search.loading = false;
        self.search.skipped = 0;
        self.search.truncated = false;
        self.search.error = None;
        if !self.search.input.read(cx).value().is_empty() {
            self.search
                .input
                .update(cx, |input, cx| input.set_value("", window, cx));
        }
        cx.notify();
    }

    /// Releases any active backend search cursor and cancels in-flight search work.
    pub(super) fn release_search(&mut self, cx: &App) {
        self.search.task = None;
        self.search.loading = false;
        if let (Some(search_id), Some(socket)) = (
            self.search.next_search_id.take(),
            SocketClient::try_global(cx),
        ) {
            socket
                .read(cx)
                .call::<serde_json::Value>(
                    "files",
                    "releaseSearch",
                    json!({ "searchId": search_id }),
                    None,
                )
                .ignore_reply();
        }
    }

    /// Starts a debounced name search whenever the filter text changes.
    pub(super) fn on_filter_changed(&mut self, query: String, cx: &mut Context<Self>) {
        if query == self.search.query {
            return;
        }
        self.release_search(cx);
        self.search.generation = self.search.generation.wrapping_add(1);
        self.search.query = query;
        self.search.matches.clear();
        self.search.skipped = 0;
        self.search.truncated = false;
        self.search.error = None;
        if self.visible
            && !self.search.query.is_empty()
            && self.target.rpc_session().is_some()
            && !self.unmaterialized
        {
            self.run_search_page(None, SEARCH_DEBOUNCE, cx);
        }
        cx.notify();
    }

    /// Loads the next page of search results when `"Load more"` is clicked.
    pub(super) fn load_more_search(&mut self, cx: &mut Context<Self>) {
        if self.search.task.is_some() {
            return;
        }
        if let Some(cursor) = self.search.next_search_id.clone() {
            self.run_search_page(Some(cursor), Duration::ZERO, cx);
            cx.notify();
        }
    }

    /// Handles clicking a name-search match: files open directly; folders clear the filter and expand in the tree.
    pub(super) fn click_search_match(
        &mut self,
        path: String,
        is_directory: bool,
        pin: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.set_selected(Some(path.clone()), cx);
        if is_directory {
            self.clear_search(window, cx);
            self.reveal_in_tree(path, cx);
        } else {
            self.emit_open_file(&path, pin, cx);
        }
    }

    fn run_search_page(&mut self, cursor: Option<String>, wait: Duration, cx: &mut Context<Self>) {
        let Some(session) = self.target.rpc_session().map(str::to_owned) else {
            return;
        };
        let Some(socket) = SocketClient::try_global(cx) else {
            self.search.error = Some("The backend isn't running.".into());
            return;
        };
        let pane_gen = self.generation;
        let search_gen = self.search.generation;
        let query = self.search.query.clone();
        let include_excluded = self.include_excluded;
        let source = self.source.clone();
        let owner = self.owner.clone();
        self.search.loading = true;

        self.search.task = Some(cx.spawn(async move |pane, cx| {
            if !wait.is_zero() {
                cx.background_executor().timer(wait).await;
            }
            let args = json!({
                "session": session,
                "query": query,
                "mode": "name",
                "includeExcluded": include_excluded,
                "searchId": cursor,
                "pageSize": SEARCH_PAGE_SIZE,
                "expectedSource": source,
                "expectedOwner": owner,
            });
            let Ok(call) = pane.update(cx, |_, cx| {
                socket
                    .read(cx)
                    .call::<SearchResult>("files", "search", args, None)
            }) else {
                return;
            };
            let outcome = call.await;
            let _ = pane.update(cx, |pane, cx| {
                if !pane.visible
                    || pane.generation != pane_gen
                    || pane.search.generation != search_gen
                {
                    // Stale search reply: release any server cursor immediately so it cannot leak.
                    if let Outcome::Ok(page) = outcome
                        && page.more
                        && let Some(socket) = SocketClient::try_global(cx)
                    {
                        socket
                            .read(cx)
                            .call::<serde_json::Value>(
                                "files",
                                "releaseSearch",
                                json!({ "searchId": page.search_id }),
                                None,
                            )
                            .ignore_reply();
                    }
                    return;
                }
                pane.search.task = None;
                pane.search.loading = false;
                match outcome {
                    Outcome::Ok(page) => {
                        let mut seen: HashSet<_> = pane
                            .search
                            .matches
                            .iter()
                            .map(|item| item.path.clone())
                            .collect();
                        pane.search.matches.extend(
                            page.names
                                .into_iter()
                                .filter(|item| seen.insert(item.path.clone())),
                        );
                        pane.search.next_search_id = page.more.then_some(page.search_id);
                        pane.search.skipped = page.skipped;
                        pane.search.truncated = page.truncated;
                    }
                    Outcome::Failed(error) if error.message.contains("cursor_changed") => {
                        let current = pane.search.query.clone();
                        pane.search.query.clear();
                        pane.on_filter_changed(current, cx);
                        return;
                    }
                    Outcome::Failed(error) => {
                        pane.clear_source_if(should_invalidate_source(&error));
                        pane.search.error = Some(error.message);
                    }
                    Outcome::Aborted => {
                        pane.clear_source_if(true);
                        pane.search.error =
                            Some("The connection dropped; type again to retry.".into());
                    }
                }
                cx.notify();
            });
        }));
    }
}
