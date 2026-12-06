//! Platform-independent geometry and hybrid WebView <-> GPUI IPC types shared with `PassthroughSurface`.

use gpui_kit::*;
use serde::{Deserialize, Serialize};

use super::browser::BrowserCommand;

/// A rectangle in top-left window logical pixels (matching CSS `getBoundingClientRect()`).
#[derive(Clone, Copy, Debug, PartialEq, Deserialize)]
pub struct LogicalRect {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

impl LogicalRect {
    /// True when logical window point `(px, py)` falls inside this non-empty rectangle.
    #[cfg_attr(not(target_os = "macos"), allow(dead_code))]
    pub fn contains(&self, px: f64, py: f64) -> bool {
        self.width > 0.0
            && self.height > 0.0
            && px >= self.x
            && px < self.x + self.width
            && py >= self.y
            && py < self.y + self.height
    }

    /// Converts to GPUI window-relative `Bounds<Pixels>`.
    pub fn to_gpui_bounds(self) -> Bounds<Pixels> {
        Bounds::new(
            point(px(self.x as f32), px(self.y as f32)),
            size(px(self.width as f32), px(self.height as f32)),
        )
    }
}

/// Live hit-test pass-through state shared between the SvelteKit IPC handler, `BrowserHost`, and macOS `hitTest:`.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct HoleGeometry {
    /// The transparent Chat slot rectangle; `None` when a non-Chat SvelteKit view covers the center.
    pub hole: Option<LogicalRect>,
    /// The transparent native Files slot rectangle; `None` when the Files tab is hidden or closed.
    pub files_hole: Option<LogicalRect>,
    /// The active visible embedded browser viewport rectangle; `None` when no native browser tab is visible.
    pub browser_hole: Option<LogicalRect>,
    /// Floating SvelteKit popups, menus, dialogs, or modal backdrops that must intercept clicks over Chat, Files, and Browser.
    pub occluders: Vec<LogicalRect>,
    /// Empty top-bar window-drag strips (`[data-window-drag-region]`) that pass clicks straight through
    /// to GPUI's native macOS titlebar drag handler for zero-lag window movement and double-click zoom.
    pub drag_rects: Vec<LogicalRect>,
}

impl HoleGeometry {
    /// True when a pointer at window top-left logical `(x, y)` should pass through the transparent
    /// `WKWebView` directly to GPUI Chat, GPUI Files, an underlying embedded browser child view, or a titlebar drag strip.
    #[cfg_attr(not(target_os = "macos"), allow(dead_code))]
    pub fn passes_through(&self, x: f64, y: f64) -> bool {
        let in_hole = self.hole.is_some_and(|hole| hole.contains(x, y));
        let in_files = self.files_hole.is_some_and(|hole| hole.contains(x, y));
        let in_browser = self.browser_hole.is_some_and(|hole| hole.contains(x, y));
        let in_drag = self.drag_rects.iter().any(|rect| rect.contains(x, y));
        (in_hole || in_files || in_browser || in_drag)
            && !self.occluders.iter().any(|rect| rect.contains(x, y))
    }
}

/// Messages posted from the SvelteKit hybrid shell via `window.ipc.postMessage(JSON.stringify(...))`.
#[derive(Clone, Debug, PartialEq, Deserialize)]
#[serde(tag = "t", rename_all = "snake_case")]
pub enum HybridIpcMessage {
    /// Updates the transparent Chat and Files slot bounds, floating SvelteKit overlays, and top-bar drag strips.
    Slot {
        hole: Option<LogicalRect>,
        #[serde(default)]
        files_hole: Option<LogicalRect>,
        #[serde(default)]
        occluders: Vec<LogicalRect>,
        #[serde(default)]
        drag_rects: Vec<LogicalRect>,
    },
    /// Tells native GPUIKit `SessionPane` to open the session picked in SvelteKit's sidebar.
    SelectSession {
        id: String,
        #[serde(default)]
        machine: Option<String>,
    },
    /// Updates the active session or folder-view target displayed in native GPUIKit `HybridFilesPane`.
    SetFilesTarget {
        #[serde(default)]
        session_id: Option<String>,
        #[serde(default)]
        machine: Option<String>,
        #[serde(default)]
        checkout_root: Option<String>,
        #[serde(default)]
        folder_view_id: Option<String>,
        #[serde(default)]
        read_only_reason: Option<String>,
    },
    /// Focuses the native GPUIKit Files filter input (e.g. from the top-bar shortcut).
    FocusFilesFilter,
    /// Refreshes the native GPUIKit Files tree after SvelteKit edits a file or changes git state.
    RefreshFiles,
    /// Executes a file action triggered from SvelteKit's `[data-occludes-chat]` context menu or confirmation dialog.
    FilesCommand {
        action: String,
        #[serde(default)]
        path: Option<String>,
        #[serde(default)]
        destination: Option<String>,
    },
    /// Opens the native GPUIKit `NewSessionForm` draft composer inside `#native-chat-slot`,
    /// optionally pre-selecting a registered project by ID and a linked worktree/checkout folder.
    NewSession {
        #[serde(default)]
        project_id: Option<String>,
        #[serde(default)]
        folder: Option<String>,
    },
    /// Sent by SvelteKit on mount/HMR reload when `window.__BACKEND__` needs to be pushed again.
    Ready,
    /// Moves native keyboard focus (`NSWindow.firstResponder`) into `WKWebView` when the user clicks
    /// SvelteKit chrome while GPUI Chat held focus, so `Escape` and shortcuts reach the web side.
    FocusWeb,
    /// Mirrors SvelteKit Settings theme, font, and font-size changes directly into GPUI Chat with zero lag.
    SyncAppearance {
        theme_id: String,
        app_font_size: f32,
        ui_font_id: String,
        mono_font_id: String,
        #[serde(default)]
        canvas_color: Option<String>,
    },
    /// Opens an `http://` or `https://` URL in the user's system browser through GPUI's `OpenInBrowser` handler.
    OpenExternalUrl { url: String },
    /// Sent by SvelteKit when an in-app provider sign-in finishes so an open GPUI draft refreshes its models.
    ProviderSignedIn,
    /// Retries the latest owner prompt on the active session after the opt-in US proxy is enabled.
    RetryRegionBlockedPrompt {
        #[serde(default)]
        session_id: Option<String>,
    },
    /// Sent by SvelteKit when providers are added, edited, removed, or re-keyed so an open GPUI draft reloads its agent list.
    ProvidersChanged,
    /// Sent by SvelteKit after the unified Project Setup modal creates/adds a project.
    ProjectCreated {
        project_id: String,
        // Carried in the SvelteKit IPC payload for contract parity; Desktop re-reads the authoritative record by `project_id`.
        #[serde(default)]
        #[allow(dead_code)]
        machine: String,
        #[serde(default)]
        #[allow(dead_code)]
        title: String,
    },
    /// Drives the native embedded browser host (`BrowserHost`) and receives a matching `browserResponse` reply.
    BrowserCommand {
        request_id: u64,
        command: BrowserCommand,
    },
}

/// Outbound GPUI -> SvelteKit events sent via `SharedWebView::push_hybrid_event`.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "type", rename_all = "camelCase")]
pub enum HybridHostEvent<'a> {
    /// Jumps SvelteKit directly to a Settings section (for example `"plugins"` for Providers).
    OpenSettings { section: &'a str },
    /// Tells SvelteKit the user clicked inside the native GPUI Chat pane so non-occluding popovers can dismiss.
    ChatFocused,
}

/// True only for plain `http://` and `https://` web addresses without control characters or whitespace.
/// Prevents SvelteKit IPC messages from launching arbitrary OS URL schemes (such as `file:` or `javascript:`).
pub(crate) fn is_allowed_external_url(url: &str) -> bool {
    crate::core::intents::open_url::is_web_page(url)
}
