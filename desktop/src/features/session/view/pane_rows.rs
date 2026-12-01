//! The session pane's rows: each entry of the timeline drawn from the view, the folds and what each item keeps.

use crate::core::theme::text::{TextRole, TextRoleExt as _};
#[cfg(test)]
use std::time::Instant;

use gpui_kit::component::{ActiveTheme as _, v_flex};
use gpui_kit::prelude::FluentBuilder as _;
use gpui_kit::*;

use super::SessionPane;
use crate::features::session::model::activity;
use crate::features::session::model::entries::Entry;
use crate::features::session::model::item::{Item, ItemKind};
use crate::features::session::model::markdown_text::markdown_of;
use crate::features::session::model::turn_line::{checkout_line, turn_line};
use crate::features::session::view::activity_card::ActivityCard;
use crate::features::session::view::item_row::{ItemRow, chat_column};
use crate::features::session::view::plan_card::current_step;
use crate::features::session::view::sent_message::SentMessage;
use crate::features::session::view::session_action::SessionAction;
use crate::features::session::view::turn_fold_row::TurnFoldRow;

impl SessionPane {
    pub(super) fn observe_prompt_row(&mut self, row: &crate::features::session::rows::row::Row) {
        if row.kind == "user"
            && row.payload["from"].is_null()
            && row.payload["clientId"].is_string()
            && let Some(run) = &row.run_id
        {
            self.known_run = Some(run.clone());
        }
    }

    /// Reconciles local pending presentations with the selected owner's confirmed user rows.
    pub(super) fn sync_pending(&mut self, cx: &mut Context<Self>) -> Vec<String> {
        let mut changed = Vec::new();
        if let Some(session) = &self.session {
            self.composer.update(cx, |composer, _| {
                for client in &self.view.user_clients {
                    composer.delivered(session, client);
                }
                self.view.retain_pending(
                    &composer
                        .pending(session)
                        .iter()
                        .map(|pending| pending.client_id().to_string())
                        .collect(),
                );
                for pending in composer.pending(session) {
                    let key = format!("pending:{}", pending.client_id());
                    if self.view.pending.get(&key) != Some(&pending.state) {
                        changed.push(key);
                    }
                    self.view.pending_prompt(
                        pending.client_id(),
                        pending.text(),
                        &pending.state,
                        pending.at,
                    );
                }
            });
        }
        changed
    }

    /// The timeline entry key that draws item `at`: its fold heading if folded, `"line:working"` if live, else its key.
    pub(super) fn entry_key_of(&self, at: usize) -> String {
        let item = &self.view.items[at];
        if let Some(run) = item.run_id.as_deref()
            && self
                .folds
                .get(run)
                .is_some_and(|fold| fold.work.contains(&item.key))
        {
            return format!("fold:{run}");
        }
        crate::features::session::model::entries::entry_key(item, self.live_run())
    }

    /// For an open fold heading: its key, whether the fold is opening (or shutting), and when it was toggled.
    #[cfg(test)]
    pub(super) fn open_fold_of(&self, entry: &Entry) -> Option<(String, bool, Option<Instant>)> {
        let Entry::FoldHeading {
            run_id, open_items, ..
        } = entry
        else {
            return None;
        };
        if open_items.is_empty() {
            return None;
        }
        let key = format!("fold:{run_id}");
        let kept = self.kept.get(&key)?;
        Some((key, kept.open, kept.toggled_at))
    }

    /// An item row's key and its label in the accessibility tree; other entries (loading, a fold's heading, the
    /// working line) aren't exposed as rows.
    pub(super) fn row_access(&self, entry: &Entry) -> Option<(String, String)> {
        let at = match entry {
            Entry::Item(at) => *at,
            Entry::ThoughtGroup(indices) => *indices.first()?,
            _ => return None,
        };
        let item = self.view.items.get(at)?;
        Some((
            item.key.clone(),
            crate::features::session::view::item_row::row_label(item),
        ))
    }

    pub(super) fn row(&mut self, entry: &Entry, cx: &mut Context<Self>) -> AnyElement {
        let on_action = &self.on_action.clone();
        let muted = cx.theme().muted_foreground;
        let now = self
            .now
            .unwrap_or_else(|| chrono::Utc::now().timestamp_millis());
        match entry {
            Entry::Loading => line("Loading older messages…", muted, cx),
            Entry::Item(at) => {
                if let Some(state) = self.view.pending.get(&self.view.items[*at].key) {
                    let item = &self.view.items[*at];
                    if let ItemKind::User { text, .. } = &item.kind {
                        let (text, attached) =
                            crate::features::session::composer::attachment::Attachment::split_lines(
                                text,
                            );
                        // In the reading column, where the confirmed row lands, so the bubble doesn't jump.
                        return v_flex()
                            .w_full()
                            .max_w(chat_column())
                            .mx_auto()
                            .px_4()
                            .gap_1()
                            .child(SentMessage {
                                key: item.key.clone(),
                                text,
                                sender: None,
                                sender_machine: None,
                                sender_label: None,
                                images: attached
                                    .into_iter()
                                    .map(|(path, name, _)| {
                                        let thumb = self.thumbnail_state(&path);
                                        (path, name, thumb)
                                    })
                                    .collect(),
                                open: self.kept.get(&item.key).is_some_and(|kept| kept.open),
                                on_action: self.on_action.clone(),
                            })
                            .child(
                                div()
                                    .text_role(TextRole::Meta, cx)
                                    .text_color(muted)
                                    .child(state.clone()),
                            )
                            .when(state.starts_with("Failed:"), |column| {
                                let on_action = self.on_action.clone();
                                let client_id = self
                                    .view
                                    .pending_client(&item.key)
                                    .unwrap_or_default()
                                    .to_string();
                                column.child(
                                    div()
                                        .id(SharedString::from(format!("{}:retry", item.key)))
                                        .text_role(TextRole::Meta, cx)
                                        .text_color(cx.theme().link)
                                        .cursor_pointer()
                                        .child("Retry")
                                        .on_click(move |_, window, cx| {
                                            on_action(
                                                SessionAction::RetryPrompt {
                                                    client_id: client_id.clone(),
                                                },
                                                window,
                                                cx,
                                            );
                                        }),
                                )
                            })
                            .into_any_element();
                    }
                }
                // Only a row that opens in place needs its own copy, for the pane's `&mut` while it's made.
                let opens = matches!(
                    self.view.items[*at].kind,
                    ItemKind::Tool { .. } | ItemKind::Thinking { .. } | ItemKind::Ask { .. }
                );
                let expand = opens
                    .then(|| self.view.items[*at].clone())
                    .and_then(|item| self.expand_of(&item, None, cx));
                let item = &self.view.items[*at];
                // An open ask is answered in the composer's box; its line comes once it's settled.
                if self.line_moved(item) || open_ask(item) {
                    return div().into_any_element();
                }
                let mut shown = item.clone();
                let mut clipped = false;
                if let ItemKind::Message { blocks, .. } = &mut shown.kind
                    && let Some(cut) = self.shown_blocks(&item.key, blocks)
                {
                    *blocks = cut;
                    clipped = true;
                }
                let session_str = self.session.clone().unwrap_or_default();
                let rendered_markdown =
                    if !clipped && let ItemKind::Message { blocks, .. } = &shown.kind {
                        let key = item.key.clone();
                        Some(
                            self.rendered_markdown
                                .entry(key)
                                .or_insert_with(|| {
                                    crate::core::ui::markdown::view::MarkdownView::render_blocks(
                                        blocks,
                                        Some(session_str.as_str()),
                                    )
                                })
                                .clone(),
                        )
                    } else {
                        None
                    };
                let thumbnails = match &shown.kind {
                    ItemKind::User { text, .. } => {
                        let (_, attached) =
                            crate::features::session::composer::attachment::Attachment::split_lines(
                                text,
                            );
                        attached
                            .into_iter()
                            .map(|(path, _, _)| {
                                let state = self.thumbnail_state(&path);
                                (path, state)
                            })
                            .collect()
                    }
                    _ => std::collections::HashMap::new(),
                };
                let item = &self.view.items[*at];
                ItemRow {
                    item: shown,
                    kept: self.kept.get(&item.key).cloned().unwrap_or_default(),
                    session: session_str.into(),
                    expected_source: self.row_source.clone(),
                    rendered_markdown,
                    copy: self.copy_text(item),
                    turn: self.turn_of(item, now),
                    checkout: self.checkout(item),
                    expand,
                    thumbnails,
                    now,
                    on_action: on_action.clone(),
                }
                .into_any_element()
            }
            Entry::ThoughtGroup(indices) => {
                let expanded = self.expand_thought_group(indices, cx);
                div()
                    .w_full()
                    .max_w(chat_column())
                    .mx_auto()
                    .px_4()
                    .child(expanded)
                    .into_any_element()
            }
            Entry::FoldHeading {
                run_id, open_items, ..
            } => {
                let Some(fold) = self.folds.get(run_id).cloned() else {
                    return div().into_any_element();
                };
                let rows: Vec<AnyElement> = open_items
                    .iter()
                    .filter_map(|at| {
                        let item = self.view.items.get(*at)?.clone();
                        match item.kind {
                            ItemKind::Tool { .. }
                            | ItemKind::Thinking { .. }
                            | ItemKind::Ask { .. } => self.expand_of(&item, None, cx),
                            _ => Some(self.row(&Entry::Item(*at), cx)),
                        }
                    })
                    .collect();
                div()
                    .w_full()
                    .max_w(chat_column())
                    .mx_auto()
                    .px_4()
                    .child(TurnFoldRow {
                        fold,
                        // Where it's going: a fold shutting is still on the list until it's done.
                        open: self
                            .kept
                            .get(&format!("fold:{run_id}"))
                            .is_some_and(|kept| kept.open),
                        toggled_at: self
                            .kept
                            .get(&format!("fold:{run_id}"))
                            .and_then(|kept| kept.toggled_at),
                        rows,
                        on_action: on_action.clone(),
                    })
                    .into_any_element()
            }
            Entry::Working => {
                let Some((run, since)) = self.live_since.clone() else {
                    return div().into_any_element();
                };
                let steps = activity::steps(&self.view.items, &run, since, now);
                let plan = (self.view.turn_plan()).map(|items| (current_step(items), items.len()));
                let footer = activity::footer(steps.len(), plan, now - since);
                let steps = steps
                    .into_iter()
                    .filter_map(|step| {
                        let item = self.view.items[step.at].clone();
                        let tool = matches!(item.kind, ItemKind::Tool { .. });
                        tool.then(|| self.expand_of(&item, Some(step.took_ms), cx))?
                    })
                    .collect();
                (div().w_full().max_w(chat_column()).mx_auto())
                    .child(ActivityCard { steps, footer })
                    .into_any_element()
            }
        }
    }

    /// The space under a row on a strict 10 px grid so virtual-list measurement transitions stay uniform:
    /// 10 px between tools, thoughts, folds, and loading lines; 20 px after replies, prompts, stats, and cards.
    pub(super) fn space_under(&self, entry: &Entry) -> Pixels {
        let item = match entry {
            Entry::Item(at) => &self.view.items[*at],
            Entry::ThoughtGroup(_) => return px(10.),
            Entry::FoldHeading { .. } => return px(10.),
            Entry::Loading => return px(10.),
            Entry::Working => return px(20.),
        };
        if self.has_meta(item) || open_ask(item) {
            return px(0.);
        }
        px(match &item.kind {
            ItemKind::Tool { .. } | ItemKind::Thinking { .. } | ItemKind::Other { .. } => 10.,
            ItemKind::Stats { .. } if self.line_moved(item) => 0.,
            ItemKind::Stats { .. } => 20.,
            _ => 20.,
        })
    }

    /// A prompt and a finished turn's final reply have a meta line; other rows don't.
    fn has_meta(&self, item: &Item) -> bool {
        match &item.kind {
            ItemKind::User { .. } => true,
            ItemKind::Message { done, .. } => {
                let fold = item.run_id.as_ref().and_then(|run| self.folds.get(run));
                *done && fold.is_some_and(|fold| fold.reply.as_ref() == Some(&item.key))
            }
            _ => false,
        }
    }

    /// A prompt copies its text; a finished turn's final reply copies its markdown.
    fn copy_text(&self, item: &Item) -> Option<SharedString> {
        match &item.kind {
            _ if !self.has_meta(item) => None,
            ItemKind::User { text, .. } => Some(text.clone().into()),
            ItemKind::Message { blocks, .. } => Some(markdown_of(blocks).into()),
            _ => None,
        }
    }

    /// A completed turn's line that shows under its finished final reply instead (`turn_of`); its row draws nothing.
    fn line_moved(&self, item: &Item) -> bool {
        let ItemKind::Stats { stats } = &item.kind else {
            return false;
        };
        let fold = self.folds.get(&stats.run_id);
        stats.status == "completed" && fold.is_some_and(|fold| fold.reply_done(&self.view.items))
    }

    /// A reply's completed turn's line, for its meta line; the turn's own row then draws nothing.
    fn turn_of(&self, item: &Item, now: i64) -> Option<String> {
        if !matches!(item.kind, ItemKind::Message { .. }) {
            return None;
        }
        let stats = self.view.stats.get(item.run_id.as_ref()?)?;
        (stats.status == "completed").then(|| turn_line(Some(stats), None, now))
    }

    fn checkout(&self, item: &Item) -> Option<String> {
        if !matches!(item.kind, ItemKind::User { .. }) {
            return None;
        }
        checkout_line(
            item.run_id
                .as_ref()
                .and_then(|run| self.view.stats.get(run)),
        )
    }
}

fn line(text: impl Into<SharedString>, color: Hsla, cx: &App) -> AnyElement {
    div()
        .w_full()
        .max_w(chat_column())
        .mx_auto()
        .px_4()
        .text_role(TextRole::Meta, cx)
        .text_color(color)
        .child(text.into())
        .into_any_element()
}

fn open_ask(item: &Item) -> bool {
    matches!(&item.kind, ItemKind::Ask { ask, .. } if ask.state == "open")
}
