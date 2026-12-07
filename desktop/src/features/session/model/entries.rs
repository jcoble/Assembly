//! `Entry` is one row of the virtual list: the loading line, an item, a fold's heading, or the working line. A
//! cancelled run's error, which draws nothing, is left out. Ported from session/entries.ts.

use std::collections::{HashMap, HashSet};

use super::fold::Fold;
use super::item::{Item, ItemKind};
use super::notices::Notice;

#[derive(Clone, Debug, PartialEq)]
pub enum Entry {
    /// An older page is loading.
    Loading,
    /// The item at this index.
    Item(usize),
    /// Two or more consecutive thinking items from the same run grouped into a single collapsible Thought row
    /// (keyed by the first item's key so live streaming updates stay in place with zero jump).
    ThoughtGroup(Vec<usize>),
    /// A fold's heading, at the index of the first item it hides; `ends_reply` when, closed, it ends the reply.
    /// When opened, `open_items` holds every folded item index in chronological order so the heading keeps all tool
    /// work together inside one capped scrollable container without interleaving thoughts or prose.
    FoldHeading {
        run_id: String,
        first: usize,
        ends_reply: bool,
        open_items: Vec<usize>,
    },
    /// A live turn's activity card: its tool calls, and its steps and time.
    Working,
}

impl Entry {
    /// The list's rows. `open`: the folds the reader opened, by run id. `live_run`: the run going now, whose tool
    /// calls draw in its activity card on the working line instead of as rows.
    pub fn all(
        items: &[Item],
        folds: &HashMap<String, Fold>,
        open: &HashSet<String>,
        loading: bool,
        live_run: Option<&str>,
    ) -> Vec<Entry> {
        let mut list = Vec::new();
        if loading {
            list.push(Entry::Loading);
        }
        // Each fold's heading, by run id, as its index in `list`.
        let mut heads: HashMap<&str, usize> = HashMap::new();
        // While a turn is running, keep its thought traces below the activity card (and before any trailing reply)
        // so live thoughts stay visible outside tool calls at the bottom of the turn's work.
        let last_live_work = live_run.and_then(|run| {
            items.iter().rposition(|item| {
                item.run_id.as_deref() == Some(run)
                    && matches!(item.kind, ItemKind::Tool { .. } | ItemKind::Thinking { .. })
            })
        });
        let mut live_thoughts: Vec<usize> = Vec::new();
        let mut live_tail_replies: Vec<usize> = Vec::new();
        for (at, item) in items.iter().enumerate() {
            let fold = item.run_id.as_ref().and_then(|run| folds.get(run));
            if let Some(fold) = fold.filter(|fold| fold.work.contains(&item.key)) {
                let head = *heads.entry(&fold.run_id).or_insert_with(|| {
                    list.push(Entry::FoldHeading {
                        run_id: fold.run_id.clone(),
                        first: at,
                        ends_reply: false,
                        open_items: Vec::new(),
                    });
                    list.len() - 1
                });
                if open.contains(&fold.run_id) {
                    if let Entry::FoldHeading { open_items, .. } = &mut list[head] {
                        open_items.push(at);
                    }
                } else if ends_reply_at(items, at)
                    && let Entry::FoldHeading { ends_reply, .. } = &mut list[head]
                {
                    *ends_reply = true;
                }
                continue;
            }
            if in_card(item, live_run) {
                continue;
            }
            if live_run.is_some() && item.run_id.as_deref() == live_run {
                if matches!(item.kind, ItemKind::Thinking { .. }) {
                    live_thoughts.push(at);
                    continue;
                }
                if last_live_work.is_some_and(|work_at| at > work_at)
                    && matches!(item.kind, ItemKind::Message { .. })
                {
                    live_tail_replies.push(at);
                    continue;
                }
            }
            // A steered user prompt during an active turn splits the turn chronologically: flush any
            // buffered live thoughts and replies from before the steer so they stay above the prompt.
            if matches!(item.kind, ItemKind::User { .. }) {
                list.extend(live_thoughts.drain(..).map(Entry::Item));
                list.extend(live_tail_replies.drain(..).map(Entry::Item));
            }
            let draws = match &item.kind {
                ItemKind::Error { message, code } => {
                    Notice::of_error(message, code.as_deref()).is_some()
                }
                _ => true,
            };
            if draws || ends_reply_at(items, at) {
                list.push(Entry::Item(at));
            }
        }
        if live_run.is_some() {
            list.push(Entry::Working);
            list.extend(live_thoughts.into_iter().map(Entry::Item));
            list.extend(live_tail_replies.into_iter().map(Entry::Item));
        }
        group_consecutive_thoughts(list, items)
    }

    /// True if item index `at` is drawn inside this entry (directly, in a thought group, or inside an open fold).
    pub fn contains_item(&self, at: usize) -> bool {
        match self {
            Entry::Item(index) => *index == at,
            Entry::ThoughtGroup(indices) => indices.contains(&at),
            Entry::FoldHeading {
                first, open_items, ..
            } => *first == at || open_items.contains(&at),
            Entry::Loading | Entry::Working => false,
        }
    }

    /// The row's key for the list, unique and kept across updates: an item's key, `fold:<run>`, or a line's name.
    pub fn key(&self, items: &[Item]) -> String {
        match self {
            Entry::Loading => "line:loading".to_string(),
            Entry::Item(at) => items[*at].key.clone(),
            Entry::ThoughtGroup(indices) => items[indices[0]].key.clone(),
            Entry::FoldHeading { run_id, .. } => format!("fold:{run_id}"),
            Entry::Working => "line:working".to_string(),
        }
    }
}

/// Merges runs of 2+ adjacent visible `ItemKind::Thinking` entries from the same turn into a single
/// `Entry::ThoughtGroup`, avoiding tall stacks of repeated `Thought >` rows and virtual-list scroll jumps.
fn group_consecutive_thoughts(entries: Vec<Entry>, items: &[Item]) -> Vec<Entry> {
    let mut grouped = Vec::with_capacity(entries.len());
    let mut pending: Vec<usize> = Vec::new();
    let flush = |pending: &mut Vec<usize>, out: &mut Vec<Entry>| match pending.len() {
        0 => {}
        1 => out.push(Entry::Item(pending.pop().unwrap())),
        _ => out.push(Entry::ThoughtGroup(std::mem::take(pending))),
    };
    for entry in entries {
        if let Entry::Item(at) = entry
            && matches!(items[at].kind, ItemKind::Thinking { .. })
        {
            let same_run = pending
                .last()
                .is_none_or(|prev| items[*prev].run_id == items[at].run_id);
            if !same_run {
                flush(&mut pending, &mut grouped);
            }
            pending.push(at);
            continue;
        }
        flush(&mut pending, &mut grouped);
        grouped.push(entry);
    }
    flush(&mut pending, &mut grouped);
    grouped
}

/// The running turn's tool calls draw in its activity card, on the working line, instead of as rows.
pub fn in_card(item: &Item, live_run: Option<&str>) -> bool {
    matches!(item.kind, ItemKind::Tool { .. })
        && live_run.is_some()
        && item.run_id.as_deref() == live_run
}

/// The key of the entry an item draws in: its own, or the working line's for a step in the activity card.
pub fn entry_key(item: &Item, live_run: Option<&str>) -> String {
    if in_card(item, live_run) {
        Entry::Working.key(&[])
    } else {
        item.key.clone()
    }
}

/// A reply's pieces sit under one agent-name label; the reply ends before the next prompt or turn line.
fn in_reply(item: Option<&Item>) -> bool {
    item.is_some_and(|item| !matches!(item.kind, ItemKind::User { .. } | ItemKind::Stats { .. }))
}

fn ends_reply_at(items: &[Item], at: usize) -> bool {
    in_reply(items.get(at)) && !in_reply(items.get(at + 1))
}
