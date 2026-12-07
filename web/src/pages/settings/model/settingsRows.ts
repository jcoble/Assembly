/**
 * settingsRows.ts — Settings section map, row metadata, search filtering,
 * and card grouping extracted cleanly from `SettingsDialog.svelte`.
 */

import Palette from '@lucide/svelte/icons/palette';
import Server from '@lucide/svelte/icons/server';
import SlidersHorizontal from '@lucide/svelte/icons/sliders-horizontal';
import Sparkles from '@lucide/svelte/icons/sparkles';
import SquareTerminal from '@lucide/svelte/icons/square-terminal';
import Type from '@lucide/svelte/icons/type';
import Zap from '@lucide/svelte/icons/zap';
import type { Component } from 'svelte';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';

export interface SettingsSectionMeta {
  id: string;
  group: string;
  label: string;
  icon: Component<{ class?: string; 'aria-hidden'?: boolean | 'true' | 'false' }>;
}

export interface SettingsRowMeta {
  id: string;
  section: string;
  card: string;
  title: string;
  description: string;
  keywords: string;
}

export const TERMINAL_APP_ITEMS = [
  { value: 'Warp', label: 'Warp' },
  { value: 'Terminal', label: 'Terminal' },
  { value: 'iTerm', label: 'iTerm' },
  { value: 'iTerm2', label: 'iTerm2' },
  { value: 'Ghostty', label: 'Ghostty' },
  { value: 'WezTerm', label: 'WezTerm' },
  { value: 'Alacritty', label: 'Alacritty' }
];

export const SETTINGS_SECTIONS: SettingsSectionMeta[] = [
  { id: 'plugins', group: 'Setup', label: 'Providers', icon: Zap },
  { id: 'connections', group: 'Setup', label: 'Connections', icon: Server },
  { id: 'appearance', group: 'Interface', label: 'Appearance', icon: Palette },
  { id: 'editor', group: 'Workspace', label: 'Editor', icon: Type },
  { id: 'terminal', group: 'Workspace', label: 'Terminal', icon: SquareTerminal },
  { id: 'general', group: 'Application', label: 'General', icon: SlidersHorizontal },
  { id: 'agents', group: 'Application', label: 'Agents', icon: Sparkles },
  { id: 'helper', group: 'Application', label: 'Utility model', icon: Sparkles }
];

export const SETTINGS_ROWS: SettingsRowMeta[] = [
  {
    id: 'helper_auto_done_minutes',
    section: 'agents',
    card: 'Helper sessions',
    title: 'Mark finished helpers Done after',
    description: 'Minutes to wait on this machine; 0 means Never.',
    keywords: 'agents helpers sessions minutes done never'
  },
  {
    id: 'helpers_per_session',
    section: 'agents',
    card: 'Helper sessions',
    title: 'Helpers per session',
    description: 'Maximum unfinished helpers for each session on this machine.',
    keywords: 'agents helpers sessions limit'
  },
  {
    id: 'providers',
    section: 'plugins',
    card: 'AI Subscriptions',
    title: 'Providers',
    description: 'Turn on the AI subscriptions you use across this computer and your connected machines.',
    keywords: 'providers agents models sign in subscriptions'
  },
  {
    id: 'remote-connections',
    section: 'connections',
    card: 'Remote machines',
    title: 'Saved connections',
    description: 'Connect or disconnect an Assembly backend.',
    keywords: 'ssh workbox server remote reconnect'
  },
  {
    id: 'github-account',
    section: 'connections',
    card: 'GitHub',
    title: 'GitHub account',
    description: 'Sign in with GitHub for pull requests across local and remote workspaces.',
    keywords: 'github oauth pull requests pr sign in account token keychain'
  },
  {
    id: 'theme',
    section: 'appearance',
    card: 'Colors',
    title: 'Theme',
    description: 'Overall color scheme for the app.',
    keywords: 'dark light palette glass assembly houston dracula tokyo night graphite'
  },
  {
    id: 'ui-font',
    section: 'appearance',
    card: 'Text',
    title: 'Interface font',
    description: 'The face for labels, menus and messages.',
    keywords: 'typeface family inter manrope figtree sans'
  },
  {
    id: 'mono-font',
    section: 'appearance',
    card: 'Text',
    title: 'Code font',
    description: 'The face for paths, commands and code outside the editor.',
    keywords: 'typeface family monospace jetbrains fira geist'
  },
  {
    id: 'app-font-size',
    section: 'appearance',
    card: 'Text',
    title: 'Interface font size',
    description: 'Base size for chrome, labels and menus.',
    keywords: 'type scale bigger smaller'
  },
  {
    id: 'editor-font-family',
    section: 'editor',
    card: 'Text',
    title: 'Font family',
    description: 'Typeface used in the code editor.',
    keywords: 'monospace typeface'
  },
  {
    id: 'editor-font-size',
    section: 'editor',
    card: 'Text',
    title: 'Font size',
    description: 'Editor text size in pixels.',
    keywords: 'type scale'
  },
  {
    id: 'editor-line-height',
    section: 'editor',
    card: 'Text',
    title: 'Line height',
    description: 'Absolute line height in pixels.',
    keywords: 'spacing leading'
  },
  {
    id: 'editor-ligatures',
    section: 'editor',
    card: 'Text',
    title: 'Font ligatures',
    description: 'Render combined glyphs like => and !==.',
    keywords: 'glyphs arrows'
  },
  {
    id: 'terminal-font-family',
    section: 'terminal',
    card: 'Text',
    title: 'Font family',
    description: 'Typeface used in the embedded terminal.',
    keywords: 'monospace typeface'
  },
  {
    id: 'terminal-font-size',
    section: 'terminal',
    card: 'Text',
    title: 'Font size',
    description: 'Terminal text size in pixels.',
    keywords: 'type scale'
  },
  {
    id: 'terminal-line-height',
    section: 'terminal',
    card: 'Text',
    title: 'Line height',
    description: 'Line spacing multiplier (relative to font size).',
    keywords: 'spacing leading'
  },
  {
    id: 'terminal-cursor-blink',
    section: 'terminal',
    card: 'Behaviour',
    title: 'Cursor blink',
    description: 'Pulse the terminal cursor when idle.',
    keywords: 'caret flash'
  },
  {
    id: 'terminal-app',
    section: 'general',
    card: 'Outside the app',
    title: 'External terminal app',
    description: 'Used when opening a folder in a terminal.',
    keywords: 'warp iterm ghostty wezterm alacritty'
  },
  {
    id: 'problems-location',
    section: 'general',
    card: 'Panels',
    title: 'Where the problems list sits',
    description: 'The list of mistakes the language server has found in this project.',
    keywords: 'errors warnings bottom right hidden panel'
  },
  {
    id: 'language-servers',
    section: 'general',
    card: 'Supercharged',
    title: 'Supercharged',
    description:
      'One switch over every language server. Off stops the ones running and leaves files in Editor-only mode.',
    keywords: 'lsp intelligence typescript rust svelte roslyn memory off'
  },
  {
    id: 'csharp-language-server',
    section: 'general',
    card: 'Supercharged',
    title: 'C#',
    description:
      'Off saves about 800MB of memory. Reference counts and project-wide search keep working. What you lose is the squiggles under mistakes, and the precision of go-to-definition when a name is used in more than one place.',
    keywords: 'roslyn omnisharp intellisense memory'
  },
  {
    id: 'typescript-language-server',
    section: 'general',
    card: 'Supercharged',
    title: 'TypeScript / JavaScript',
    description: 'Allow the TypeScript language server while Supercharged is on.',
    keywords: 'typescript javascript ts js lsp'
  },
  {
    id: 'rust-language-server',
    section: 'general',
    card: 'Supercharged',
    title: 'Rust',
    description: 'Allow rust-analyzer while Supercharged is on.',
    keywords: 'rust rust-analyzer lsp'
  },
  {
    id: 'updates-auto-tools',
    section: 'general',
    card: 'Updates',
    title: 'Automatic tool updates',
    description:
      'Quietly keep provider CLIs and ACP adapters up to date when sessions are idle. Never interrupts active work or restarts Assembly.',
    keywords: 'automatic tool updates cli adapter background quiet track 1'
  },
  {
    id: 'updates-background-app',
    section: 'general',
    card: 'Updates',
    title: 'Background app updates',
    description:
      'Download and verify new Assembly desktop and remote host releases automatically; restart when you choose.',
    keywords: 'automatic background app download upgrade release desktop remote'
  },
  {
    id: 'updates-machines',
    section: 'general',
    card: 'Updates',
    title: 'Machines',
    description:
      'Review Assembly versions across this computer and connected remotes, check for updates, and restart safely.',
    keywords: 'machines updates desktop remote host check restart safety guard'
  },
  {
    id: 'helper-route',
    section: 'helper',
    card: 'Which model',
    title: 'Connection',
    description: 'Use your signed-in provider CLI. Choose API only if you want to use your own API key.',
    keywords: 'cli api connection transport'
  },
  {
    id: 'helper-vendor',
    section: 'helper',
    card: 'Which model',
    title: 'Service',
    description: 'The selected provider runs session titles, Inspect, and pull request review drafts.',
    keywords: 'provider vendor byok'
  },
  {
    id: 'helper-model',
    section: 'helper',
    card: 'Which model',
    title: 'Model',
    description: 'Choose the model used by the selected connection.',
    keywords: 'model cheap small utility'
  },
  {
    id: 'helper-key',
    section: 'helper',
    card: 'Connection',
    title: 'API key',
    description:
      'Used only when Connection is API. Stored in your login Keychain and never shown again after saving.',
    keywords: 'secret token keychain password credentials'
  },
  {
    id: 'helper-test',
    section: 'helper',
    card: 'Connection',
    title: 'Test',
    description: 'Makes one tiny call and says what came back.',
    keywords: 'check verify connection try'
  }
];

const ROWS_BY_ID = new Map(SETTINGS_ROWS.map((row) => [row.id, row]));

export function rowMeta(id: string): SettingsRowMeta {
  const meta = ROWS_BY_ID.get(id)!;
  if (id === 'providers') {
    return {
      ...meta,
      description: `Turn on the AI subscriptions you use across ${getLocalMachineLabel()} and your connected machines.`
    };
  }
  if (id === 'updates-machines') {
    return {
      ...meta,
      description: `Review Assembly versions across ${getLocalMachineLabel()} and connected remotes, check for updates, and restart safely.`
    };
  }
  return meta;
}

export function filterSettingsRows(query: string): Set<string> {
  const needle = query.trim().toLowerCase();
  const visible = new Set<string>();
  for (const row of SETTINGS_ROWS) {
    if (!needle) {
      visible.add(row.id);
      continue;
    }
    const sectionLabel = SETTINGS_SECTIONS.find((section) => section.id === row.section)?.label ?? '';
    const haystack =
      `${row.title} ${row.description} ${row.keywords} ${row.card} ${sectionLabel}`.toLowerCase();
    if (haystack.includes(needle)) visible.add(row.id);
  }
  return visible;
}

export function groupSectionCards(
  sectionId: string,
  matches: Set<string>
): { name: string; rowIds: string[] }[] {
  const cards: { name: string; rowIds: string[] }[] = [];
  for (const row of SETTINGS_ROWS) {
    if (row.section !== sectionId || !matches.has(row.id)) continue;
    const existing = cards.find((card) => card.name === row.card);
    if (existing) existing.rowIds.push(row.id);
    else cards.push({ name: row.card, rowIds: [row.id] });
  }
  return cards;
}
