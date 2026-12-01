//! `HybridFrame` is the opt-in (`ASSEMBLY_HYBRID_SHELL=1`) spike root view proving the inverted hybrid stack:
//! - Layer 1 (back, GPUI Metal): the real native GPUIKit `SessionPane` (Chat), sized to SvelteKit's transparent
//!   `#native-chat-slot` rectangle.
//! - Layer 2 (middle, transparent `PassthroughSurface` `WKWebView`): the full-window SvelteKit workbench (chrome,
//!   Sessions sidebar, Editor, Git, right drawer, AND floating SvelteKit popups/dropdowns/modals right over live Chat).
//! - Layer 3 (front, `gpui-fast` `GPUIOverlayView`): GPUI's own popovers/dropdowns inside `SessionPane` (model picker).
//!
//! Normal Assembly (`Frame`) is completely untouched when `ASSEMBLY_HYBRID_SHELL` is unset.

use std::rc::Rc;

use futures_channel::mpsc::unbounded;
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use crate::core::intents::open_file::{OpenFile, OpenFileDiff};
use crate::core::intents::open_url::{OpenInBrowser, OpenUrl, is_mail_link, is_web_page};
use crate::core::intents::session_open::SessionOpenResult;
use crate::core::native_views::browser::BrowserHost;
use crate::core::native_views::native_view_id::NativeViewId;
use crate::core::native_views::passthrough_surface::{HybridIpcMessage, is_allowed_external_url};
use crate::core::native_views::shared_webview::SharedWebView;
use crate::core::native_views::views::NativeViews;
use crate::core::navigation::deep_links::handle_address;
use crate::core::navigation::web_links::{notion_page, pull_request};
use crate::core::state::preferences::Preferences;
use crate::core::state::selected_session::SelectedSession;
use crate::core::theme::look::Look;
use crate::features::files::hybrid::{FilesTarget, HybridFilesPane};
use crate::features::projects::projects::Projects;
use crate::features::session::client::socket_session_client::SocketSessionClient;
use crate::features::session::view::session_pane::SessionPane;
use crate::features::sessions::new_session_form::{Created, DraftEvent, NewSessionForm};

/// True when the user launched Assembly with `ASSEMBLY_HYBRID_SHELL=1` to test the full-window transparent
/// SvelteKit shell over native GPUIKit Chat.
pub fn enabled() -> bool {
    std::env::var("ASSEMBLY_HYBRID_SHELL")
        .ok()
        .is_some_and(|v| matches!(v.trim(), "1" | "true" | "TRUE" | "yes"))
}

const TOP_BAR_DRAG_HEIGHT: Pixels = px(56.0);
const CARD_CORNER_RADIUS: Pixels = px(10.0);

/// Weak global handle to the single live `SessionPane` while `HybridFrame` is mounted so actions
/// (`OpenSession`, `NewSessionForm` first-send handoff, deep links) find Chat without a GPUI `DockArea`.
#[derive(Default)]
struct HybridChatPane(Option<WeakEntity<SessionPane>>);

impl Global for HybridChatPane {}

/// Returns the active hybrid `SessionPane` when `HybridFrame` is mounted.
pub fn chat_pane(cx: &App) -> Option<Entity<SessionPane>> {
    cx.try_global::<HybridChatPane>()
        .and_then(|holder| holder.0.as_ref())
        .and_then(WeakEntity::upgrade)
}

/// True only while a live `HybridFrame` owns the window's `SessionPane` (false in legacy dock mode and unit tests).
pub fn is_mounted(cx: &App) -> bool {
    chat_pane(cx).is_some()
}

pub struct HybridFrame {
    /// The real native GPUIKit Chat pane rendered in Layer 1 behind SvelteKit's transparent Chat hole.
    chat: Entity<SessionPane>,
    /// The real native GPUIKit Files pane rendered in Layer 1 behind SvelteKit's transparent `#native-files-slot`.
    files: Entity<HybridFilesPane>,
    /// Owns all native embedded browser tabs, element-picker tasks, and viewport capture tasks.
    browser: Entity<BrowserHost>,
    /// Active new-session draft shown inside `chat` when triggered by SvelteKit's `+` button.
    creating: Option<(Entity<NewSessionForm>, [Subscription; 2])>,
    /// In-flight lookup when Projects ▶ opens a draft before the project cache has loaded that ID.
    _pending_project: Option<Task<()>>,
    /// The single full-window transparent WebView registered with `NativeViews`.
    webview_id: Option<NativeViewId>,
    /// Current `#native-chat-slot` bounds reported by SvelteKit's `ResizeObserver`.
    chat_rect: Option<Bounds<Pixels>>,
    /// Current `#native-files-slot` bounds reported by SvelteKit's `ResizeObserver`.
    files_rect: Option<Bounds<Pixels>>,
    /// Active outer canvas color synced from SvelteKit's theme (`--color-canvas`).
    canvas_bg: Option<Hsla>,
    /// Armed on a left mouse-down inside an empty top-bar drag strip so the next move starts a macOS window drag.
    should_move: bool,
    /// Processes `window.ipc.postMessage` slot and session-selection messages; dropped with the frame.
    _ipc: Task<()>,
    /// Pumps GTK/WebKitGTK events on Linux while `HybridFrame` is mounted; cancelled on drop.
    _gtk_pump: Option<Task<()>>,
    /// Releases the shared WebView handle cleanly before window teardown.
    _release: Subscription,
    /// Logs and forwards session open refusals from `SessionPane` to SvelteKit so the rail never drifts.
    _open_results: Subscription,
    /// Forwards committed GPUI selection changes (new sessions, deep links, live reconnect upgrades) to SvelteKit.
    _selected: Subscription,
}

impl HybridFrame {
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let chat = cx.new(|cx| SessionPane::chat(Rc::new(SocketSessionClient), window, cx));
        let files = cx.new(|cx| HybridFilesPane::new(window, cx));
        let browser = cx.new(|cx| BrowserHost::new(window, cx));
        cx.set_global(HybridChatPane(Some(chat.downgrade())));
        let (tx, mut rx) = unbounded::<HybridIpcMessage>();
        let webview_id = SharedWebView::open_hybrid(tx, window, cx);
        let selected_entity = SelectedSession::global(cx);
        let _open_results =
            cx.subscribe(&selected_entity, |_, _, event: &SessionOpenResult, cx| {
                if let Err(error) = &event.result {
                    eprintln!(
                        "[hybrid] session open failed ({:?}): {}: {}",
                        event.key, error.code, error.message
                    );
                    if error.code != "cancelled" {
                        SharedWebView::push_hybrid_event(
                            &serde_json::json!({
                                "type": "sessionOpenFailed",
                                "id": event.key.as_ref().map(|key| key.id.as_str()),
                                "code": error.code,
                                "message": error.message,
                            }),
                            cx,
                        );
                    }
                }
            });
        let _selected = cx.observe(&selected_entity, |_, selected, cx| {
            push_selected_session(selected.read(cx), cx);
        });
        let _release = cx.on_release(|frame, cx| {
            frame.files.update(cx, |pane, cx| pane.shutdown(cx));
            frame.browser.update(cx, |host, cx| host.shutdown(cx));
            if cx.has_global::<HybridChatPane>() {
                cx.global_mut::<HybridChatPane>().0 = None;
            }
            SharedWebView::close(cx);
        });

        let _ipc = cx.spawn_in(window, async move |this, cx| {
            while let Ok(message) = rx.recv().await {
                let updated = this.update_in(cx, |frame, window, cx| match message {
                    HybridIpcMessage::Slot {
                        hole, files_hole, ..
                    } => {
                        let next_chat = hole.map(|rect| rect.to_gpui_bounds());
                        let next_files = files_hole.map(|rect| rect.to_gpui_bounds());
                        SharedWebView::sync_shape(cx);
                        let mut changed = false;
                        if frame.chat_rect != next_chat {
                            frame.chat_rect = next_chat;
                            changed = true;
                        }
                        if frame.files_rect != next_files {
                            frame.files_rect = next_files;
                            frame.files.update(cx, |pane, cx| {
                                pane.set_visible(next_files.is_some(), cx);
                            });
                            changed = true;
                        }
                        if changed {
                            cx.notify();
                        }
                    }
                    HybridIpcMessage::SelectSession { id, machine } => {
                        frame._pending_project = None;
                        frame.creating = None;
                        frame.chat.update(cx, |pane, cx| {
                            pane.open_for_hybrid(id, machine, window, cx);
                        });
                    }
                    HybridIpcMessage::SetFilesTarget {
                        session_id,
                        machine,
                        checkout_root,
                        folder_view_id,
                        read_only_reason,
                    } => {
                        frame.files.update(cx, |pane, cx| {
                            pane.set_target(
                                FilesTarget {
                                    session_id,
                                    machine,
                                    checkout_root,
                                    folder_view_id,
                                    read_only_reason,
                                },
                                window,
                                cx,
                            );
                        });
                    }
                    HybridIpcMessage::FocusFilesFilter => {
                        frame.files.update(cx, |pane, cx| {
                            pane.focus_filter(window, cx);
                        });
                    }
                    HybridIpcMessage::RefreshFiles => {
                        frame.files.update(cx, |pane, cx| {
                            pane.refresh_keeping_state(cx);
                        });
                    }
                    HybridIpcMessage::FilesCommand {
                        action,
                        path,
                        destination,
                    } => {
                        frame.files.update(cx, |pane, cx| {
                            pane.handle_command(action, path, destination, window, cx);
                        });
                    }
                    HybridIpcMessage::NewSession { project_id } => {
                        frame.show_new_session(project_id, window, cx);
                    }
                    HybridIpcMessage::Ready => {
                        SharedWebView::push_backend(cx);
                        frame.files.update(cx, |pane, cx| {
                            pane.ensure_socket_subscription(cx);
                        });
                        let selected = SelectedSession::global(cx);
                        push_selected_session(selected.read(cx), cx);
                    }
                    HybridIpcMessage::FocusWeb => {
                        SharedWebView::focus_webview(cx);
                    }
                    HybridIpcMessage::SyncAppearance {
                        theme_id,
                        app_font_size,
                        ui_font_id,
                        mono_font_id,
                        canvas_color,
                    } => {
                        frame.canvas_bg = canvas_color
                            .as_deref()
                            .and_then(|hex| gpui_kit::component::try_parse_color(hex).ok());
                        Preferences::apply_hybrid_appearance(
                            &theme_id,
                            app_font_size,
                            &ui_font_id,
                            &mono_font_id,
                            cx,
                        );
                        cx.notify();
                    }
                    HybridIpcMessage::OpenExternalUrl { url } => {
                        dispatch_open_external_url(url, window, cx);
                    }
                    HybridIpcMessage::ProviderSignedIn => {
                        if let Some((form, _)) = &frame.creating {
                            form.update(cx, |form, cx| form.refresh_after_sign_in(cx));
                        }
                    }
                    HybridIpcMessage::BrowserCommand {
                        request_id,
                        command,
                    } => {
                        frame.browser.update(cx, |host, cx| {
                            host.handle_command(request_id, command, window, cx);
                        });
                    }
                });
                if updated.is_err() {
                    return;
                }
            }
        });

        let _gtk_pump = if cfg!(target_os = "linux") {
            Some(cx.spawn_in(window, async move |_, cx| {
                loop {
                    cx.background_executor()
                        .timer(std::time::Duration::from_millis(16))
                        .await;
                    if cx.update(|_, _| SharedWebView::pump_events()).is_err() {
                        return;
                    }
                }
            }))
        } else {
            None
        };

        Self {
            chat,
            files,
            browser,
            creating: None,
            _pending_project: None,
            webview_id,
            chat_rect: None,
            files_rect: None,
            canvas_bg: None,
            should_move: false,
            _ipc,
            _gtk_pump,
            _release,
            _open_results,
            _selected,
        }
    }

    /// Shows the native GPUIKit `NewSessionForm` inside the Chat slot (reusing an open draft if one exists),
    /// optionally pre-selecting a registered project by ID.
    fn show_new_session(
        &mut self,
        project_id: Option<String>,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self._pending_project = None;
        let form = match &self.creating {
            Some((form, _)) => form.clone(),
            None => {
                let form = cx.new(|cx| NewSessionForm::in_center(window, cx));
                let made = cx.subscribe(&form, |frame, form, Created, cx| {
                    frame._pending_project = None;
                    frame.chat.update(cx, |pane, cx| {
                        pane.clear_draft(form.entity_id(), cx);
                    });
                    frame.creating = None;
                    cx.notify();
                });
                let draft = cx.subscribe_in(
                    &form,
                    window,
                    |frame, form, event: &DraftEvent, window, cx| match event {
                        DraftEvent::Discard => {
                            frame._pending_project = None;
                            frame.chat.update(cx, |pane, cx| {
                                pane.clear_draft(form.entity_id(), cx);
                            });
                            frame.creating = None;
                            cx.notify();
                        }
                        DraftEvent::Failed => {
                            frame.chat.update(cx, |pane, cx| {
                                pane.set_draft(form.clone().into(), cx);
                            });
                            form.update(cx, |form, cx| form.focus_start(window, cx));
                            cx.notify();
                        }
                    },
                );
                self.creating = Some((form.clone(), [made, draft]));
                form
            }
        };
        SharedWebView::focus_parent(cx);
        self.chat.update(cx, |pane, cx| {
            pane.set_draft(form.clone().into(), cx);
        });
        if let Some(project_id) = project_id.filter(|id| !id.is_empty())
            && let Some(projects) = Projects::get(cx)
        {
            if let Some(project) = projects.read(cx).by_id(&project_id) {
                form.update(cx, |form, cx| form.fill_project(project, window, cx));
            } else {
                // Capture the draft's explicit selection revision before awaiting the lookup so a slow
                // response never overwrites a newer project or machine choice made while it was in flight.
                let expected_revision = form.read(cx).project_selection_revision();
                let lookup =
                    projects.update(cx, |projects, cx| projects.fetch_by_id(project_id, cx));
                let target_form = form.downgrade();
                self._pending_project = Some(cx.spawn_in(window, async move |frame, cx| {
                    let Some(project) = lookup.await else {
                        return;
                    };
                    let _ = frame.update_in(cx, |frame, window, cx| {
                        frame._pending_project = None;
                        let Some(form) = target_form.upgrade() else {
                            return;
                        };
                        if frame
                            .creating
                            .as_ref()
                            .is_some_and(|(active, _)| active.entity_id() == form.entity_id())
                        {
                            form.update(cx, |form, cx| {
                                form.fill_project_if_unchanged(
                                    project,
                                    expected_revision,
                                    window,
                                    cx,
                                )
                            });
                        }
                    });
                }));
            }
        }
        form.update(cx, |form, cx| form.focus_start(window, cx));
        cx.notify();
    }

    /// Native macOS titlebar drag strip rendered in Layer 1 behind SvelteKit's top chrome. Only clicks inside
    /// SvelteKit's `[data-window-drag-region]` spacers pass through `PassthroughSurface::hitTest:` to reach it.
    fn titlebar_drag_strip(&self, cx: &mut Context<Self>) -> Stateful<Div> {
        div()
            .id("hybrid-titlebar-drag")
            .absolute()
            .top_0()
            .left_0()
            .right_0()
            .h(TOP_BAR_DRAG_HEIGHT)
            .when(cfg!(target_os = "macos"), |area| {
                area.window_control_area(WindowControlArea::Drag)
                    .on_mouse_down(
                        MouseButton::Left,
                        cx.listener(|frame, _, _, _| frame.should_move = true),
                    )
                    .on_mouse_up(
                        MouseButton::Left,
                        cx.listener(|frame, _, _, _| frame.should_move = false),
                    )
                    .on_mouse_down_out(cx.listener(|frame, _, _, _| frame.should_move = false))
                    .on_mouse_move(cx.listener(|frame, _, window, _| {
                        if frame.should_move {
                            frame.should_move = false;
                            window.start_window_move();
                        }
                    }))
                    .on_click(|event, window, _| {
                        if event.click_count() == 2 {
                            window.titlebar_double_click();
                        }
                    })
            })
    }
}

/// Pushes the currently committed GPUI session selection to SvelteKit so the rail stays synchronized across
/// new-session creation, deep links, offline cached opens, and live reconnect upgrades.
fn push_selected_session(selected: &SelectedSession, cx: &App) {
    let Some(id) = selected.session_id() else {
        return;
    };
    let machine = selected
        .source()
        .and_then(|source| source.route_machine.as_deref());
    SharedWebView::push_hybrid_event(
        &serde_json::json!({
            "type": "sessionCommitted",
            "id": id,
            "machine": machine,
            "readOnly": selected.read_only(),
            "offlineCached": selected.offline_cached(),
        }),
        cx,
    );
}

/// Routes file, Notion task, PR, and web-browser links clicked in GPUI Chat into SvelteKit's workbench tabs.
fn push_open_file(intent: &OpenFile, cx: &mut App) {
    let machine = intent
        .expected_source
        .as_ref()
        .and_then(|source| source.route_machine.as_deref());
    SharedWebView::push_hybrid_event(
        &serde_json::json!({
            "type": "openFile",
            "sessionId": intent.session_id,
            "path": intent.path,
            "line": intent.line,
            "column": intent.column,
            "machine": machine,
        }),
        cx,
    );
    SharedWebView::focus_webview(cx);
}

/// Routes `+N -M` file diff hover buttons clicked in GPUI Chat to SvelteKit's Changes tab focused on that file.
fn push_open_diff(intent: &OpenFileDiff, cx: &mut App) {
    let machine = intent
        .expected_source
        .as_ref()
        .and_then(|source| source.route_machine.as_deref());
    SharedWebView::push_hybrid_event(
        &serde_json::json!({
            "type": "openDiff",
            "sessionId": intent.session_id,
            "path": intent.path,
            "machine": machine,
        }),
        cx,
    );
    SharedWebView::focus_webview(cx);
}

fn push_open_url(address: &str, cx: &mut App) {
    if handle_address(address, cx) {
        return;
    }
    if let Some(task_id) = address.strip_prefix("assembly-notion-task:") {
        SharedWebView::push_hybrid_event(
            &serde_json::json!({
                "type": "openNotionTask",
                "taskId": task_id,
                "url": serde_json::Value::Null,
            }),
            cx,
        );
        SharedWebView::focus_webview(cx);
        return;
    }
    if let Some(url) = url::Url::parse(address)
        .ok()
        .filter(|_| is_web_page(address))
    {
        if let Some(page_id) = notion_page(&url) {
            SharedWebView::push_hybrid_event(
                &serde_json::json!({
                    "type": "openNotionTask",
                    "taskId": page_id,
                    "url": address,
                }),
                cx,
            );
            SharedWebView::focus_webview(cx);
            return;
        }
        if let Some((repo, number)) = pull_request(&url) {
            SharedWebView::push_hybrid_event(
                &serde_json::json!({
                    "type": "openPullRequest",
                    "repo": repo,
                    "number": number,
                    "url": address,
                }),
                cx,
            );
            SharedWebView::focus_webview(cx);
            return;
        }
        SharedWebView::push_hybrid_event(
            &serde_json::json!({
                "type": "openBrowser",
                "url": address,
            }),
            cx,
        );
        SharedWebView::focus_webview(cx);
        return;
    }
    if is_mail_link(address) {
        cx.open_url(address);
    }
}

/// Dispatches an `OpenInBrowser` action for validated `http://`/`https://` URLs received over hybrid IPC (such as
/// GitHub/Notion OAuth sign-in pages), so they always open in the OS browser instead of the in-app browser tab.
/// Uses `window.dispatch_action` rather than `cx.dispatch_action`: inside `this.update_in`, GPUI temporarily
/// removes the active window from `cx`, so `cx.dispatch_action` would fail to re-borrow it and silently drop it.
fn dispatch_open_external_url(url: String, window: &mut Window, cx: &mut App) {
    if is_allowed_external_url(&url) {
        window.dispatch_action(Box::new(OpenInBrowser { url }), cx);
    }
}

impl Render for HybridFrame {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let look = Look::of(cx);
        div()
            .size_full()
            .relative()
            // Intercept Chat link actions ahead of legacy dock handlers so hybrid tabs open Editor, Diff, Tasks, PRs, and Browser.
            // `OpenInBrowser` intentionally falls through to `open_url_handler` so OS-browser flows (OAuth) stay external.
            .on_action(|intent: &OpenFile, _, cx| push_open_file(intent, cx))
            .on_action(|intent: &OpenFileDiff, _, cx| push_open_diff(intent, cx))
            .on_action(|intent: &OpenUrl, _, cx| push_open_url(&intent.url, cx))
            // Match SvelteKit's active outer canvas (`--color-canvas`) so panel gutters and rounded Chat corners blend seamlessly.
            .bg(self.canvas_bg.unwrap_or_else(|| rgb(0x000000).into()))
            // Record full-window bounds for the transparent WKWebView BEFORE painting Chat so nothing sits above
            // Chat in GPUI's element/hitbox order.
            .when_some(self.webview_id, |root, id| {
                root.child(div().absolute().inset_0().child(NativeViews::host(id)))
            })
            // Native macOS window drag + double-click zoom target for empty top-bar spacers.
            .child(self.titlebar_drag_strip(cx))
            // Layer 1 (back): native GPUIKit SessionPane positioned in SvelteKit's transparent Chat slot.
            // `capture_any_mouse_down` runs before children (such as the Composer input) stop propagation so clicking
            // anywhere in Chat always hands AppKit firstResponder back from WKWebView to GPUIView.
            .when_some(self.chat_rect, |root, rect| {
                root.child(
                    div()
                        .absolute()
                        .left(rect.origin.x)
                        .top(rect.origin.y)
                        .w(rect.size.width)
                        .h(rect.size.height)
                        .rounded(CARD_CORNER_RADIUS)
                        .overflow_hidden()
                        .bg(look.tile)
                        .capture_any_mouse_down(|_, _, cx| {
                            SharedWebView::focus_parent(cx);
                        })
                        .child(self.chat.clone()),
                )
            })
            // Layer 1 (back): native GPUIKit HybridFilesPane positioned in SvelteKit's transparent `#native-files-slot`.
            // Bottom-only rounded corners match the right panel's opaque SvelteKit tab header above it.
            .when_some(self.files_rect, |root, rect| {
                root.child(
                    div()
                        .absolute()
                        .left(rect.origin.x)
                        .top(rect.origin.y)
                        .w(rect.size.width)
                        .h(rect.size.height)
                        .rounded_bl(CARD_CORNER_RADIUS)
                        .rounded_br(CARD_CORNER_RADIUS)
                        .overflow_hidden()
                        .bg(look.tile)
                        .capture_any_mouse_down(|_, _, cx| {
                            SharedWebView::focus_parent(cx);
                        })
                        .child(self.files.clone()),
                )
            })
    }
}

#[cfg(test)]
#[path = "hybrid_frame_tests.rs"]
mod tests;
