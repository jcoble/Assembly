/**
 * themeRegistryPalettes.ts — shared editor/terminal theme types and Monaco/CodeMirror
 * token palettes split out of `themeRegistry.ts` to keep every file well under 600 lines.
 */

/** One syntax-colouring rule in a Monaco theme. Colors are bare hex, no `#`. */
export type MonacoTokenRule = {
  token: string;
  foreground?: string;
  background?: string;
  fontStyle?: string;
};

/** A Monaco theme object passed to `defineTheme`. */
export type MonacoThemeDefinition = {
  id: string;
  base: 'vs' | 'vs-dark' | 'hc-black' | 'hc-light';
  inherit: boolean;
  rules: MonacoTokenRule[];
  encodedTokensColors?: string[];
  colors: Record<string, string>;
};

/**
 * Ghostty's theme, written out by hand rather than imported from `ghostty-web`
 * so this file stays free of dependencies and can be read by a plain Node test.
 */
export type TerminalTheme = {
  background: string;
  foreground: string;
  cursor: string;
  cursorAccent: string;
  selectionBackground: string;
  selectionForeground: string;
  black: string;
  red: string;
  green: string;
  yellow: string;
  blue: string;
  magenta: string;
  cyan: string;
  white: string;
  brightBlack: string;
  brightRed: string;
  brightGreen: string;
  brightYellow: string;
  brightBlue: string;
  brightMagenta: string;
  brightCyan: string;
  brightWhite: string;
};

export const HOUSTON_MONACO: MonacoThemeDefinition = {
  id: 'houston',
  base: 'vs-dark',
  inherit: true,
  rules: [
    { token: 'comment', foreground: '8f9199', fontStyle: 'italic' },
    { token: 'comment.doc', foreground: 'a3a6af', fontStyle: 'italic' },
    { token: 'constant', foreground: '54b9ff' },
    { token: 'class', foreground: '00daef' },
    { token: 'delimiter', foreground: 'eef0f9' },
    { token: 'delimiter.angle', foreground: 'b7afff' },
    { token: 'delimiter.bracket', foreground: 'eef0f9' },
    { token: 'delimiter.curly', foreground: 'eef0f9' },
    { token: 'delimiter.parenthesis', foreground: 'eef0f9' },
    { token: 'delimiter.square', foreground: 'eef0f9' },
    { token: 'enum', foreground: 'b7afff' },
    { token: 'function', foreground: '00daef' },
    { token: 'identifier', foreground: '4bf3c8' },
    { token: 'interface', foreground: 'b7afff' },
    { token: 'invalid', foreground: 'f06788' },
    { token: 'keyword.async', foreground: '54b9ff', fontStyle: 'bold' },
    { token: 'keyword.await', foreground: '54b9ff', fontStyle: 'bold' },
    { token: 'keyword.class', foreground: 'ff6d91', fontStyle: 'bold' },
    { token: 'keyword.const', foreground: '54b9ff', fontStyle: 'bold' },
    { token: 'keyword.function', foreground: 'ff6d91', fontStyle: 'bold' },
    { token: 'keyword.interface', foreground: 'ff6d91', fontStyle: 'bold' },
    { token: 'keyword.namespace', foreground: 'ff6d91', fontStyle: 'bold' },
    { token: 'keyword.new', foreground: 'ff6d91', fontStyle: 'bold' },
    { token: 'keyword.private', foreground: '54b9ff', fontStyle: 'bold' },
    { token: 'keyword.public', foreground: '54b9ff', fontStyle: 'bold' },
    { token: 'keyword.return', foreground: '54b9ff', fontStyle: 'bold' },
    { token: 'keyword.static', foreground: '54b9ff', fontStyle: 'bold' },
    { token: 'keyword.type', foreground: 'ff6d91', fontStyle: 'bold' },
    { token: 'keyword.using', foreground: 'ff6d91', fontStyle: 'bold' },
    { token: 'keyword.var', foreground: '54b9ff', fontStyle: 'bold' },
    { token: 'keyword', foreground: '54b9ff' },
    { token: 'keyword.control', foreground: '54b9ff' },
    { token: 'keyword.operator', foreground: 'eef0f9' },
    { token: 'method', foreground: '00daef' },
    { token: 'namespace', foreground: 'acafff' },
    { token: 'number', foreground: 'ffd493' },
    { token: 'number.binary', foreground: 'ffd493' },
    { token: 'number.float', foreground: 'ffd493' },
    { token: 'number.hex', foreground: 'ffd493' },
    { token: 'operator', foreground: 'eef0f9' },
    { token: 'regexp', foreground: 'eef0f9' },
    { token: 'regexp.escape', foreground: 'ffd493' },
    { token: 'regexp.escape.control', foreground: 'ff6d91' },
    { token: 'string', foreground: 'ffd493' },
    { token: 'string.escape', foreground: '54b9ff' },
    { token: 'string.invalid', foreground: 'f06788' },
    { token: 'string.quote', foreground: 'ffd493' },
    { token: 'type', foreground: 'acafff' },
    { token: 'type.identifier', foreground: 'acafff' },
    { token: 'variable', foreground: '4bf3c8' },
    { token: 'variable.predefined', foreground: 'acafff' }
  ],
  encodedTokensColors: [
    '#eef0f9',
    '#8f9199',
    '#54b9ff',
    '#ff6d91',
    '#00daef',
    '#4bf3c8',
    '#acafff',
    '#b7afff',
    '#ffd493',
    '#f06788'
  ],
  colors: {
    'editor.background': '#17191e',
    'editor.findMatchBackground': '#515c6a',
    'editor.findMatchBorder': '#74879f',
    'editor.findMatchHighlightBackground': '#ea5c0055',
    'editor.findMatchHighlightBorder': '#ffffff00',
    'editor.findRangeHighlightBackground': '#23262d',
    'editor.findRangeHighlightBorder': '#b2434300',
    'editor.foldBackground': '#ad5dca26',
    'editor.foreground': '#eef0f9',
    'editor.hoverHighlightBackground': '#5495d740',
    'editor.inactiveSelectionBackground': '#2a2d34',
    'editor.lineHighlightBackground': '#23262d',
    'editor.lineHighlightBorder': '#ffffff00',
    'editor.rangeHighlightBackground': '#ffffff0b',
    'editor.rangeHighlightBorder': '#ffffff00',
    'editor.selectionBackground': '#ad5dca44',
    'editor.selectionHighlightBackground': '#add6ff34',
    'editor.selectionHighlightBorder': '#495f77',
    'editor.wordHighlightBackground': '#494949b8',
    'editor.wordHighlightStrongBackground': '#004972b8',
    'editorBracketMatch.background': '#545864',
    'editorBracketMatch.border': '#ffffff00',
    'editorCursor.background': '#000000',
    'editorCursor.foreground': '#aeafad',
    'editorGutter.addedBackground': '#4bf3c8',
    'editorGutter.background': '#17191e',
    'editorGutter.commentRangeForeground': '#545864',
    'editorGutter.deletedBackground': '#f06788',
    'editorGutter.foldingControlForeground': '#545864',
    'editorGutter.modifiedBackground': '#54b9ff',
    'editorLineNumber.activeForeground': '#858b98',
    'editorLineNumber.foreground': '#545864',
    'editorSuggestWidget.background': '#252526',
    'editorSuggestWidget.border': '#454545',
    'editorSuggestWidget.foreground': '#d4d4d4',
    'editorSuggestWidget.highlightForeground': '#0097fb',
    'editorSuggestWidget.selectedBackground': '#062f4a',
    'editorWidget.background': '#343841',
    'editorWidget.foreground': '#ffffff',
    'editorWidget.resizeBorder': '#cc75f4',
    'minimap.background': '#17191e',
    'scrollbarSlider.activeBackground': '#54b9ff66',
    'scrollbarSlider.background': '#54586466',
    'scrollbarSlider.hoverBackground': '#545864B3'
  }
};

export const DRACULA_MONACO: MonacoThemeDefinition = {
  id: 'dracula',
  base: 'vs-dark',
  inherit: true,
  rules: [
    { token: 'comment', foreground: '6272a4', fontStyle: 'italic' },
    { token: 'comment.doc', foreground: '6272a4', fontStyle: 'italic' },
    { token: 'constant', foreground: 'bd93f9' },
    { token: 'class', foreground: '50fa7b' },
    { token: 'delimiter', foreground: 'f8f8f2' },
    { token: 'delimiter.angle', foreground: '8be9fd' },
    { token: 'delimiter.bracket', foreground: 'f8f8f2' },
    { token: 'delimiter.curly', foreground: 'f8f8f2' },
    { token: 'delimiter.parenthesis', foreground: 'f8f8f2' },
    { token: 'delimiter.square', foreground: 'f8f8f2' },
    { token: 'enum', foreground: '8be9fd' },
    { token: 'function', foreground: '50fa7b' },
    { token: 'identifier', foreground: 'f8f8f2' },
    { token: 'interface', foreground: '8be9fd' },
    { token: 'invalid', foreground: 'ff5555' },
    { token: 'keyword.async', foreground: 'bd93f9', fontStyle: 'bold' },
    { token: 'keyword.await', foreground: 'bd93f9', fontStyle: 'bold' },
    { token: 'keyword.class', foreground: 'ff79c6', fontStyle: 'bold' },
    { token: 'keyword.const', foreground: 'bd93f9', fontStyle: 'bold' },
    { token: 'keyword.function', foreground: 'ff79c6', fontStyle: 'bold' },
    { token: 'keyword.interface', foreground: 'ff79c6', fontStyle: 'bold' },
    { token: 'keyword.namespace', foreground: 'ff79c6', fontStyle: 'bold' },
    { token: 'keyword.new', foreground: 'ff79c6', fontStyle: 'bold' },
    { token: 'keyword.private', foreground: 'bd93f9', fontStyle: 'bold' },
    { token: 'keyword.public', foreground: 'bd93f9', fontStyle: 'bold' },
    { token: 'keyword.return', foreground: 'bd93f9', fontStyle: 'bold' },
    { token: 'keyword.static', foreground: 'bd93f9', fontStyle: 'bold' },
    { token: 'keyword.type', foreground: 'ff79c6', fontStyle: 'bold' },
    { token: 'keyword.using', foreground: 'ff79c6', fontStyle: 'bold' },
    { token: 'keyword.var', foreground: 'bd93f9', fontStyle: 'bold' },
    { token: 'keyword', foreground: 'bd93f9' },
    { token: 'keyword.control', foreground: 'bd93f9' },
    { token: 'keyword.operator', foreground: 'ff79c6' },
    { token: 'method', foreground: '50fa7b' },
    { token: 'namespace', foreground: '8be9fd' },
    { token: 'number', foreground: 'bd93f9' },
    { token: 'number.binary', foreground: 'bd93f9' },
    { token: 'number.float', foreground: 'bd93f9' },
    { token: 'number.hex', foreground: 'bd93f9' },
    { token: 'operator', foreground: 'ff79c6' },
    { token: 'regexp', foreground: 'f1fa8c' },
    { token: 'regexp.escape', foreground: 'ff79c6' },
    { token: 'regexp.escape.control', foreground: 'ff79c6' },
    { token: 'string', foreground: 'f1fa8c' },
    { token: 'string.escape', foreground: 'ff79c6' },
    { token: 'string.invalid', foreground: 'ff5555' },
    { token: 'string.quote', foreground: 'f1fa8c' },
    { token: 'type', foreground: '8be9fd' },
    { token: 'type.identifier', foreground: '8be9fd' },
    { token: 'variable', foreground: 'f8f8f2' },
    { token: 'variable.predefined', foreground: 'bd93f9' }
  ],
  encodedTokensColors: [
    '#f8f8f2',
    '#6272a4',
    '#bd93f9',
    '#ff79c6',
    '#50fa7b',
    '#f8f8f2',
    '#8be9fd',
    '#8be9fd',
    '#f1fa8c',
    '#ff5555'
  ],
  colors: {
    'editor.background': '#282a36',
    'editor.findMatchBackground': '#44475a',
    'editor.findMatchBorder': '#6272a4',
    'editor.findMatchHighlightBackground': '#ffb86c55',
    'editor.findMatchHighlightBorder': '#ffffff00',
    'editor.findRangeHighlightBackground': '#343746',
    'editor.findRangeHighlightBorder': '#b2434300',
    'editor.foldBackground': '#44475a55',
    'editor.foreground': '#f8f8f2',
    'editor.hoverHighlightBackground': '#6272a466',
    'editor.inactiveSelectionBackground': '#3a3d4d',
    'editor.lineHighlightBackground': '#343746',
    'editor.lineHighlightBorder': '#ffffff00',
    'editor.rangeHighlightBackground': '#ffffff0b',
    'editor.rangeHighlightBorder': '#ffffff00',
    'editor.selectionBackground': '#44475a99',
    'editor.selectionHighlightBackground': '#6272a444',
    'editor.selectionHighlightBorder': '#6272a4',
    'editor.wordHighlightBackground': '#44475ab8',
    'editor.wordHighlightStrongBackground': '#6272a4b8',
    'editorBracketMatch.background': '#6272a4',
    'editorBracketMatch.border': '#ffffff00',
    'editorCursor.background': '#000000',
    'editorCursor.foreground': '#f8f8f2',
    'editorGutter.addedBackground': '#50fa7b',
    'editorGutter.background': '#282a36',
    'editorGutter.commentRangeForeground': '#6272a4',
    'editorGutter.deletedBackground': '#ff5555',
    'editorGutter.foldingControlForeground': '#6272a4',
    'editorGutter.modifiedBackground': '#bd93f9',
    'editorLineNumber.activeForeground': '#f8f8f2',
    'editorLineNumber.foreground': '#6272a4',
    'editorSuggestWidget.background': '#282a36',
    'editorSuggestWidget.border': '#44475a',
    'editorSuggestWidget.foreground': '#f8f8f2',
    'editorSuggestWidget.highlightForeground': '#8be9fd',
    'editorSuggestWidget.selectedBackground': '#44475a',
    'editorWidget.background': '#343746',
    'editorWidget.foreground': '#ffffff',
    'editorWidget.resizeBorder': '#bd93f9',
    'minimap.background': '#282a36',
    'scrollbarSlider.activeBackground': '#bd93f966',
    'scrollbarSlider.background': '#6272a466',
    'scrollbarSlider.hoverBackground': '#6272a4b3'
  }
};
