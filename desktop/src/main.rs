//! Assembly's window in GPUI (GPUI Kit). It starts the .NET backend and opens the single `HybridFrame`
//! window (SvelteKit workbench over native GPUIKit Chat, Files, and Browser views) over one socket.

#[allow(dead_code)]
#[path = "components/activity/mod.rs"]
mod activity;
mod core;
mod features;
mod components {
    pub use crate::core::ui::three_line_row;
    #[path = "chip_button.rs"]
    pub mod chip_button;
    #[path = "picker_pill.rs"]
    pub mod picker_pill;
    #[path = "quiet_button.rs"]
    pub mod quiet_button;
    #[path = "scroll_box.rs"]
    pub mod scroll_box;
}
#[path = "components/hinted_item/mod.rs"]
mod hinted_item;
#[allow(dead_code)]
#[path = "components/inline_field/mod.rs"]
mod inline_field;
#[path = "components/notice_strip/mod.rs"]
mod notice_strip;
#[path = "components/open_project/mod.rs"]
mod open_project_component;
#[path = "components/section_card.rs"]
mod section_card;

use std::cell::OnceCell;
use std::ffi::OsString;
use std::path::PathBuf;
use std::rc::Rc;

use gpui_kit::*;

use crate::core::backend::backend_config::{self, BackendConfig};
use crate::core::backend::launcher::Launcher;
use crate::core::navigation::external_urls::ExternalUrls;
use crate::core::socket::client::SocketClient;
use crate::core::socket::endpoint::Endpoint;
use crate::core::state::machines::Machines;
use crate::core::state::preferences::Preferences;
use crate::core::state::selected_session::SelectedSession;
use crate::core::state::sessions::Sessions;
use crate::core::theme::{self, theme_id::ThemeId};
use crate::core::window_root::WindowRoot;

fn main() {
    // On macOS GPUI's default keeps the app running with no window open.
    let external_urls = ExternalUrls::new();
    let app = gpui_kit::application()
        // The kit's icons, such as the dock toggles, and the window's own; without them every icon draws blank.
        .with_assets(crate::core::assets::AppAssets)
        .with_quit_mode(QuitMode::LastWindowClosed);
    // Registered before the app runs, since the link that launched it arrives right away.
    let receiver = external_urls.clone();
    app.on_open_urls(move |urls| receiver.receive(urls));
    app.run(move |cx| {
        gpui_kit::init(cx);
        crate::core::socket::picture_client::register(cx);
        inline_field::init(cx);
        SelectedSession::init(cx);
        features::session::context::live_facts::LiveFacts::init(cx);
        Preferences::init(cx);
        features::session::view::session_pane::SessionPane::register(cx);
        features::sessions::sessions_pane::SessionsPane::register(cx);
        features::files::files_pane::FilesPane::register(cx);
        features::files::search_pane::SearchPane::register(cx);
        features::files::file_view::FileView::register(cx);
        features::session::context::context_pane::ContextPane::register(cx);
        features::sessions::history::history_pane::HistoryPane::register(cx);
        features::source_control::source_control_pane::SourceControlPane::register(cx);
        features::source_control::history_pane::HistoryPane::register(cx);
        features::source_control::pull_requests::pr_pane::PrPane::register(cx);
        features::shell::hybrid_frame::HybridFrame::register(cx);
        features::worktrees::worktrees_pane::WorktreesPane::register(cx);
        features::changes::changes_pane::ChangesPane::register(cx);
        cx.set_app_identity("dev.jcoble.assembly", "Assembly");
        core::native_views::app_icon::apply_app_icon();
        let engine = core::engine::EngineFeed::global(cx);
        features::board::owner_notify::OwnerNotify::start(engine, cx);
        features::terminal::terminal_pane::TerminalPane::register(cx);
        features::tasks::tasks_pane::TasksPane::register(cx);
        features::workspaces::init(cx)
            .expect("one workspace registry after concrete pane registration");
        start_backend(cx);
        core::navigation::open_url_handler::register(cx);
        features::meter::start_if_on(cx);
        // The window opens once the theme files have loaded, already in its theme.
        let themes = resolve_themes_dir(
            std::env::var_os("ASSEMBLY_THEMES_DIR"),
            packaged_resources(),
        );
        theme::init(themes, cx, move |cx| {
            let options = features::shell::hybrid_frame::window_options();
            gpui_kit::open_window(options, cx, |window, cx| {
                theme::set(ThemeId::DEFAULT, window, cx);
                features::workspaces::drafts_guard::guard_close(window, cx);
                let content: AnyView = cx
                    .new(|cx| features::shell::hybrid_frame::HybridFrame::new(window, cx))
                    .into();
                cx.new(|cx| WindowRoot::new(content, window, cx))
            })
            .expect("open the window");
            features::remote_install::updates::acknowledge_app_started(cx);
            Launcher::tell_if_update_finishing(cx);
            cx.activate(true);
            external_urls.start(core::navigation::deep_links::handle_route, cx);
        });
    });
}

/// The packaged app's `Contents/Resources`; none when running from a checkout.
fn packaged_resources() -> Option<PathBuf> {
    backend_config::packaged_resources(&std::env::current_exe().ok()?)
}

/// Chooses the themes directory: `ASSEMBLY_THEMES_DIR` when set and non-empty (so a cached binary
/// reads themes from the current worktree), else the packaged app's bundled themes, else the
/// compile-time checkout path.
fn resolve_themes_dir(override_dir: Option<OsString>, packaged: Option<PathBuf>) -> PathBuf {
    override_dir
        .filter(|dir| !dir.is_empty())
        .map(PathBuf::from)
        .or_else(|| packaged.map(|resources| resources.join("themes")))
        .unwrap_or_else(|| theme::THEMES_DIR.into())
}

/// Starts the backend from `ASSEMBLY_BACKEND_DIR`, the packaged app's backend, or the `backend` folder beside the
/// program, and the socket client on its first ready line. Without a backend the window still opens, and the error
/// says what's missing.
fn start_backend(cx: &mut App) {
    let socket = Rc::new(OnceCell::<Entity<SocketClient>>::new());
    let backend = std::env::var_os("ASSEMBLY_BACKEND_DIR")
        .map(PathBuf::from)
        .or_else(|| packaged_resources().map(|resources| resources.join("backend")))
        .or_else(|| {
            let program = std::env::current_exe().ok()?;
            Some(program.parent()?.join("backend"))
        });
    let remote = std::env::var("ASSEMBLY_REMOTE")
        .ok()
        .filter(|remote| !remote.is_empty());
    match backend
        .ok_or("no backend folder".to_string())
        .and_then(|dir| BackendConfig::read(&dir, remote))
    {
        Ok(config) => Launcher::start(
            config,
            move |port, token, cx| {
                let endpoint = Endpoint { port, token };
                crate::core::native_views::shared_webview::SharedWebView::set_backend(
                    endpoint.clone(),
                    cx,
                );
                match socket.get() {
                    Some(client) => {
                        if let Some(bulk) = SocketClient::try_bulk(cx) {
                            bulk.read(cx).reconnect(endpoint.clone());
                        }
                        if let Some(terminal) = SocketClient::try_terminal(cx) {
                            terminal.read(cx).reconnect(endpoint.clone());
                        }
                        client.read(cx).reconnect(endpoint)
                    }
                    None => {
                        let client = SocketClient::start(endpoint.clone(), cx);
                        SocketClient::start_bulk(endpoint.clone(), cx);
                        SocketClient::start_terminal(endpoint, cx);
                        _ = socket.set(client);
                        Sessions::start(cx);
                        Machines::start(cx);
                        features::remote_install::updates::watch_app_lifecycle(cx);
                        Preferences::start(cx);
                    }
                }
            },
            |_| {},
            cx,
        ),
        Err(error) => eprintln!("no backend: {error}"),
    }
}

#[cfg(test)]
mod tests {
    use std::ffi::OsString;
    use std::path::PathBuf;

    use super::resolve_themes_dir;
    use crate::core::theme;

    #[test]
    fn resolve_themes_dir_prefers_env_override_then_packaged_then_compile_time_default() {
        assert_eq!(
            resolve_themes_dir(
                Some(OsString::from("/worktree/desktop/themes")),
                Some(PathBuf::from(
                    "/Applications/Assembly.app/Contents/Resources"
                )),
            ),
            PathBuf::from("/worktree/desktop/themes")
        );
        assert_eq!(
            resolve_themes_dir(
                Some(OsString::new()),
                Some(PathBuf::from(
                    "/Applications/Assembly.app/Contents/Resources"
                )),
            ),
            PathBuf::from("/Applications/Assembly.app/Contents/Resources/themes")
        );
        assert_eq!(
            resolve_themes_dir(None, None),
            PathBuf::from(theme::THEMES_DIR)
        );
    }
}
