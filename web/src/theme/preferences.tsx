import { useAccountPreference } from '../useAccountPreference'
import React, { createContext, useContext, useLayoutEffect, useMemo } from 'react'
import { DEFAULT_APPEARANCE, THEME_PALETTES, normalizeAppearance, type PaletteId, type PaletteColors, type ThemeOverrides } from './palettes'

export interface ThemeTokenMeta {
  key: string
  label: string
  group: string
  type: 'color' | 'text'
}

export const THEME_TOKENS: ThemeTokenMeta[] = [
  { key: '--bg', label: 'Page background', group: 'Surfaces', type: 'color' },
  { key: '--panel', label: 'Panel', group: 'Surfaces', type: 'color' },
  { key: '--panel-raised', label: 'Raised panel', group: 'Surfaces', type: 'color' },
  { key: '--input', label: 'Input field', group: 'Surfaces', type: 'color' },
  { key: '--code-bg', label: 'Code background', group: 'Surfaces', type: 'color' },
  { key: '--border', label: 'Border', group: 'Surfaces', type: 'color' },

  { key: '--text', label: 'Text', group: 'Text', type: 'color' },
  { key: '--muted', label: 'Muted text', group: 'Text', type: 'color' },
  { key: '--code-text', label: 'Code text', group: 'Text', type: 'color' },

  { key: '--ok', label: 'Success', group: 'Status', type: 'color' },
  { key: '--warn', label: 'Warning', group: 'Status', type: 'color' },
  { key: '--err', label: 'Error / danger', group: 'Status', type: 'color' },

  { key: '--accent', label: 'Accent', group: 'Buttons & navigation', type: 'color' },
  { key: '--accent-strong', label: 'Accent (strong)', group: 'Buttons & navigation', type: 'color' },
  { key: '--btn-border', label: 'Button border', group: 'Buttons & navigation', type: 'color' },
  { key: '--btn-hover-bg', label: 'Button hover background', group: 'Buttons & navigation', type: 'color' },
  { key: '--btn-hover-border', label: 'Button hover border', group: 'Buttons & navigation', type: 'color' },
  { key: '--btn-danger-bg', label: 'Danger button background', group: 'Buttons & navigation', type: 'color' },
  { key: '--btn-danger-border', label: 'Danger button border', group: 'Buttons & navigation', type: 'color' },
  { key: '--btn-danger-hover-bg', label: 'Danger button hover background', group: 'Buttons & navigation', type: 'color' },
  { key: '--nav-active-border', label: 'Active nav border', group: 'Buttons & navigation', type: 'color' },
  { key: '--nav-hover', label: 'Menu hover', group: 'Buttons & navigation', type: 'color' },
  { key: '--row-hover', label: 'Table row hover', group: 'Buttons & navigation', type: 'color' },
  { key: '--row-selected', label: 'Selected row', group: 'Buttons & navigation', type: 'color' },
  { key: '--card-alt', label: 'Alternate card background', group: 'Buttons & navigation', type: 'color' },

  { key: '--table-header-bg', label: 'Table header background', group: 'Tables', type: 'color' },
  { key: '--table-header-text', label: 'Table header text', group: 'Tables', type: 'color' },

  { key: '--diff-heading-bg', label: 'Diff heading background', group: 'Schema diff', type: 'color' },
  { key: '--diff-line-number', label: 'Diff line number', group: 'Schema diff', type: 'color' },
  { key: '--diff-scrollbar-thumb', label: 'Diff scrollbar thumb', group: 'Schema diff', type: 'color' },
  { key: '--diff-different', label: 'Diff: "different" status', group: 'Schema diff', type: 'color' },
  { key: '--diff-removed-bg', label: 'Diff: removed line background', group: 'Schema diff', type: 'text' },
  { key: '--diff-removed-text', label: 'Diff: removed text', group: 'Schema diff', type: 'color' },
  { key: '--diff-removed-chunk', label: 'Diff: removed chunk highlight', group: 'Schema diff', type: 'text' },
  { key: '--diff-added-bg', label: 'Diff: added line background', group: 'Schema diff', type: 'text' },
  { key: '--diff-added-text', label: 'Diff: added text', group: 'Schema diff', type: 'color' },
  { key: '--diff-added-chunk', label: 'Diff: added chunk highlight', group: 'Schema diff', type: 'text' },
]

export const THEME_GROUPS: string[] = Array.from(new Set(THEME_TOKENS.map(t => t.group)))

interface ThemeContextValue {
  ready: boolean
  error: string
  overrides: ThemeOverrides
  palette: PaletteId
  colorScheme: 'light' | 'dark'
  setPalette: (palette: PaletteId) => void
  getValue: (key: string) => string
  setValue: (key: string, value: string) => void
  resetValue: (key: string) => void
  resetAll: () => void
}

const ThemeContext = createContext<ThemeContextValue | undefined>(undefined)

export function ThemeProvider({ children }: { children: React.ReactNode }) {
  const { value: preferences, setValue: setPreferences, ready, error } = useAccountPreference('appearance', DEFAULT_APPEARANCE, normalizeAppearance)
  const { palette, overrides } = preferences
  const selectedPalette = THEME_PALETTES.find(p => p.id === palette)!

  useLayoutEffect(() => {
    const root = document.documentElement
    root.dataset.palette = palette
    root.style.colorScheme = selectedPalette.colorScheme
    for (const [key, color] of Object.entries(selectedPalette.colors)) {
      root.style.setProperty(key, overrides[key] ?? color)
    }
  }, [selectedPalette, overrides])

  const value = useMemo<ThemeContextValue>(() => ({
    ready, error,
    overrides, palette, colorScheme: selectedPalette.colorScheme,
    setPalette: (palette) => setPreferences({ palette, overrides: {} }),
    getValue: (key) => overrides[key] ?? selectedPalette.colors[key as keyof PaletteColors] ?? '',
    setValue: (key, val) => setPreferences(p => ({ ...p, overrides: { ...p.overrides, [key]: val } })),
    resetValue: (key) => setPreferences(p => {
      if (!(key in p.overrides)) return p
      const next = { ...p.overrides }
      delete next[key]
      return { ...p, overrides: next }
    }),
    resetAll: () => setPreferences(p => ({ ...p, overrides: {} })),
  }), [preferences, ready, error, selectedPalette, setPreferences])

  return <ThemeContext.Provider value={value}>{children}</ThemeContext.Provider>
}

export function useTheme() {
  const context = useContext(ThemeContext)
  if (!context) throw new Error('useTheme must be used within a ThemeProvider')
  return context
}
