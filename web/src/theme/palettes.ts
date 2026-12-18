// Adapted from VS Code's built-in Dark Modern, Light Modern, and Solarized Dark
// themes: https://github.com/microsoft/vscode/tree/main/extensions
// Keep the CSS fallbacks in styles/dark.css aligned with this default palette.
const darkColors = {
  '--bg': '#1f1f1f',
  '--panel': '#181818',
  '--panel-raised': '#252526',
  '--input': '#313131',
  '--text': '#cccccc',
  '--muted': '#9d9d9d',
  '--accent': '#4daafc',
  '--accent-strong': '#0078d4',
  '--border': '#3c3c3c',
  '--ok': '#89d185',
  '--warn': '#cca700',
  '--err': '#f48771',
  '--code-bg': '#1f1f1f',
  '--code-text': '#cccccc',
  '--btn-border': '#0078d4',
  '--btn-hover-bg': '#026ec1',
  '--btn-hover-border': '#026ec1',
  '--btn-danger-bg': '#a1260d',
  '--btn-danger-border': '#a1260d',
  '--btn-danger-hover-bg': '#b82e14',
  '--nav-active-border': '#0078d4',
  '--nav-hover': '#2a2d2e',
  '--row-hover': '#2a2d2e',
  '--row-selected': '#37373d',
  '--card-alt': '#202020',
  '--table-header-bg': '#2b2b2b',
  '--table-header-text': '#cccccc',
  '--diff-heading-bg': '#252526',
  '--diff-line-number': '#858585',
  '--diff-scrollbar-thumb': '#6e6e6e',
  '--diff-different': '#e2c08d',
  '--diff-removed-bg': 'rgba(255, 0, 0, .12)',
  '--diff-removed-text': '#f48771',
  '--diff-removed-chunk': 'rgba(255, 0, 0, .2)',
  '--diff-added-bg': 'rgba(155, 185, 85, .15)',
  '--diff-added-text': '#b5cea8',
  '--diff-added-chunk': 'rgba(155, 185, 85, .25)',
  '--on-accent': '#ffffff',
  '--log-text': '#89d185',
}

export type PaletteId = 'dark' | 'light' | 'forest'
export type PaletteColors = Record<keyof typeof darkColors, string>

export interface ThemePalette {
  id: PaletteId
  label: string
  description: string
  colorScheme: 'light' | 'dark'
  colors: PaletteColors
}

export const THEME_PALETTES: ThemePalette[] = [
  { id: 'dark', label: 'Dark', description: 'VS Code Dark Modern: charcoal surfaces and blue accents.', colorScheme: 'dark', colors: darkColors },
  {
    id: 'light', label: 'Light', description: 'VS Code Light Modern: clean whites and crisp blue accents.', colorScheme: 'light',
    colors: {
      '--bg': '#f8f8f8',
      '--panel': '#ffffff',
      '--panel-raised': '#e5e5e5',
      '--input': '#ffffff',
      '--text': '#3b3b3b',
      '--muted': '#616161',
      '--accent': '#005fb8',
      '--accent-strong': '#005fb8',
      '--border': '#cecece',
      '--ok': '#176f2c',
      '--warn': '#895503',
      '--err': '#a1260d',
      '--code-bg': '#ffffff',
      '--code-text': '#3b3b3b',
      '--btn-border': '#005fb8',
      '--btn-hover-bg': '#0258a8',
      '--btn-hover-border': '#0258a8',
      '--btn-danger-bg': '#a1260d',
      '--btn-danger-border': '#a1260d',
      '--btn-danger-hover-bg': '#8f210b',
      '--nav-active-border': '#005fb8',
      '--nav-hover': '#e8e8e8',
      '--row-hover': '#f2f2f2',
      '--row-selected': '#e5ebf1',
      '--card-alt': '#f8f8f8',
      '--table-header-bg': '#f3f3f3',
      '--table-header-text': '#3b3b3b',
      '--diff-heading-bg': '#f3f3f3',
      '--diff-line-number': '#6e7681',
      '--diff-scrollbar-thumb': '#a6a6a6',
      '--diff-different': '#895503',
      '--diff-removed-bg': 'rgba(255, 0, 0, .08)',
      '--diff-removed-text': '#a1260d',
      '--diff-removed-chunk': 'rgba(255, 0, 0, .16)',
      '--diff-added-bg': 'rgba(155, 185, 85, .18)',
      '--diff-added-text': '#176f2c',
      '--diff-added-chunk': 'rgba(155, 185, 85, .3)',
      '--on-accent': '#ffffff',
      '--log-text': '#176f2c',
    },
  },
  {
    id: 'forest', label: 'Forest', description: 'Inspired by VS Code Solarized Dark: deep teal and muted greens.', colorScheme: 'dark',
    colors: {
      '--bg': '#002b36',
      '--panel': '#00212b',
      '--panel-raised': '#073642',
      '--input': '#003847',
      '--text': '#c3d3d4',
      '--muted': '#93a1a1',
      '--accent': '#4ec9b0',
      '--accent-strong': '#196e6c',
      '--border': '#2a515b',
      '--ok': '#b3c76b',
      '--warn': '#d7ba7d',
      '--err': '#f48771',
      '--code-bg': '#002b36',
      '--code-text': '#93a1a1',
      '--btn-border': '#2aa198',
      '--btn-hover-bg': '#207f7a',
      '--btn-hover-border': '#2aa198',
      '--btn-danger-bg': '#a1260d',
      '--btn-danger-border': '#a1260d',
      '--btn-danger-hover-bg': '#b82e14',
      '--nav-active-border': '#2aa198',
      '--nav-hover': '#003847',
      '--row-hover': '#003847',
      '--row-selected': '#004052',
      '--card-alt': '#002b36',
      '--table-header-bg': '#073642',
      '--table-header-text': '#c3d3d4',
      '--diff-heading-bg': '#073642',
      '--diff-line-number': '#839496',
      '--diff-scrollbar-thumb': '#586e75',
      '--diff-different': '#d7ba7d',
      '--diff-removed-bg': 'rgba(220, 50, 47, .15)',
      '--diff-removed-text': '#f48771',
      '--diff-removed-chunk': 'rgba(220, 50, 47, .25)',
      '--diff-added-bg': 'rgba(133, 153, 0, .15)',
      '--diff-added-text': '#b3c76b',
      '--diff-added-chunk': 'rgba(133, 153, 0, .25)',
      '--on-accent': '#ffffff',
      '--log-text': '#b3c76b',
    },
  },
]

export type ThemeOverrides = Record<string, string>
export interface AppearancePreferences { palette: PaletteId; overrides: ThemeOverrides }
export const DEFAULT_APPEARANCE: AppearancePreferences = { palette: 'dark', overrides: {} }

export function normalizeAppearance(value: unknown): AppearancePreferences {
  if (!value || typeof value !== 'object') return DEFAULT_APPEARANCE
  const saved = value as Record<string, unknown>
  const palette = THEME_PALETTES.find(p => p.id === saved.palette)?.id ?? 'dark'
  // Older accounts stored a flat map of color overrides on the original dark palette.
  const overrides = saved.overrides && typeof saved.overrides === 'object' ? saved.overrides : saved
  return {
    palette,
    overrides: Object.fromEntries(Object.entries(overrides).filter(([key, color]) =>
      Object.hasOwn(darkColors, key) && typeof color === 'string' && color.trim().length > 0)),
  }
}
