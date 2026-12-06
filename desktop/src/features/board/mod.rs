//! The Build Board: a drop-down of engine state.
//! Spec: https://app.notion.com/p/40b394b0689d812398afe3c4cac4691b

#[cfg_attr(not(test), allow(dead_code))]
pub mod board_commands;
#[allow(dead_code)]
pub mod board_panel;
#[cfg_attr(not(test), allow(dead_code))]
pub mod board_prefs;
#[cfg_attr(not(test), allow(dead_code))]
pub mod board_queries;
#[cfg_attr(not(test), allow(dead_code))]
pub mod board_sections;
#[cfg_attr(not(test), allow(dead_code))]
pub mod mute_menu;
pub mod owner_notify;
#[cfg_attr(not(test), allow(dead_code))]
pub mod question_actions;
#[cfg_attr(not(test), allow(dead_code))]
pub mod question_row;
#[cfg_attr(not(test), allow(dead_code))]
pub mod run_card;
#[cfg(test)]
mod run_card_tests;
#[cfg_attr(not(test), allow(dead_code))]
pub mod run_footer;
#[cfg_attr(not(test), allow(dead_code))]
pub mod run_steps;
#[cfg_attr(not(test), allow(dead_code))]
pub mod session_tabs;

gpui_kit::actions!(board, [ToggleBoard]);
