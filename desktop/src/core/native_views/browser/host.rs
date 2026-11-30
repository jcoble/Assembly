//! Native embedded browser host (`Entity<BrowserHost>`) owning every browser workspace, child WebView tab,
//! element-picker poll task, and in-flight inspect/capture task on GPUI's UI thread.
//!
//! Called by `HybridFrame` (`desktop/src/features/shell/hybrid_frame.rs`) on `HybridIpcMessage::BrowserCommand`.
//! Calls `browser/surface.rs` for child WebView operations, `shared_webview.rs` to push responses/events and keep
//! the shell's `browser_hole` cutout synchronized, and GPUI's `OpenUrl` action for strict `http://`/`https://`
//! external opens. Picker/inspection/snapshot methods live in `browser/host_inspect.rs`.

use std::collections::HashMap;
use std::time::Duration;

use futures_channel::mpsc::{UnboundedSender, unbounded};
use gpui_kit::*;
use serde_json::json;

use super::host_state::{
    BrowserEventEmitter, BrowserTab, BrowserWorkspace, HybridBrowserEventEmitter, emit_err,
    emit_ok, stale_generation, unknown_tab, unknown_workspace,
};
use super::protocol::{
    BrowserBoundsInput, BrowserCommand, BrowserCommandError, BrowserErrorCode,
    BrowserNavigationInput, BrowserTabClosedEvent, BrowserTabInput, BrowserTabResult,
    BrowserTarget, BrowserViewportInput, BrowserWorkspaceTarget,
};
use super::surface::{BrowserSurfaceEvent, BrowserSurfaceFactory, WryBrowserSurfaceFactory};
use super::validation::{
    clamp_browser_bounds, effective_bounds, normalize_browser_url, title_from_url,
    validate_browser_viewport, validate_identity, validate_profile_id,
};

const INSPECT_TIMEOUT: Duration = Duration::from_millis(1500);
const SNAPSHOT_TIMEOUT: Duration = Duration::from_secs(5);

/// Manages all embedded browser workspaces and child WebView tabs for the hybrid desktop window.
pub struct BrowserHost {
    pub(super) workspaces: HashMap<String, BrowserWorkspace>,
    factory: Box<dyn BrowserSurfaceFactory>,
    pub(super) emitter: Box<dyn BrowserEventEmitter>,
    surface_events_tx: UnboundedSender<BrowserSurfaceEvent>,
    /// Drains asynchronous page-load and title events from child WebViews; dropped with `BrowserHost`.
    _surface_events: Task<()>,
    pub(super) next_picker_epoch: u64,
    pub(super) inspect_timeout: Duration,
    pub(super) snapshot_timeout: Duration,
}

impl BrowserHost {
    /// Creates the production `BrowserHost` backed by real `lb-wry` child WebViews and `SharedWebView` IPC.
    pub fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        Self::with_parts(
            Box::new(WryBrowserSurfaceFactory),
            Box::new(HybridBrowserEventEmitter),
            INSPECT_TIMEOUT,
            SNAPSHOT_TIMEOUT,
            window,
            cx,
        )
    }

    pub(super) fn with_parts(
        factory: Box<dyn BrowserSurfaceFactory>,
        emitter: Box<dyn BrowserEventEmitter>,
        inspect_timeout: Duration,
        snapshot_timeout: Duration,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) -> Self {
        let (surface_events_tx, mut rx) = unbounded::<BrowserSurfaceEvent>();
        let _surface_events = cx.spawn_in(window, async move |this, cx| {
            while let Ok(event) = rx.recv().await {
                let alive = this.update(cx, |host, cx| host.handle_surface_event(event, cx));
                if alive.is_err() {
                    return;
                }
            }
        });
        Self {
            workspaces: HashMap::new(),
            factory,
            emitter,
            surface_events_tx,
            _surface_events,
            next_picker_epoch: 0,
            inspect_timeout,
            snapshot_timeout,
        }
    }

    /// Dispatches one browser IPC command from SvelteKit and pushes a matching `browserResponse` event.
    pub fn handle_command(
        &mut self,
        request_id: u64,
        command: BrowserCommand,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) {
        match command {
            BrowserCommand::CreateTab(input) => {
                let result = self.create_tab(input, window, cx);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::SetTabBounds(input) => {
                let result = self.set_bounds(input, cx);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::SetTabViewport(input) => {
                let result = self.set_viewport(input, cx);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::ShowTab(target) => {
                let result = self.show_tab(target, cx);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::HideWorkspace(target) => {
                let result = self.hide_workspace(target, cx);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::CloseTab(target) => {
                let result = self.close_tab(target, cx);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::NavigateTab(input) => {
                let result = self.navigate_tab(input);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::ReloadTab(target) => {
                let result = self.reload_tab(target);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::GoBack(target) => {
                let result = self.go_back(target);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::GoForward(target) => {
                let result = self.go_forward(target);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::OpenDevtools(target) => {
                let result = self.open_devtools(target);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::OpenExternal(target) => {
                let result = self.open_external(target, window, cx);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::ArmElementPicker(input) => {
                let result = self.arm_picker(input, window, cx);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::CancelElementPicker(target) => {
                let result = self.cancel_picker(target);
                self.respond(request_id, result, cx);
            }
            BrowserCommand::InspectRect(input) => {
                self.inspect_rect(request_id, input, window, cx);
            }
            BrowserCommand::CaptureViewport(target) => {
                self.capture_viewport(request_id, target, window, cx);
            }
        }
    }

    /// Cancels all picker/inspect/capture tasks, closes every child browser WebView, and clears `browser_hole`.
    pub fn shutdown(&mut self, cx: &App) {
        for (_, mut workspace) in self.workspaces.drain() {
            for (_, mut tab) in workspace.tabs.drain() {
                tab.cancel_picker_state();
                tab.cancel_inflight_tasks(&*self.emitter, cx);
                let _ = tab.surface.close();
            }
        }
        self.emitter.set_browser_hole(None, cx);
    }

    pub(super) fn respond<T: serde::Serialize>(
        &self,
        request_id: u64,
        result: Result<T, BrowserCommandError>,
        cx: &App,
    ) {
        match result {
            Ok(value) => emit_ok(&*self.emitter, request_id, value, cx),
            Err(error) => emit_err(&*self.emitter, request_id, error, cx),
        }
    }

    fn create_tab(
        &mut self,
        input: BrowserTabInput,
        window: &mut Window,
        cx: &App,
    ) -> Result<BrowserTabResult, BrowserCommandError> {
        validate_identity(&input.workspace_id, "workspace")?;
        validate_identity(&input.tab_id, "tab")?;
        let url = normalize_browser_url(&input.url, true)?;
        let initial_bounds = input.bounds.map(clamp_browser_bounds).transpose()?;
        if let Some(viewport) = input.viewport.as_ref() {
            validate_browser_viewport(viewport)?;
        }
        if let Some(profile_id) = input.profile_id.as_deref() {
            validate_profile_id(profile_id)?;
        }
        if input.generation == 0 {
            return Err(BrowserCommandError::new(
                BrowserErrorCode::GenerationNotMonotonic,
                "Browser tab generation must be greater than zero",
            ));
        }

        if let Some(workspace) = self.workspaces.get(&input.workspace_id) {
            if let Some(existing) = workspace.tabs.get(&input.tab_id) {
                if existing.generation == input.generation
                    && existing.url == url.as_deref().unwrap_or_default()
                {
                    return Ok(BrowserTabResult {
                        tab_id: existing.tab_id.clone(),
                        generation: existing.generation,
                    });
                }
                return Err(BrowserCommandError::new(
                    BrowserErrorCode::IdentityMismatch,
                    "That browser tab already exists with a different generation or URL",
                ));
            }
            if input.generation <= workspace.last_generation {
                return Err(BrowserCommandError::new(
                    BrowserErrorCode::GenerationNotMonotonic,
                    "New browser tabs must advance the workspace generation",
                ));
            }
            if let (Some(req_profile), Some(bound_profile)) =
                (input.profile_id.as_deref(), workspace.profile_id.as_deref())
                && req_profile != bound_profile
            {
                return Err(BrowserCommandError::new(
                    BrowserErrorCode::InvalidProfile,
                    "That browser workspace is already bound to a different profile",
                ));
            }
        }

        let mut surface_input = input.clone();
        surface_input.bounds =
            initial_bounds.map(|bounds| effective_bounds(bounds, input.viewport.as_ref()));
        let mut surface = self.factory.create(
            &surface_input,
            url.as_deref(),
            self.surface_events_tx.clone(),
            window,
            cx,
        )?;
        self.hide_other_visible_tabs(None)?;
        surface.show()?;

        let workspace = self
            .workspaces
            .entry(input.workspace_id.clone())
            .or_insert_with(|| BrowserWorkspace {
                profile_id: input.profile_id.clone(),
                last_generation: 0,
                tabs: HashMap::new(),
            });
        workspace.last_generation = input.generation;
        workspace.tabs.insert(
            input.tab_id.clone(),
            BrowserTab {
                workspace_id: input.workspace_id,
                tab_id: input.tab_id.clone(),
                generation: input.generation,
                url: url.clone().unwrap_or_default(),
                title: title_from_url(url.as_deref()),
                can_go_back: false,
                can_go_forward: false,
                host_bounds: initial_bounds,
                viewport: input.viewport,
                visible: true,
                surface,
                picker: None,
                picker_task: None,
                inflight_tasks: HashMap::new(),
            },
        );
        self.sync_browser_hole(cx);
        Ok(BrowserTabResult {
            tab_id: input.tab_id,
            generation: input.generation,
        })
    }

    fn set_bounds(
        &mut self,
        input: BrowserBoundsInput,
        cx: &App,
    ) -> Result<(), BrowserCommandError> {
        let host_bounds = clamp_browser_bounds(input.bounds)?;
        let target = BrowserTarget {
            workspace_id: input.workspace_id,
            tab_id: input.tab_id,
            generation: input.generation,
        };
        let tab = self.require_tab_mut(&target)?;
        tab.host_bounds = Some(host_bounds);
        let applied = effective_bounds(host_bounds, tab.viewport.as_ref());
        tab.surface.set_bounds(applied)?;
        self.sync_browser_hole(cx);
        Ok(())
    }

    fn set_viewport(
        &mut self,
        input: BrowserViewportInput,
        cx: &App,
    ) -> Result<(), BrowserCommandError> {
        validate_browser_viewport(&input.viewport)?;
        let target = BrowserTarget {
            workspace_id: input.workspace_id,
            tab_id: input.tab_id,
            generation: input.generation,
        };
        let tab = self.require_tab_mut(&target)?;
        tab.viewport = Some(input.viewport);
        if let Some(host_bounds) = tab.host_bounds {
            let applied = effective_bounds(host_bounds, tab.viewport.as_ref());
            tab.surface.set_bounds(applied)?;
            self.sync_browser_hole(cx);
        }
        Ok(())
    }

    fn show_tab(&mut self, target: BrowserTarget, cx: &App) -> Result<(), BrowserCommandError> {
        validate_target_fields(&target)?;
        {
            let workspace = self
                .workspaces
                .get(&target.workspace_id)
                .ok_or_else(unknown_workspace)?;
            let current_gen = workspace
                .tabs
                .get(&target.tab_id)
                .ok_or_else(unknown_tab)?
                .generation;
            if current_gen != target.generation {
                return Err(stale_generation());
            }
        }
        self.hide_other_visible_tabs(Some((&target.workspace_id, &target.tab_id)))?;
        let tab = self
            .workspaces
            .get_mut(&target.workspace_id)
            .and_then(|ws| ws.tabs.get_mut(&target.tab_id))
            .ok_or_else(unknown_tab)?;
        tab.visible = true;
        tab.surface.show()?;
        self.sync_browser_hole(cx);
        Ok(())
    }

    /// Hides every visible or armed tab across all workspaces except `keep`, keeping at most one
    /// native browser view visible so `sync_browser_hole` is always deterministic.
    fn hide_other_visible_tabs(
        &mut self,
        keep: Option<(&str, &str)>,
    ) -> Result<(), BrowserCommandError> {
        for (ws_id, workspace) in self.workspaces.iter_mut() {
            for (tab_id, tab) in workspace.tabs.iter_mut() {
                if keep == Some((ws_id.as_str(), tab_id.as_str())) {
                    continue;
                }
                if tab.visible || tab.picker.is_some() || tab.picker_task.is_some() {
                    tab.cancel_picker_state();
                    tab.visible = false;
                    tab.surface.hide()?;
                }
            }
        }
        Ok(())
    }

    fn hide_workspace(
        &mut self,
        target: BrowserWorkspaceTarget,
        cx: &App,
    ) -> Result<(), BrowserCommandError> {
        validate_identity(&target.workspace_id, "workspace")?;
        if let Some(workspace) = self.workspaces.get_mut(&target.workspace_id) {
            for tab in workspace.tabs.values_mut() {
                tab.cancel_picker_state();
                tab.visible = false;
                tab.surface.hide()?;
            }
        }
        self.sync_browser_hole(cx);
        Ok(())
    }

    fn close_tab(&mut self, target: BrowserTarget, cx: &App) -> Result<(), BrowserCommandError> {
        validate_target_fields(&target)?;
        let workspace = self
            .workspaces
            .get_mut(&target.workspace_id)
            .ok_or_else(unknown_workspace)?;
        let current_gen = workspace
            .tabs
            .get(&target.tab_id)
            .ok_or_else(unknown_tab)?
            .generation;
        if current_gen != target.generation {
            return Err(stale_generation());
        }
        let Some(mut tab) = workspace.tabs.remove(&target.tab_id) else {
            return Err(unknown_tab());
        };
        tab.cancel_picker_state();
        tab.cancel_inflight_tasks(&*self.emitter, cx);
        tab.visible = false;
        let close_result = tab.surface.close();
        if workspace.tabs.is_empty() {
            self.workspaces.remove(&target.workspace_id);
        }
        self.sync_browser_hole(cx);
        self.emitter.push_event(
            json!({
                "type": "browserTabClosed",
                "event": BrowserTabClosedEvent {
                    workspace_id: target.workspace_id,
                    tab_id: target.tab_id,
                    generation: tab.generation,
                },
            }),
            cx,
        );
        close_result
    }

    fn navigate_tab(&mut self, input: BrowserNavigationInput) -> Result<(), BrowserCommandError> {
        let url = normalize_browser_url(&input.url, false)?.ok_or_else(|| {
            BrowserCommandError::new(
                BrowserErrorCode::InvalidUrl,
                "Browser navigation requires an http, https, or file address",
            )
        })?;
        validate_identity(&input.workspace_id, "workspace")?;
        validate_identity(&input.tab_id, "tab")?;
        let workspace = self
            .workspaces
            .get_mut(&input.workspace_id)
            .ok_or_else(unknown_workspace)?;
        let tab = workspace
            .tabs
            .get_mut(&input.tab_id)
            .ok_or_else(unknown_tab)?;
        if input.generation <= tab.generation {
            return Err(BrowserCommandError::new(
                BrowserErrorCode::GenerationNotMonotonic,
                "Navigation must advance the browser tab generation",
            ));
        }
        tab.cancel_picker_state();
        tab.surface.navigate(&url, input.generation)?;
        tab.generation = input.generation;
        workspace.last_generation = workspace.last_generation.max(input.generation);
        tab.url = url.clone();
        tab.title = title_from_url(Some(&url));
        tab.can_go_back = true;
        tab.can_go_forward = false;
        Ok(())
    }

    pub(super) fn sync_browser_hole(&self, cx: &App) {
        let active_hole = self
            .workspaces
            .values()
            .flat_map(|ws| ws.tabs.values())
            .find(|tab| tab.visible && tab.host_bounds.is_some())
            .and_then(BrowserTab::effective_rect);
        self.emitter.set_browser_hole(active_hole, cx);
    }

    pub(super) fn require_tab(
        &self,
        target: &BrowserTarget,
    ) -> Result<&BrowserTab, BrowserCommandError> {
        validate_target_fields(target)?;
        let workspace = self
            .workspaces
            .get(&target.workspace_id)
            .ok_or_else(unknown_workspace)?;
        let tab = workspace.tabs.get(&target.tab_id).ok_or_else(unknown_tab)?;
        if tab.generation != target.generation {
            return Err(stale_generation());
        }
        Ok(tab)
    }

    pub(super) fn require_tab_mut(
        &mut self,
        target: &BrowserTarget,
    ) -> Result<&mut BrowserTab, BrowserCommandError> {
        validate_target_fields(target)?;
        let workspace = self
            .workspaces
            .get_mut(&target.workspace_id)
            .ok_or_else(unknown_workspace)?;
        let tab = workspace
            .tabs
            .get_mut(&target.tab_id)
            .ok_or_else(unknown_tab)?;
        if tab.generation != target.generation {
            return Err(stale_generation());
        }
        Ok(tab)
    }

    #[cfg(test)]
    pub(super) fn live_tab_count(&self) -> usize {
        self.workspaces.values().map(|ws| ws.tabs.len()).sum()
    }

    #[cfg(test)]
    pub(super) fn has_active_picker(&self, workspace_id: &str, tab_id: &str) -> bool {
        self.workspaces
            .get(workspace_id)
            .and_then(|ws| ws.tabs.get(tab_id))
            .is_some_and(|tab| tab.picker.is_some() || tab.picker_task.is_some())
    }

    #[cfg(test)]
    pub(super) fn inflight_task_count(&self, workspace_id: &str, tab_id: &str) -> usize {
        self.workspaces
            .get(workspace_id)
            .and_then(|ws| ws.tabs.get(tab_id))
            .map_or(0, |tab| tab.inflight_tasks.len())
    }

    #[cfg(test)]
    pub(super) fn is_tab_visible(&self, workspace_id: &str, tab_id: &str) -> bool {
        self.workspaces
            .get(workspace_id)
            .and_then(|ws| ws.tabs.get(tab_id))
            .is_some_and(|tab| tab.visible)
    }
}

fn validate_target_fields(target: &BrowserTarget) -> Result<(), BrowserCommandError> {
    validate_identity(&target.workspace_id, "workspace")?;
    validate_identity(&target.tab_id, "tab")?;
    if target.generation == 0 {
        return Err(BrowserCommandError::new(
            BrowserErrorCode::StaleGeneration,
            "Browser target generation is missing",
        ));
    }
    Ok(())
}

#[cfg(test)]
#[path = "host_tests.rs"]
mod tests;

#[cfg(test)]
#[path = "host_regression_tests.rs"]
mod regression_tests;
