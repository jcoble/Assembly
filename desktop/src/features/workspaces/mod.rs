//! One desktop workspace coordinator and its explicit draft-loss guard.
pub mod drafts_guard;
pub mod workspace_coordinator;

mod legacy_migration;

mod center_tabs;

mod center_tabs_capture;

mod legacy_layout;

mod top_tabs_codec;

mod drawer_codec;
/// Called once after the concrete Chat/Changes/History/PR panel factories register, before any window selection.
pub fn init(cx: &mut gpui_kit::App) -> Result<(), String> {
    crate::features::session::view::session_pane::SessionPane::register_workspace(cx)?;
    crate::core::state::workspace_panes::WorkspacePanes::register(
        Box::new(top_tabs_codec::TopTabsCodec),
        cx,
    )?;
    crate::core::state::workspace_panes::WorkspacePanes::register(
        Box::new(drawer_codec::DrawerCodec),
        cx,
    )?;
    crate::core::state::workspace_panes::WorkspacePanes::register(
        Box::new(crate::features::source_control::open_another_project::ViewedProjectCodec),
        cx,
    )?;
    crate::features::source_control::source_control_pane::SourceControlPane::register_workspace(
        cx,
    )?;
    workspace_coordinator::WorkspaceCoordinator::init(cx);
    Ok(())
}

/// Shared dock layout fixture for workspace codec unit tests after legacy shell removal.
#[cfg(test)]
fn test_dock_state() -> gpui_kit::component::dock::DockAreaState {
    use gpui_kit::component::dock::{
        DockAreaState, DockPlacement, DockState, PanelInfo, PanelState,
    };
    let tabs = |panes: &[&str]| PanelState {
        panel_name: "TabPanel".into(),
        children: panes.iter().map(|&pane| PanelState::new(pane)).collect(),
        info: PanelInfo::tabs(0),
    };
    DockAreaState {
        version: Some(2),
        center: tabs(&["Chat"]),
        right_dock: Some(DockState::new(
            tabs(&["Source control", "Run"]),
            DockPlacement::Right,
            gpui_kit::px(340.),
            false,
        )),
        ..Default::default()
    }
}
