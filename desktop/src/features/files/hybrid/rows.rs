//! Individual virtualized tree and search row rendering for `HybridFilesPane`.
//!
//! Uses `file_look` for crisp language/file-type icons without mounting GPUI tooltips (the clamped path footer in
//! `render.rs` displays the full relative path cleanly inside `#native-files-slot`).

use gpui_kit::assets::IconName;
use gpui_kit::component::{ActiveTheme as _, Icon, h_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use super::pane::HybridFilesPane;
use crate::core::theme::look::Look;
use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::core::ui::file_icon::{Tone, file_look};
use crate::features::files::file_tree::HybridRow;

/// Fixed logical row height so `uniform_list` virtualizes thousands of files in O(1).
pub const ROW_HEIGHT: Pixels = px(26.0);
const INDENT: Pixels = px(14.0);

impl HybridFilesPane {
    pub(super) fn render_tree_row(
        &self,
        row: HybridRow<'_>,
        ix: usize,
        look: Look,
        cx: &mut Context<Self>,
    ) -> AnyElement {
        let line = |depth: usize| {
            h_flex()
                .h(ROW_HEIGHT)
                .pl(px(8.0) + INDENT * depth as f32)
                .pr_2()
                .gap_1p5()
                .items_center()
                .text_role(TextRole::Body, cx)
                .whitespace_nowrap()
                .overflow_hidden()
        };
        match row {
            HybridRow::Entry { entry, depth, open } => {
                let picked = self.selected.as_deref() == Some(entry.path.as_str());
                let path = entry.path.clone();
                let hover_path = path.clone();
                let menu_path = path.clone();
                let is_directory = entry.is_directory;
                let (icon_name, icon_color) = if is_directory {
                    (
                        if open {
                            IconName::FolderOpen
                        } else {
                            IconName::Folder
                        },
                        look.text_3,
                    )
                } else {
                    let info = file_look(&entry.name);
                    (info.glyph.icon(), file_tone_color(info.tone, look, cx))
                };

                line(depth)
                    .id(("hybrid-file-row", ix))
                    .mx_1()
                    .rounded(px(6.0))
                    .cursor_pointer()
                    .text_color(if entry.excluded {
                        look.text_3
                    } else {
                        look.text_1
                    })
                    .when(picked, |el| el.bg(look.fill_selected))
                    .when(!picked, |el| el.hover(|el| el.bg(look.fill_hover)))
                    .child(div().w(px(12.0)).flex_none().when(is_directory, |slot| {
                        slot.child(
                            Icon::new(if open {
                                IconName::ChevronDown
                            } else {
                                IconName::ChevronRight
                            })
                            .size(px(12.0))
                            .text_color(look.text_3),
                        )
                    }))
                    .child(Icon::new(icon_name).size(px(14.0)).flex_none().text_color(
                        if entry.excluded {
                            look.text_3
                        } else {
                            icon_color
                        },
                    ))
                    .child(
                        div()
                            .min_w_0()
                            .flex_1()
                            .overflow_hidden()
                            .text_ellipsis()
                            .child(entry.name.clone()),
                    )
                    .on_hover(cx.listener(move |pane, hovered: &bool, _, cx| {
                        if *hovered {
                            if pane.hovered_path.as_deref() != Some(hover_path.as_str()) {
                                pane.hovered_path = Some(hover_path.clone());
                                cx.notify();
                            }
                        } else if pane.hovered_path.as_deref() == Some(hover_path.as_str()) {
                            pane.hovered_path = None;
                            cx.notify();
                        }
                    }))
                    .on_mouse_down(
                        MouseButton::Right,
                        cx.listener(move |pane, event: &MouseDownEvent, _, cx| {
                            cx.stop_propagation();
                            pane.set_selected(Some(menu_path.clone()), cx);
                            pane.emit_context_menu(
                                event.position,
                                menu_path.clone(),
                                is_directory,
                                cx,
                            );
                            cx.notify();
                        }),
                    )
                    .on_click(cx.listener(move |pane, event: &ClickEvent, window, cx| {
                        pane.clicked_row(
                            path.clone(),
                            is_directory,
                            event.click_count(),
                            window,
                            cx,
                        );
                    }))
                    .into_any_element()
            }
            HybridRow::Empty { depth } => line(depth)
                .text_role(TextRole::Meta, cx)
                .text_color(look.text_3)
                .child("Empty folder")
                .into_any_element(),
            HybridRow::Loading { depth } => line(depth)
                .text_role(TextRole::Meta, cx)
                .text_color(look.text_3)
                .child("Loading…")
                .into_any_element(),
            HybridRow::Failed { depth, message } => line(depth)
                .text_role(TextRole::Meta, cx)
                .text_color(look.problem)
                .child(
                    div()
                        .min_w_0()
                        .overflow_hidden()
                        .text_ellipsis()
                        .child(message.to_string()),
                )
                .into_any_element(),
            HybridRow::Truncated { depth, dir } => {
                let dir = dir.to_owned();
                line(depth)
                    .id(("hybrid-file-more", ix))
                    .mx_1()
                    .rounded(px(6.0))
                    .cursor_pointer()
                    .text_role(TextRole::Meta, cx)
                    .text_color(look.link)
                    .hover(|el| el.bg(look.fill_hover))
                    .child("Load more…")
                    .on_click(cx.listener(move |pane, _, _, cx| pane.load_more_dir(&dir, cx)))
                    .into_any_element()
            }
        }
    }

    pub(super) fn render_search_row(
        &self,
        ix: usize,
        look: Look,
        cx: &mut Context<Self>,
    ) -> AnyElement {
        if ix == self.search.matches.len() {
            return h_flex()
                .id("hybrid-files-search-more")
                .h(ROW_HEIGHT)
                .mx_1()
                .px_2()
                .items_center()
                .rounded(px(6.0))
                .cursor_pointer()
                .text_role(TextRole::Meta, cx)
                .text_color(look.link)
                .hover(|el| el.bg(look.fill_hover))
                .child(if self.search.loading {
                    "Loading more…"
                } else {
                    "Load more…"
                })
                .on_click(cx.listener(|pane, _, _, cx| pane.load_more_search(cx)))
                .into_any_element();
        }
        let item = &self.search.matches[ix];
        let picked = self.selected.as_deref() == Some(item.path.as_str());
        let path = item.path.clone();
        let hover_path = path.clone();
        let menu_path = path.clone();
        let is_directory = item.is_directory;
        let folder = item
            .relative_path
            .rsplit_once('/')
            .map_or("", |(dir, _)| dir)
            .to_string();
        let (icon_name, icon_color) = if is_directory {
            (IconName::Folder, look.text_3)
        } else {
            let info = file_look(&item.name);
            (info.glyph.icon(), file_tone_color(info.tone, look, cx))
        };

        h_flex()
            .id(("hybrid-search-row", ix))
            .h(ROW_HEIGHT)
            .mx_1()
            .px_2()
            .gap_1p5()
            .items_center()
            .rounded(px(6.0))
            .cursor_pointer()
            .whitespace_nowrap()
            .overflow_hidden()
            .when(picked, |el| el.bg(look.fill_selected))
            .when(!picked, |el| el.hover(|el| el.bg(look.fill_hover)))
            .child(
                Icon::new(icon_name)
                    .size(px(14.0))
                    .flex_none()
                    .text_color(icon_color),
            )
            .child(
                div()
                    .flex_none()
                    .text_role(TextRole::Body, cx)
                    .text_color(look.text_1)
                    .child(item.name.clone()),
            )
            .when(!folder.is_empty(), |row| {
                row.child(
                    div()
                        .min_w_0()
                        .flex_1()
                        .overflow_hidden()
                        .text_ellipsis()
                        .text_role(TextRole::Meta, cx)
                        .text_color(look.text_3)
                        .child(folder),
                )
            })
            .on_hover(cx.listener(move |pane, hovered: &bool, _, cx| {
                if *hovered {
                    pane.hovered_path = Some(hover_path.clone());
                    cx.notify();
                } else if pane.hovered_path.as_deref() == Some(hover_path.as_str()) {
                    pane.hovered_path = None;
                    cx.notify();
                }
            }))
            .on_mouse_down(
                MouseButton::Right,
                cx.listener(move |pane, event: &MouseDownEvent, _, cx| {
                    cx.stop_propagation();
                    pane.set_selected(Some(menu_path.clone()), cx);
                    pane.emit_context_menu(event.position, menu_path.clone(), is_directory, cx);
                    cx.notify();
                }),
            )
            .on_click(cx.listener(move |pane, event: &ClickEvent, window, cx| {
                pane.click_search_match(
                    path.clone(),
                    is_directory,
                    event.click_count() > 1,
                    window,
                    cx,
                );
            }))
            .into_any_element()
    }
}

fn file_tone_color(tone: Tone, look: Look, cx: &App) -> Hsla {
    let theme = cx.theme();
    match tone {
        Tone::Red => theme.red,
        Tone::Blue => theme.blue,
        Tone::Yellow => theme.yellow,
        Tone::Orange => theme.warning,
        Tone::Magenta => theme.magenta,
        Tone::Cyan => theme.cyan,
        Tone::Green => theme.green,
        Tone::Muted => look.text_3,
    }
}
