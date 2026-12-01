//! Tool calls, thinking and questions open in place through the shared `ExpandRow` (core/ui/expand_row.rs): one per
//! item key, kept by the pane so a row scrolled away and back is as it was left. Each draw hands it its title and body
//! as they are now, so a late detail or more thinking grows it on the same curve. A click opens or shuts it, and the
//! pane keeps `Kept::open` in step, reading an opened tool call's detail; on each frame its height changes the
//! timeline measures its row again, so the rows below slide with it. A failed run opens to its output by itself.

use gpui_kit::*;

use super::SessionPane;
use crate::core::ui::expand_row::{ExpandRow, ExpandRowEvent};
use crate::features::session::model::entries::Entry;
use crate::features::session::model::fold::denied;
use crate::features::session::model::item::{Item, ItemKind};
use crate::features::session::view::ask_row::AskRow;
use crate::features::session::view::grow::band;
use crate::features::session::view::item_row::{thinking_body, thinking_title};
use crate::features::session::view::tool_row::{ToolRow, failed_run};

type Title = Box<dyn Fn(f32, &mut Window, &mut App) -> AnyElement>;
type Body = Box<dyn Fn(&mut Window, &mut App) -> AnyElement>;

impl SessionPane {
    /// What a tool call, thinking or a question draws: its `ExpandRow`, with its title and body as they are now. A tool
    /// call with nothing to open draws its line alone, and `took_ms` is its time in the activity card. `None` for
    /// other items.
    pub(super) fn expand_of(
        &mut self,
        item: &Item,
        took_ms: Option<i64>,
        cx: &mut Context<Self>,
    ) -> Option<AnyElement> {
        let mut fails = false;
        let (open, title, body): (bool, Title, Body) = match &item.kind {
            ItemKind::Tool { item_id, tool } => {
                let row = ToolRow {
                    key: item.key.clone(),
                    tool: tool.clone(),
                    kept: self.kept.get(&item.key).cloned().unwrap_or_default(),
                    took_ms,
                    denied: denied(&self.view.items).contains(item_id.as_str()),
                    on_action: self.on_action.clone(),
                    session: self.session.clone(),
                    expected_source: self.row_source.clone(),
                };
                fails = took_ms.is_none() && failed_run(tool, row.denied);
                if !row.opens_inline() {
                    return Some(row.line(None, cx).into_any_element());
                }
                let body = row.clone();
                (
                    false,
                    Box::new(move |grown, _, cx| row.line(Some(grown), cx).into_any_element()),
                    Box::new(move |_, cx| body.body(cx)),
                )
            }
            ItemKind::Thinking { text, done } => {
                let (key, text, done) = (
                    SharedString::from(item.key.clone()),
                    SharedString::from(text.clone()),
                    *done,
                );
                let body_key = key.clone();
                // Auto-expand actively streaming thoughts so live thought traces stay readable without clicking.
                (
                    !done,
                    Box::new(move |grown, _, cx| thinking_title(key.clone(), done, grown, cx)),
                    Box::new(move |_, cx| thinking_body(body_key.clone(), text.clone(), done, cx)),
                )
            }
            ItemKind::Ask { ask_id, ask } => {
                let row = AskRow {
                    ask_id: ask_id.clone(),
                    ask: ask.clone(),
                    on_action: self.on_action.clone(),
                };
                let body = row.clone();
                (
                    ask.state == "open",
                    Box::new(move |grown, _, cx| row.head(grown, cx).into_any_element()),
                    Box::new(move |_, cx| body.controls(cx).into_any_element()),
                )
            }
            _ => return None,
        };
        let row = match self.expands.get(&item.key) {
            Some((row, _)) => {
                row.update(cx, |row, _| {
                    row.set_title(title);
                    row.set_body(body);
                });
                row.clone()
            }
            None => {
                // Only a question opens as a card; a tool call's or thinking's line is a bare line, as the mock's
                // `.tl`, and its body hangs from its own rule.
                let ask = matches!(item.kind, ItemKind::Ask { .. });
                let lit = move |row, grown, cx: &App| if ask { band(row, grown, cx) } else { row };
                let row = cx.new(|_| ExpandRow::new(open, title, body).band(lit));
                let key = item.key.clone();
                let heard = cx.subscribe(&row, move |pane, _, event, cx| {
                    pane.on_expand(&key, event, cx)
                });
                self.expands.insert(item.key.clone(), (row.clone(), heard));
                row
            }
        };
        // A failed run opens to its output the first time the timeline draws it failed, as the mock's; shut by hand, it
        // stays shut.
        if fails && !self.kept.contains_key(&item.key) {
            self.kept.entry(item.key.clone()).or_default().open = true;
            row.update(cx, |row, cx| row.set_open(true, false, cx));
            if let Some(at) = self.view.items.iter().position(|it| it.key == item.key) {
                self.read_detail_if_stale(at, cx);
            }
        }
        // A question answered since it was last open is shut, whether the answer came live or on a page loaded after a
        // reconnect. It was answered in the composer's box, so its line simply arrives; opened by hand, it stays open.
        if let ItemKind::Ask { ask, .. } = &item.kind {
            if ask.state == "open" {
                self.open_asks.insert(item.key.clone());
            } else if self.open_asks.remove(&item.key) {
                row.update(cx, |row, cx| row.set_open(false, false, cx));
            }
        }
        // A thought that auto-opened while streaming collapses when it finishes, unless the user toggled it.
        // Snap shut without animating if its turn already ended so scrolling past old thoughts never bounces.
        if let ItemKind::Thinking { done, .. } = &item.kind {
            if !done {
                self.open_thinking.insert(item.key.clone());
            } else if self.open_thinking.remove(&item.key) && !self.kept.contains_key(&item.key) {
                let animate =
                    item.run_id.as_deref() == self.live_run() && self.live_run().is_some();
                row.update(cx, |row, cx| row.set_open(false, animate, cx));
            }
        }
        Some(row.into_any_element())
    }

    /// Draws a group of consecutive thinking items as one collapsible Thought row (keyed by the first item's key).
    pub(super) fn expand_thought_group(
        &mut self,
        indices: &[usize],
        cx: &mut Context<Self>,
    ) -> AnyElement {
        let Some(&first) = indices.first() else {
            return div().into_any_element();
        };
        let key = self.view.items[first].key.clone();
        let run_id = self.view.items[first].run_id.clone();
        let mut parts = Vec::with_capacity(indices.len());
        let mut all_done = true;
        for &at in indices {
            if let Some(ItemKind::Thinking { text, done }) =
                self.view.items.get(at).map(|item| &item.kind)
            {
                if !done {
                    all_done = false;
                }
                let trimmed = text.trim();
                if !trimmed.is_empty() {
                    parts.push(trimmed);
                }
            }
        }
        let combined = SharedString::from(parts.join("\n\n"));
        let title_key = SharedString::from(key.clone());
        let body_key = title_key.clone();
        let title: Title =
            Box::new(move |grown, _, cx| thinking_title(title_key.clone(), all_done, grown, cx));
        let body: Body =
            Box::new(move |_, cx| thinking_body(body_key.clone(), combined.clone(), all_done, cx));
        let row = match self.expands.get(&key) {
            Some((row, _)) => {
                row.update(cx, |row, _| {
                    row.set_title(title);
                    row.set_body(body);
                });
                row.clone()
            }
            None => {
                let row = cx.new(|_| ExpandRow::new(!all_done, title, body).band(|row, _, _| row));
                let sub_key = key.clone();
                let heard = cx.subscribe(&row, move |pane, _, event, cx| {
                    pane.on_expand(&sub_key, event, cx)
                });
                self.expands.insert(key.clone(), (row.clone(), heard));
                row
            }
        };
        if !all_done {
            self.open_thinking.insert(key);
        } else if self.open_thinking.remove(&key) && !self.kept.contains_key(&key) {
            let animate = run_id.as_deref() == self.live_run() && self.live_run().is_some();
            row.update(cx, |row, cx| row.set_open(false, animate, cx));
        }
        row.into_any_element()
    }

    /// Collapses any auto-opened thinking rows (including ones currently scrolled off-screen) as soon as their
    /// thoughts finish, so scrolling back up later never sees them flash open and animate shut mid-scroll.
    pub(super) fn collapse_finished_thinking(
        &mut self,
        entries: &[Entry],
        active_run: Option<&str>,
        cx: &mut Context<Self>,
    ) -> Vec<String> {
        if self.open_thinking.is_empty() {
            return Vec::new();
        }
        let tracked: Vec<String> = self.open_thinking.iter().cloned().collect();
        let mut collapsed = Vec::new();
        for key in tracked {
            let entry = entries
                .iter()
                .find(|entry| entry.key(&self.view.items) == key);
            let (finished, run_id) = match entry {
                Some(Entry::Item(at)) => match &self.view.items[*at].kind {
                    ItemKind::Thinking { done, .. } => {
                        (*done, self.view.items[*at].run_id.as_deref())
                    }
                    _ => (true, None),
                },
                Some(Entry::ThoughtGroup(indices)) => {
                    let all_done = indices.iter().all(|&at| {
                        matches!(
                            self.view.items.get(at).map(|item| &item.kind),
                            Some(ItemKind::Thinking { done: true, .. }) | None
                        )
                    });
                    let run = indices
                        .first()
                        .and_then(|&at| self.view.items.get(at))
                        .and_then(|item| item.run_id.as_deref());
                    (all_done, run)
                }
                _ => (true, None),
            };
            if finished {
                self.open_thinking.remove(&key);
                if !self.kept.contains_key(&key)
                    && let Some((row, _)) = self.expands.get(&key)
                {
                    let animate = active_run.is_some() && run_id == active_run;
                    row.update(cx, |row, cx| row.set_open(false, animate, cx));
                    collapsed.push(key);
                }
            }
        }
        collapsed
    }

    /// A click opens or shuts the row, or its height changed on this frame.
    fn on_expand(&mut self, key: &str, event: &ExpandRowEvent, cx: &mut Context<Self>) {
        let at = self.view.items.iter().position(|item| item.key == key);
        match event {
            ExpandRowEvent::Height(_) => {
                // A step inside the live activity card or an open tool fold grows inside its parent row.
                let row = at.map_or(key.to_string(), |at| self.entry_key_of(at));
                self.timeline
                    .update(cx, |timeline, cx| timeline.redraw_row(&row, cx));
            }
            ExpandRowEvent::Opened | ExpandRowEvent::Closed => {
                let open = *event == ExpandRowEvent::Opened;
                self.kept.entry(key.to_string()).or_default().open = open;
                if let (true, Some(at)) = (open, at) {
                    self.read_detail_if_stale(at, cx);
                }
            }
        }
    }
}
