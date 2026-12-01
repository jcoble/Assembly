//! Top-level GPUIKit `Render` layout for `HybridFilesPane` inside `#native-files-slot`.
//!
//! Draws the compact toolbar, rounded `"Filter files"` input, inline create/rename bar, virtualized `uniform_list`
//! body with native `vertical_scrollbar`, empty/error states, and clamped path footer using Assembly's `Look` tokens.

use std::ops::Range;

use gpui_kit::assets::IconName;
use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::component::input::Input;
use gpui_kit::component::scroll::ScrollableElement as _;
use gpui_kit::component::{Icon, Sizable as _, h_flex, v_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use super::actions::InlineActionKind;
use super::pane::HybridFilesPane;
use crate::core::theme::look::Look;
use crate::core::theme::text::{TextRole, TextRoleExt as _};

const TOOLBAR_BTN: Pixels = px(24.0);
const FOOTER_HEIGHT: Pixels = px(22.0);

impl HybridFilesPane {
    fn render_toolbar(&self, look: Look, cx: &mut Context<Self>) -> impl IntoElement {
        let root_loaded = self.tree.is_root_loaded();
        let can_mutate = root_loaded && !self.is_read_only();
        let busy = self.is_busy();
        let has_target = self.target.rpc_session().is_some();

        h_flex()
            .flex_none()
            .h(px(32.0))
            .px_2()
            .gap_1()
            .items_center()
            .border_b_1()
            .border_color(look.hairline)
            .when(self.is_read_only(), |bar| {
                bar.child(
                    div()
                        .px_1p5()
                        .py_0p5()
                        .rounded(px(999.0))
                        .bg(look.card)
                        .border_1()
                        .border_color(look.line)
                        .text_role(TextRole::Meta, cx)
                        .text_color(look.text_3)
                        .child("Read-only"),
                )
            })
            .child(div().flex_1())
            .child(self.toolbar_icon_button(
                "hybrid-files-new-file",
                IconName::FilePlus,
                can_mutate,
                look,
                cx.listener(|pane, _, window, cx| {
                    pane.begin_inline_action(
                        InlineActionKind::CreateFile,
                        String::new(),
                        window,
                        cx,
                    );
                }),
            ))
            .child(self.toolbar_icon_button(
                "hybrid-files-new-folder",
                IconName::FolderPlus,
                can_mutate,
                look,
                cx.listener(|pane, _, window, cx| {
                    pane.begin_inline_action(
                        InlineActionKind::CreateFolder,
                        String::new(),
                        window,
                        cx,
                    );
                }),
            ))
            .child(self.toolbar_icon_button(
                "hybrid-files-sort",
                if self.descending {
                    IconName::ArrowUpZA
                } else {
                    IconName::ArrowDownAZ
                },
                has_target,
                look,
                cx.listener(|pane, _, _, cx| pane.toggle_sort(cx)),
            ))
            .child(self.toolbar_icon_button(
                "hybrid-files-excluded",
                if self.include_excluded {
                    IconName::EyeOff
                } else {
                    IconName::Eye
                },
                has_target,
                look,
                cx.listener(|pane, _, _, cx| pane.toggle_excluded(cx)),
            ))
            .child(if busy {
                self.toolbar_icon_button(
                    "hybrid-files-stop",
                    IconName::Square,
                    true,
                    look,
                    cx.listener(|pane, _, _, cx| pane.stop_loading(cx)),
                )
            } else {
                self.toolbar_icon_button(
                    "hybrid-files-refresh",
                    IconName::RefreshCw,
                    has_target,
                    look,
                    cx.listener(|pane, _, _, cx| pane.refresh_keeping_state(cx)),
                )
            })
    }

    fn toolbar_icon_button(
        &self,
        id: &'static str,
        icon: IconName,
        enabled: bool,
        look: Look,
        on_click: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
    ) -> Stateful<Div> {
        h_flex()
            .id(id)
            .w(TOOLBAR_BTN)
            .h(TOOLBAR_BTN)
            .items_center()
            .justify_center()
            .rounded(px(6.0))
            .text_color(if enabled { look.text_2 } else { look.text_3 })
            .when(!enabled, |btn| btn.opacity(0.42))
            .when(enabled, |btn| {
                btn.cursor_pointer()
                    .hover(|btn| btn.bg(look.fill_hover).text_color(look.text_1))
                    .on_click(on_click)
            })
            .child(Icon::new(icon).size(px(14.0)))
    }

    fn render_filter_bar(&self, look: Look) -> impl IntoElement {
        div().flex_none().px_2().py_1p5().child(
            Input::new(&self.search.input)
                .small()
                .cleanable(true)
                .prefix(
                    Icon::new(IconName::Search)
                        .size(px(13.0))
                        .text_color(look.text_3),
                ),
        )
    }

    fn render_inline_action(&self, look: Look, cx: &mut Context<Self>) -> Option<AnyElement> {
        let action = self.inline_action.as_ref()?;
        let busy = action.busy;
        let heading = if action.target_path.is_empty() {
            action.kind.label().to_string()
        } else {
            format!("{} — {}", action.kind.label(), action.target_path)
        };
        let error = action.error.clone();
        Some(
            v_flex()
                .flex_none()
                .px_2()
                .py_1p5()
                .gap_1()
                .bg(look.card)
                .border_y_1()
                .border_color(look.line)
                .on_key_down(cx.listener(|pane, event: &KeyDownEvent, window, cx| {
                    if event.keystroke.key == "escape" {
                        pane.cancel_inline_action(window, cx);
                        cx.stop_propagation();
                    }
                }))
                .child(
                    h_flex()
                        .items_center()
                        .justify_between()
                        .gap_1()
                        .child(
                            div()
                                .min_w_0()
                                .overflow_hidden()
                                .text_ellipsis()
                                .whitespace_nowrap()
                                .text_role(TextRole::Meta, cx)
                                .text_color(look.text_2)
                                .child(heading),
                        )
                        .child(
                            h_flex()
                                .flex_none()
                                .gap_1()
                                .child(
                                    div()
                                        .id("hybrid-files-inline-confirm")
                                        .w(px(20.0))
                                        .h(px(20.0))
                                        .flex()
                                        .items_center()
                                        .justify_center()
                                        .rounded(px(4.0))
                                        .cursor_pointer()
                                        .text_color(look.ready)
                                        .hover(|el| el.bg(look.fill_hover))
                                        .on_click(cx.listener(|pane, _, window, cx| {
                                            pane.commit_inline_action(window, cx);
                                        }))
                                        .child(Icon::new(IconName::Check).size(px(13.0))),
                                )
                                .child(
                                    div()
                                        .id("hybrid-files-inline-cancel")
                                        .w(px(20.0))
                                        .h(px(20.0))
                                        .flex()
                                        .items_center()
                                        .justify_center()
                                        .rounded(px(4.0))
                                        .cursor_pointer()
                                        .text_color(look.text_3)
                                        .hover(|el| el.bg(look.fill_hover).text_color(look.text_1))
                                        .on_click(cx.listener(|pane, _, window, cx| {
                                            pane.cancel_inline_action(window, cx);
                                        }))
                                        .child(Icon::new(IconName::X).size(px(13.0))),
                                ),
                        ),
                )
                .child(Input::new(&action.input).small().disabled(busy))
                .children(error.map(|msg| {
                    div()
                        .text_role(TextRole::Meta, cx)
                        .text_color(look.problem)
                        .child(msg)
                }))
                .into_any_element(),
        )
    }

    fn render_body(&self, look: Look, cx: &mut Context<Self>) -> AnyElement {
        if self.target.rpc_session().is_none() {
            return empty_message("Select a session to browse its files.", look.text_3, cx);
        }
        if self.unmaterialized {
            return empty_message(
                "This session's folder is created on its first message.",
                look.text_3,
                cx,
            );
        }
        if self.search.is_active() {
            if let Some(error) = &self.search.error {
                return empty_message(error, look.problem, cx);
            }
            if self.search.loading && self.search.matches.is_empty() {
                return empty_message("Searching…", look.text_3, cx);
            }
            if self.search.matches.is_empty() {
                return empty_message(
                    &format!("No files matching \u{201c}{}\u{201d}.", self.search.query),
                    look.text_3,
                    cx,
                );
            }
            let total =
                self.search.matches.len() + usize::from(self.search.next_search_id.is_some());
            return div()
                .relative()
                .flex_1()
                .min_h_0()
                .overflow_hidden()
                .child(
                    uniform_list(
                        "hybrid-files-search-list",
                        total,
                        cx.processor(move |pane, range: Range<usize>, _window, cx| {
                            let look = Look::of(cx);
                            range
                                .map(|ix| pane.render_search_row(ix, look, cx))
                                .collect()
                        }),
                    )
                    .track_scroll(&self.search_list)
                    .size_full()
                    .py_1(),
                )
                .vertical_scrollbar(&self.search_list)
                .into_any_element();
        }
        if let Some(error) = self.tree.root_error() {
            return v_flex()
                .flex_1()
                .px_3()
                .py_3()
                .gap_2()
                .child(
                    div()
                        .text_role(TextRole::Body, cx)
                        .text_color(look.problem)
                        .child(error.to_string()),
                )
                .child(
                    Button::new("hybrid-files-retry")
                        .ghost()
                        .compact()
                        .label("Retry")
                        .on_click(cx.listener(|pane, _, _, cx| pane.refresh_keeping_state(cx))),
                )
                .into_any_element();
        }
        if self.tree.is_root_empty() {
            return empty_message("This folder is empty.", look.text_3, cx);
        }

        let row_count = self.tree.hybrid_rows().len();
        div()
            .relative()
            .flex_1()
            .min_h_0()
            .overflow_hidden()
            // Right-clicking empty space below rows opens the root context menu (New File, New Folder, Paste, Refresh).
            .on_mouse_down(
                MouseButton::Right,
                cx.listener(|pane, event: &MouseDownEvent, _, cx| {
                    pane.emit_context_menu(event.position, String::new(), true, cx);
                }),
            )
            .child(
                uniform_list(
                    "hybrid-files-tree",
                    row_count,
                    cx.processor(|pane, range: Range<usize>, _window, cx| {
                        let look = Look::of(cx);
                        let pane_ref = &*pane;
                        pane_ref
                            .tree
                            .hybrid_rows()
                            .into_iter()
                            .enumerate()
                            .skip(range.start)
                            .take(range.len())
                            .map(|(ix, row)| pane_ref.render_tree_row(row, ix, look, cx))
                            .collect()
                    }),
                )
                .track_scroll(&self.list)
                .size_full()
                .py_1(),
            )
            .vertical_scrollbar(&self.list)
            .into_any_element()
    }

    fn render_footer(&self, look: Look, cx: &App) -> impl IntoElement {
        let shown = self
            .hovered_path
            .as_deref()
            .or(self.selected.as_deref())
            .unwrap_or("");
        h_flex()
            .flex_none()
            .h(FOOTER_HEIGHT)
            .px_2p5()
            .items_center()
            .border_t_1()
            .border_color(look.hairline)
            .bg(look.inset)
            .child(
                div()
                    .min_w_0()
                    .flex_1()
                    .overflow_hidden()
                    .text_ellipsis()
                    .whitespace_nowrap()
                    .text_role(TextRole::Meta, cx)
                    .text_color(look.text_3)
                    .child(shown.to_string()),
            )
    }
}

fn empty_message(text: &str, color: Hsla, cx: &App) -> AnyElement {
    div()
        .flex_1()
        .px_3()
        .py_3()
        .text_role(TextRole::Body, cx)
        .text_color(color)
        .child(text.to_string())
        .into_any_element()
}

impl Render for HybridFilesPane {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let look = Look::of(cx);
        v_flex()
            .id("hybrid-files-pane")
            .track_focus(&self.focus)
            .on_key_down(cx.listener(Self::key_down))
            .size_full()
            .min_h_0()
            .bg(look.tile)
            .text_color(look.text_1)
            .child(self.render_toolbar(look, cx))
            .when(
                self.target.rpc_session().is_some() && !self.unmaterialized,
                |pane| pane.child(self.render_filter_bar(look)),
            )
            .children(self.render_inline_action(look, cx))
            .children(self.action_error.clone().map(|error| {
                h_flex()
                    .flex_none()
                    .px_2p5()
                    .py_1()
                    .gap_1()
                    .items_center()
                    .border_b_1()
                    .border_color(look.hairline)
                    .child(
                        div()
                            .min_w_0()
                            .flex_1()
                            .text_role(TextRole::Meta, cx)
                            .text_color(look.problem)
                            .child(error),
                    )
                    .child(
                        div()
                            .id("hybrid-files-dismiss-error")
                            .cursor_pointer()
                            .text_color(look.text_3)
                            .on_click(cx.listener(|pane, _, _, cx| {
                                pane.action_error = None;
                                cx.notify();
                            }))
                            .child(Icon::new(IconName::X).size(px(12.0))),
                    )
            }))
            .child(self.render_body(look, cx))
            .child(self.render_footer(look, cx))
    }
}
