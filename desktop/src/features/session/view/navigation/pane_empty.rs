//! Empty-state provider readiness tracking and centered welcome/start views when `SessionPane` has no active session
//! and no open draft (`session == None && draft == None`), replacing the dead inert composer with actionable setup or
//! new-thread entry points.

use std::collections::HashMap;

use gpui_kit::assets::IconName;
use gpui_kit::component::button::{Button, ButtonCustomVariant, ButtonVariants as _};
use gpui_kit::component::{Icon, h_flex, v_flex};
use gpui_kit::*;
use serde_json::{Value, json};

use super::SessionPane;
use crate::core::socket::client::{GlobalSocket, SocketClient};
use crate::core::socket::connection_state::ConnectionState;
use crate::core::state::machines::Machines;
use crate::core::state::preferences::Preferences;
use crate::core::theme::look::Look;
use crate::core::theme::metrics::composer_shadow;
use crate::core::theme::text::{TextRole, TextRoleExt as _};
use crate::core::ui::access::{Control as _, control_ids::chat as chat_ids};
use crate::features::session::client::session_client::CallError;
use crate::features::session::composer::agent_config::{AgentList, AgentTarget};

/// Emitted by `SessionPane` when the user clicks `Skip for now` or `Start a new thread` from the empty-session state
/// so `HybridFrame` opens `NewSessionForm` in the center Chat slot.
pub struct NewThreadRequested;

impl EventEmitter<NewThreadRequested> for SessionPane {}

/// Tracks whether any enabled provider exists across this machine or reachable remotes when Chat has no open session.
pub(super) struct EmptyState {
    /// `None` until the backend answers `machines/agents`, `Some(false)` for 0 enabled providers, `Some(true)` for >=1.
    providers_ready: Option<bool>,
    /// Raw agent lists keyed by machine (`None` = local, `Some(name)` = remote) so `providers.disabled` updates apply instantly.
    cached_agents: HashMap<Option<String>, Vec<AgentTarget>>,
    /// Sorted reachable remote machine names last observed so unchanged `machines` heartbeats skip redundant RPCs.
    reachable_remotes: Vec<String>,
    /// Socket generation that triggered the last provider scan, avoiding duplicate startup checks.
    connected_generation: Option<u64>,
    generation: u64,
    _load: Option<Task<()>>,
    _socket_global: Subscription,
    _socket_state: Option<Subscription>,
    _preferences: Option<Subscription>,
}

impl EmptyState {
    pub(super) fn new(cx: &mut Context<SessionPane>) -> Self {
        let _socket_global =
            cx.observe_global::<GlobalSocket>(|pane, cx| pane.empty_on_socket_global(cx));
        let _preferences = Preferences::try_global(cx).map(|preferences| {
            cx.observe(&preferences, |pane, _, cx| {
                pane.empty_on_preferences_changed(cx);
            })
        });
        Self {
            providers_ready: None,
            cached_agents: HashMap::new(),
            reachable_remotes: Vec::new(),
            connected_generation: None,
            generation: 0,
            _load: None,
            _socket_global,
            _socket_state: None,
            _preferences,
        }
    }

    fn compute_ready(&self, cx: &App) -> bool {
        let disabled = Preferences::disabled_providers(cx);
        self.cached_agents
            .values()
            .flatten()
            .any(|agent| !disabled.contains(&agent.id))
    }
}

fn sorted_reachable_remotes(cx: &App) -> Vec<String> {
    let mut remotes: Vec<String> = Machines::try_global(cx)
        .map(|machines| {
            machines
                .read(cx)
                .machines()
                .filter(|machine| machine.reachable)
                .filter_map(|machine| machine.name.clone())
                .collect()
        })
        .unwrap_or_default();
    remotes.sort();
    remotes.dedup();
    remotes
}

impl SessionPane {
    /// Attaches socket/machine observers once `SessionPane` has been constructed.
    pub(super) fn init_empty_state(&mut self, cx: &mut Context<Self>) {
        self.empty.reachable_remotes = sorted_reachable_remotes(cx);
        if SocketClient::try_global(cx).is_some() {
            self.empty_on_socket_global(cx);
        }
    }

    fn empty_on_socket_global(&mut self, cx: &mut Context<Self>) {
        self.empty._socket_state = SocketClient::try_global(cx).map(|socket| {
            cx.observe(&socket, |pane, _, cx| {
                pane.empty_on_socket_state(cx);
            })
        });
        self.empty_on_socket_state(cx);
    }

    fn empty_on_socket_state(&mut self, cx: &mut Context<Self>) {
        let state = SocketClient::try_global(cx).and_then(|socket| {
            let socket = socket.read(cx);
            matches!(socket.state(), ConnectionState::Connected { .. })
                .then(|| socket.connection_generation())
                .flatten()
        });
        match state {
            Some(generation) if self.empty.connected_generation != Some(generation) => {
                self.empty.connected_generation = Some(generation);
                self.refresh_empty_providers(cx);
            }
            None => {
                self.empty.connected_generation = None;
            }
            _ => {}
        }
    }

    /// Refreshes provider readiness if the set of reachable remote machines changed while no session is open.
    pub(super) fn empty_on_machines_changed(&mut self, cx: &mut Context<Self>) {
        let remotes = sorted_reachable_remotes(cx);
        if remotes == self.empty.reachable_remotes {
            return;
        }
        self.empty.reachable_remotes = remotes.clone();
        self.empty.cached_agents.retain(|machine, _| match machine {
            None => true,
            Some(name) => remotes.binary_search(name).is_ok(),
        });
        if self.session.is_none() && self.draft.is_none() && SocketClient::try_global(cx).is_some()
        {
            self.refresh_empty_providers(cx);
        } else if self.empty.providers_ready.is_some() {
            let ready = self.empty.compute_ready(cx);
            if self.empty.providers_ready != Some(ready) {
                self.empty.providers_ready = Some(ready);
                cx.notify();
            }
        }
    }

    fn empty_on_preferences_changed(&mut self, cx: &mut Context<Self>) {
        if self.empty.providers_ready.is_none() {
            return;
        }
        let ready = self.empty.compute_ready(cx);
        if self.empty.providers_ready != Some(ready) {
            self.empty.providers_ready = Some(ready);
            cx.notify();
        }
    }

    /// Queries `machines/agents` on this machine (and reachable remotes if local is empty) to classify empty Chat as
    /// first-run setup (`0` enabled providers) or ready to start a new thread (`>=1` enabled provider).
    pub fn refresh_empty_providers(&mut self, cx: &mut Context<Self>) {
        self.empty.generation += 1;
        let generation = self.empty.generation;
        let remotes = self.empty.reachable_remotes.clone();
        let local_call = self.client.call(
            "machines",
            "agents",
            json!({ "machine": Value::Null }),
            None,
            cx,
        );
        self.empty._load = Some(cx.spawn(async move |pane, cx| {
            let mut results: Vec<(Option<String>, Vec<AgentTarget>)> = Vec::new();
            let local_answer = local_call.await;
            let local_agents = match local_answer {
                Ok(value) => match serde_json::from_value::<AgentList>(value) {
                    Ok(list) => Some(list.agents),
                    Err(_) => None,
                },
                Err(CallError::Aborted) => return,
                Err(_) => None,
            };
            let local_has_enabled = if let Some(agents) = local_agents {
                let any_enabled = cx.update(|cx| {
                    let disabled = Preferences::disabled_providers(cx);
                    agents.iter().any(|agent| !disabled.contains(&agent.id))
                });
                results.push((None, agents));
                any_enabled
            } else {
                false
            };

            // Only query reachable remotes when local has zero enabled providers so healthy laptops avoid extra RPCs.
            if !local_has_enabled {
                for remote in remotes {
                    let call = pane
                        .update(cx, |pane, cx| {
                            pane.client.call(
                                "machines",
                                "agents",
                                json!({ "machine": remote }),
                                None,
                                cx,
                            )
                        })
                        .ok();
                    let Some(call) = call else {
                        return;
                    };
                    match call.await {
                        Ok(value) => {
                            if let Ok(list) = serde_json::from_value::<AgentList>(value) {
                                results.push((Some(remote), list.agents));
                            }
                        }
                        Err(CallError::Aborted) => return,
                        Err(_) => {}
                    }
                }
            }

            _ = pane.update(cx, |pane, cx| {
                if pane.empty.generation != generation {
                    return;
                }
                if results.is_empty() {
                    // When every non-aborted machines/agents query fails, leave the blank loading placeholder
                    // and fall back to the welcome/setup view instead of stalling permanently on `None`.
                    pane.empty.cached_agents.clear();
                    pane.empty.providers_ready = Some(false);
                } else {
                    for (machine, agents) in results {
                        pane.empty.cached_agents.insert(machine, agents);
                    }
                    pane.empty.providers_ready = Some(pane.empty.compute_ready(cx));
                }
                cx.notify();
            });
        }));
    }

    /// Renders the centered empty-state card when `session == None && draft == None`: setup onboarding when 0 enabled
    /// providers exist, or a clean `Start a new thread` entry once at least 1 provider is ready.
    pub(super) fn render_empty_state(&self, cx: &mut Context<Self>) -> AnyElement {
        let look = Look::of(cx);
        let Some(providers_ready) = self.empty.providers_ready else {
            return div().size_full().bg(look.tile).into_any_element();
        };

        if providers_ready {
            return v_flex()
                .id("empty-ready-state")
                .debug_selector(|| "empty-ready-state".into())
                .size_full()
                .items_center()
                .justify_center()
                .p(px(32.))
                .pb(px(70.))
                .child(
                    v_flex()
                        .w_full()
                        .max_w(px(440.))
                        .bg(look.card)
                        .border_1()
                        .border_color(look.line)
                        .rounded(px(16.))
                        .px(px(28.))
                        .py(px(24.))
                        .items_center()
                        .gap(px(12.))
                        .shadow(composer_shadow())
                        .child(
                            div().debug_selector(|| "empty:start-thread".into()).child(
                                Button::new("empty:start-thread")
                                    .control(chat_ids::START_SESSION, "Start a new session")
                                    .primary()
                                    .icon(IconName::Plus)
                                    .label("Start a new session")
                                    .on_click(
                                        cx.listener(|_, _, _, cx| cx.emit(NewThreadRequested)),
                                    ),
                            ),
                        ),
                )
                .into_any_element();
        }

        let emerald_fill: Hsla = rgb(0x22c55e).into();
        let emerald_hover: Hsla = rgb(0x16a34a).into();
        let emerald_active: Hsla = rgb(0x15803d).into();
        let emerald_fg: Hsla = rgb(0x06130b).into();
        let emerald = ButtonCustomVariant::new(cx)
            .color(emerald_fill)
            .foreground(emerald_fg)
            .hover(emerald_hover)
            .active(emerald_active);

        v_flex()
            .id("empty-welcome-state")
            .size_full()
            .items_center()
            .justify_center()
            .p(px(32.))
            .pb(px(70.))
            .child(
                v_flex()
                    .id("empty-welcome-card")
                    .debug_selector(|| "empty-welcome-card".into())
                    .w_full()
                    .max_w(px(480.))
                    .bg(look.card)
                    .border_1()
                    .border_color(look.line_selected.opacity(0.6))
                    .rounded(px(16.))
                    .px(px(28.))
                    .pt(px(28.))
                    .pb(px(24.))
                    .items_center()
                    .gap(px(12.))
                    .shadow(composer_shadow())
                    .child(
                        div()
                            .size(px(44.))
                            .rounded(px(12.))
                            .bg(look.ready.opacity(0.14))
                            .border_1()
                            .border_color(look.ready.opacity(0.32))
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(
                                Icon::new(IconName::Sparkles)
                                    .size(px(20.))
                                    .text_color(look.ready),
                            ),
                    )
                    .child(
                        div()
                            .text_role(TextRole::Display, cx)
                            .font_weight(FontWeight::EXTRA_BOLD)
                            .text_color(look.text_1)
                            .text_center()
                            .child("Welcome to Assembly"),
                    )
                    .child(
                        div()
                            .max_w(px(390.))
                            .text_center()
                            .text_role(TextRole::Body, cx)
                            .text_color(look.text_2)
                            .child("Set up an AI provider to start chatting — or connect your own API key."),
                    )
                    .child(
                        h_flex()
                            .flex_wrap()
                            .items_center()
                            .justify_center()
                            .gap(px(10.))
                            .mt(px(4.))
                            .child(
                                div()
                                    .debug_selector(|| "empty:setup-providers".into())
                                    .child(
                                        Button::new("empty:setup-providers")
                                            .control(chat_ids::SETUP_PROVIDERS, "Set up providers")
                                            .custom(emerald)
                                            .bg(emerald_fill)
                                            .text_color(emerald_fg)
                                            .font_weight(FontWeight::SEMIBOLD)
                                            .label("Set up providers →")
                                            .on_click(|_, _, cx| {
                                                crate::features::shell::hybrid_frame::push_open_settings(
                                                    "plugins", cx,
                                                );
                                            }),
                                    ),
                            )
                            .child(
                                div()
                                    .debug_selector(|| "empty:skip-welcome".into())
                                    .child(
                                        Button::new("empty:skip-welcome")
                                            .control(chat_ids::SKIP_WELCOME, "Skip for now")
                                            .ghost()
                                            .label("Skip for now")
                                            .on_click(
                                                cx.listener(|_, _, _, cx| cx.emit(NewThreadRequested)),
                                            ),
                                    ),
                            ),
                    ),
            )
            .into_any_element()
    }

    #[cfg(test)]
    pub(crate) fn has_draft_for_test(&self) -> bool {
        self.draft.is_some()
    }

    #[cfg(test)]
    pub(crate) fn providers_ready_for_test(&self) -> Option<bool> {
        self.empty.providers_ready
    }
}

#[cfg(test)]
#[path = "../tests/pane_empty_tests.rs"]
mod tests;
