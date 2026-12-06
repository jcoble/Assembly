//! What the update check found, from the `machines` topic, and the one button that updates it. Nothing here checks or
//! polls: the backend checks at start and at each remote's hello, and pushes the answer.

use crate::core::socket::client::SocketClient;
use crate::core::state::machine::{Machine, UpdateItem};
use crate::core::state::machines::Machines;
#[cfg_attr(not(test), allow(dead_code))]
use gpui_kit::component::WindowExt as _;
#[cfg_attr(not(test), allow(dead_code))]
use gpui_kit::component::notification::Notification;
use gpui_kit::*;
use serde_json::{Value, json};

#[cfg_attr(not(test), allow(dead_code))]
fn machine_name(machine: &Machine) -> &str {
    machine.name.as_deref().unwrap_or("This machine")
}

/// What's ahead of what this app wants, which nothing here downgrades.
#[cfg_attr(not(test), allow(dead_code))]
pub(crate) fn newer_words(item: &UpdateItem) -> Option<String> {
    let (current, wanted) = (item.current.as_ref()?, item.wanted.as_ref()?);
    (item.state == "newer").then(|| {
        let side = if item.kind == "backend" {
            "this app's "
        } else {
            ""
        };
        format!("{} {current}, newer than {side}{wanted}", item.name)
    })
}

/// The card's update button: for what's behind or running, and also while a new app waits to restart, whose tools still update.
#[cfg_attr(not(test), allow(dead_code))]
pub(crate) fn update_offered(machine: &Machine) -> bool {
    machine.offered().next().is_some() || machine.updating
}

/// What the one Update button says, or `None` when it says its usual words.
#[cfg_attr(not(test), allow(dead_code))]
pub(crate) fn update_figure(machine: &Machine) -> Option<String> {
    (machine.update_percent)
        .filter(|_| machine.updating)
        .map(|percent| format!("Updating {percent}%"))
}

/// One sentence for the notice at app start, or `None` when nothing is behind.
#[cfg_attr(not(test), allow(dead_code))]
pub fn behind_words<'a>(machines: impl Iterator<Item = &'a Machine>) -> Option<String> {
    let found: Vec<String> = machines
        .filter(|machine| machine.offered().next().is_some())
        .map(|machine| {
            let names: Vec<&str> = machine.offered().map(|item| item.name.as_str()).collect();
            format!("{}: {}", machine_name(machine), names.join(", "))
        })
        .collect();
    (!found.is_empty()).then(|| format!("Behind on {}.", found.join("; ")))
}

/// What a check with nothing behind found. "Nothing is behind" is only said when every piece was read: one that wasn't
/// isn't known to be current. No check yet says nothing.
#[cfg_attr(not(test), allow(dead_code))]
fn checked_words(machine: &Machine) -> Option<String> {
    if machine.updates.is_empty() {
        return None;
    }
    let unread: Vec<&str> = (machine.updates.iter())
        .filter(|item| item.state == "unknown")
        .map(|item| item.name.as_str())
        .collect();
    Some(if unread.is_empty() {
        "Nothing is behind".to_string()
    } else {
        format!("Couldn't read {}", unread.join(", "))
    })
}

/// Where the machine is, how it answered, then its backend and what's behind, all as information.
#[cfg_attr(not(test), allow(dead_code))]
pub(crate) fn row_status(machine: &Machine, reached: &str, status: &str) -> String {
    let mut parts = vec![reached.to_string(), status.to_string()];
    // What a machine that isn't answering last said about its versions may no longer be true.
    if machine.reachable {
        parts.extend(machine.backend_note());
        parts.extend(machine.updates.iter().filter_map(newer_words));
    }
    parts.extend(machine.cant_update.clone());
    if machine.restarting {
        parts.push(
            machine
                .restart_note
                .clone()
                .unwrap_or("Restarting…".to_string()),
        );
    } else {
        parts.extend(machine.restart_note.clone());
    }
    let behind: Vec<&str> = machine.offered().map(|item| item.name.as_str()).collect();
    if machine.updating {
        parts.push(
            machine
                .update_note
                .clone()
                .unwrap_or("Updating…".to_string()),
        );
    } else if let Some(note) = &machine.update_note {
        parts.push(note.clone());
    } else if let Some(version) = &machine.restart_ready {
        parts.push(format!(
            "Assembly {version} installs when you quit, or now with Restart to Update"
        ));
        if !behind.is_empty() {
            parts.push(format!("{} behind", behind.join(", ")));
        }
    } else if machine.reachable {
        if behind.is_empty() {
            parts.extend(checked_words(machine));
        } else {
            parts.push(format!("{} behind", behind.join(", ")));
        }
    }
    parts.join(" · ")
}

/// The notice's whole text, naming the button every app has: its card in Settings.
#[cfg_attr(not(test), allow(dead_code))]
pub fn behind_notice(words: &str) -> String {
    format!("{words} Use Update everything in Settings to update them.")
}

/// What the notice says now, or `None` when there's nothing to say.
#[cfg_attr(not(test), allow(dead_code))]
fn notice_words<'a>(machines: impl Iterator<Item = &'a Machine>) -> Option<String> {
    let machines: Vec<&Machine> = machines.collect();
    let ready = (machines.iter())
        .find(|machine| machine.name.is_none())
        .and_then(|machine| machine.restart_ready.as_ref());
    match ready {
        Some(version) => Some(format!(
            "Assembly {version} is ready. It installs when you quit, or now with Restart to Update."
        )),
        None => behind_words(machines.into_iter()).map(|words| behind_notice(&words)),
    }
}

/// Starts the one-shot `updates/appStarted` RPC once a window is open and the socket client is running, returning
/// the owned task so the caller holds it without detaching.
fn start_app_started_call(cx: &mut App) -> Option<Task<()>> {
    if cx.windows().is_empty() {
        return None;
    }
    let socket = SocketClient::try_global(cx)?;
    let call = socket
        .read(cx)
        .call::<Value>("updates", "appStarted", json!({}), None);
    Some(cx.background_spawn(async move {
        _ = call.await;
    }))
}

/// Observes `Machines` for backend-driven app quit (`machine.quit`) and once-only `updates/appStarted`
/// acknowledgment when a window is open, without pushing legacy GPUI notification toasts.
pub fn watch_app_lifecycle(cx: &mut App) {
    let Some(machines) = Machines::try_global(cx) else {
        return;
    };
    let heard = cx.observe(&machines, move |machines, cx| {
        if machines.read(cx).machines().any(|machine| machine.quit) {
            #[cfg(test)]
            {
                cx.global_mut::<AppLifecycle>().quit_requested = true;
            }
            cx.quit();
            return;
        }
        acknowledge_app_started(cx);
    });
    cx.set_global(AppLifecycle {
        _heard: heard,
        said_started: None,
        #[cfg(test)]
        quit_requested: false,
    });
}

#[cfg(test)]
pub(super) fn quit_requested(cx: &App) -> bool {
    cx.try_global::<AppLifecycle>()
        .is_some_and(|state| state.quit_requested)
}

/// Sends `updates/appStarted` once a window is open and the socket client + lifecycle watcher are active, regardless
/// of whether the window opened before or after the first `machines` snapshot arrived.
pub fn acknowledge_app_started(cx: &mut App) {
    let Some(already_sent) = cx
        .try_global::<AppLifecycle>()
        .map(|state| state.said_started.is_some())
    else {
        return;
    };
    if already_sent {
        return;
    }
    if let Some(task) = start_app_started_call(cx) {
        cx.global_mut::<AppLifecycle>().said_started = Some(task);
    }
}

/// Holds the app-lifecycle subscription and the one-shot `updates/appStarted` call for as long as the app runs.
struct AppLifecycle {
    _heard: Subscription,
    said_started: Option<Task<()>>,
    #[cfg(test)]
    quit_requested: bool,
}

impl Global for AppLifecycle {}

/// Says once what's behind or ready each time that changes, in the place a person sees when the app starts. Each notice
/// replaces the one before, so an update that's ready doesn't sit beside the toast that said it was behind.
#[cfg_attr(not(test), allow(dead_code))]
pub fn tell_when_behind(cx: &mut App) {
    let Some(machines) = Machines::try_global(cx) else {
        return;
    };
    let mut last = None;
    // Held for the app's life, and set once: the window coming up is only said once.
    let mut said_started: Option<Task<()>> = None;
    let heard = cx.observe(&machines, move |machines, cx| {
        if machines.read(cx).machines().any(|machine| machine.quit) {
            cx.quit();
            return;
        }
        // An update that just replaced this app is waiting to hear its window came up.
        if said_started.is_none() {
            said_started = start_app_started_call(cx);
        }
        let words = notice_words(machines.read(cx).machines());
        if words == last {
            return;
        }
        last = words.clone();
        let (Some(text), Some(window)) = (words, cx.windows().into_iter().next()) else {
            return;
        };
        cx.defer(move |cx| {
            _ = window.update(cx, |_, window, cx| {
                window.push_notification(Notification::warning(text).id::<BehindNotice>(), cx)
            });
        });
    });
    cx.set_global(BehindNotice { _heard: heard });
}

/// Holds the notice's subscription for as long as the app runs.
#[cfg_attr(not(test), allow(dead_code))]
struct BehindNotice {
    _heard: Subscription,
}

impl Global for BehindNotice {}

#[cfg(test)]
#[path = "updates_tests.rs"]
mod tests;
