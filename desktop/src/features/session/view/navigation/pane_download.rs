//! Remote history download progress UI (pre-20% centered progress bar, post-20% compact top strip)
//! and the offline cached read-only footer with its reconnect button.

use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::component::{ActiveTheme as _, Disableable as _, h_flex};
use gpui_kit::*;

use super::SessionPane;
use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::features::session::client::session_client::{CallError, HistoryDownloadUpdate};

impl SessionPane {
    /// Asks the backend to reconnect the offline machine behind this cached session (`machines/connect`).
    /// Once reachable, `pane_machine.rs` automatically upgrades the pane to the live writable session.
    pub(super) fn connect_offline_machine(&mut self, cx: &mut Context<Self>) {
        if self._connect_task.is_some() {
            return;
        }
        let Some(machine) = self
            .row_source
            .as_ref()
            .and_then(|source| source.route_machine.clone())
        else {
            return;
        };
        let call = self.client.call(
            "machines",
            "connect",
            serde_json::json!({ "machine": machine }),
            None,
            cx,
        );
        self._connect_task = Some(cx.spawn(async move |pane, cx| {
            let result = call.await;
            let _ = pane.update(cx, |pane, cx| {
                pane._connect_task = None;
                if let Err(error) = result
                    && !matches!(error, CallError::Aborted)
                {
                    pane.status =
                        format!("Couldn't connect to {machine}: {}", error.reason()).into();
                }
                cx.notify();
            });
        }));
        cx.notify();
    }

    /// Centered progress bar shown before a newly cached remote session reaches its 20% readiness threshold.
    pub(super) fn render_initial_download(
        &self,
        progress: HistoryDownloadUpdate,
        cx: &App,
    ) -> AnyElement {
        let percent = progress.percent();
        let fraction = (percent as f32 / 100.0).clamp(0.0, 1.0);
        let heading = if progress.phase == "paused" {
            "History download paused — reconnecting…"
        } else {
            "Downloading session history…"
        };
        let detail = if progress.total_bytes > 0 {
            format!(
                "{} of {} · Opens at 20%",
                format_bytes(progress.covered_bytes),
                format_bytes(progress.total_bytes)
            )
        } else {
            "Checking remote session size…".into()
        };
        let route = if progress.route_machine.is_empty() {
            "Remote".to_string()
        } else {
            progress.route_machine
        };
        div()
            .size_full()
            .flex()
            .flex_col()
            .child(self.header.clone())
            .child(
                div()
                    .flex_1()
                    .min_h_0()
                    .flex()
                    .items_center()
                    .justify_center()
                    .px_6()
                    .child(
                        div()
                            .w(px(360.))
                            .max_w_full()
                            .flex()
                            .flex_col()
                            .gap_2()
                            .p_5()
                            .rounded(px(10.))
                            .border_1()
                            .border_color(cx.theme().border)
                            .bg(cx.theme().secondary.opacity(0.35))
                            .child(
                                h_flex()
                                    .justify_between()
                                    .items_center()
                                    .child(
                                        div()
                                            .text_role(TextRole::Body, cx)
                                            .text_color(cx.theme().foreground)
                                            .child(heading),
                                    )
                                    .child(
                                        div()
                                            .text_role(TextRole::Meta, cx)
                                            .text_color(cx.theme().muted_foreground)
                                            .child(format!("{percent}%")),
                                    ),
                            )
                            .child(
                                div()
                                    .w_full()
                                    .h(px(6.))
                                    .rounded_full()
                                    .overflow_hidden()
                                    .bg(cx.theme().secondary)
                                    .child(
                                        div()
                                            .h_full()
                                            .w(relative(fraction))
                                            .rounded_full()
                                            .bg(cx.theme().primary),
                                    ),
                            )
                            .child(
                                h_flex()
                                    .justify_between()
                                    .items_center()
                                    .text_role(TextRole::Meta, cx)
                                    .text_color(cx.theme().muted_foreground)
                                    .child(route)
                                    .child(detail),
                            ),
                    ),
            )
            .into_any_element()
    }

    /// Compact top progress strip shown while the remaining 20% → 100% remote history caches in the background.
    pub(super) fn render_download_strip(progress: HistoryDownloadUpdate, cx: &App) -> AnyElement {
        let percent = progress.percent();
        let fraction = (percent as f32 / 100.0).clamp(0.0, 1.0);
        let label = if progress.phase == "paused" {
            format!(
                "History download paused ({percent}%) — will resume when {} reconnects",
                if progress.route_machine.is_empty() {
                    "remote"
                } else {
                    &progress.route_machine
                }
            )
        } else if progress.total_bytes > 0 {
            format!(
                "Downloading earlier messages · {percent}% ({} / {})",
                format_bytes(progress.covered_bytes),
                format_bytes(progress.total_bytes)
            )
        } else {
            format!("Downloading earlier messages · {percent}%")
        };
        h_flex()
            .px_4()
            .py_1p5()
            .gap_3()
            .items_center()
            .justify_between()
            .border_b_1()
            .border_color(cx.theme().border)
            .bg(cx.theme().secondary.opacity(0.35))
            .child(
                div()
                    .min_w_0()
                    .flex_1()
                    .truncate()
                    .text_role(TextRole::Meta, cx)
                    .text_color(cx.theme().muted_foreground)
                    .child(label),
            )
            .child(
                div()
                    .w(px(120.))
                    .h(px(4.))
                    .rounded_full()
                    .overflow_hidden()
                    .bg(cx.theme().secondary)
                    .child(
                        div()
                            .h_full()
                            .w(relative(fraction))
                            .rounded_full()
                            .bg(cx.theme().primary),
                    ),
            )
            .into_any_element()
    }

    /// Read-only bottom bar shown in place of the composer when viewing an offline cached remote session.
    pub(super) fn render_offline_cached_footer(
        &self,
        machine: String,
        cx: &mut Context<Self>,
    ) -> AnyElement {
        let connecting = self._connect_task.is_some();
        let label = if connecting {
            format!("Connecting to {machine}…")
        } else {
            format!("{machine} is offline — viewing cached history (read-only)")
        };
        let button_label = if connecting {
            "Connecting…"
        } else {
            "Connect"
        };
        h_flex()
            .px_4()
            .py_3()
            .gap_3()
            .items_center()
            .justify_between()
            .border_t_1()
            .border_color(cx.theme().border)
            .bg(cx.theme().secondary.opacity(0.35))
            .child(
                div()
                    .min_w_0()
                    .flex_1()
                    .text_role(TextRole::Meta, cx)
                    .text_color(cx.theme().muted_foreground)
                    .child(label),
            )
            .child(
                Button::new("connect-offline-remote")
                    .primary()
                    .compact()
                    .disabled(connecting)
                    .label(button_label)
                    .on_click(cx.listener(|pane, _, _, cx| {
                        pane.connect_offline_machine(cx);
                    })),
            )
            .into_any_element()
    }
}

fn format_bytes(bytes: i64) -> String {
    let bytes = bytes.max(0) as f64;
    if bytes >= 1024.0 * 1024.0 {
        format!("{:.1} MB", bytes / (1024.0 * 1024.0))
    } else if bytes >= 1024.0 {
        format!("{:.0} KB", bytes / 1024.0)
    } else {
        format!("{:.0} B", bytes)
    }
}
