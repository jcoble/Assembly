//! `OpenSettings` opens the Settings page (Home menu, palette, or Cmd-,). `OpenProviderSettings`
//! routes directly to Settings -> Providers (for example from the Composer's empty Agent menu).

use gpui_kit::actions;

actions!(intents, [OpenSettings, OpenProviderSettings]);
