import React, { createContext, useContext, useMemo } from 'react'
import { useAccountPreference } from './useAccountPreference'

export interface AppPreferences {
  /** Page opened when the address names no page. Validated against the navigation where it is used. */
  startPage: string
  /** Workspace opened after sign-in. Empty means the server's choice, which is the personal workspace. */
  defaultWorkspace: string
}

export const APP_PREFERENCE_KEY = 'app'
export const DEFAULT_APP_PREFERENCES: AppPreferences = { startPage: 'targets', defaultWorkspace: '' }

export function normalizeAppPreferences(value: any): AppPreferences {
  const text = (candidate: unknown, fallback: string) => typeof candidate === 'string' && candidate.length <= 100 ? candidate : fallback
  return {
    startPage: text(value?.startPage, DEFAULT_APP_PREFERENCES.startPage) || DEFAULT_APP_PREFERENCES.startPage,
    defaultWorkspace: text(value?.defaultWorkspace, DEFAULT_APP_PREFERENCES.defaultWorkspace),
  }
}

interface AppPreferencesContextValue {
  preferences: AppPreferences
  setPreferences: React.Dispatch<React.SetStateAction<AppPreferences>>
  ready: boolean
  error: string
}

const AppPreferencesContext = createContext<AppPreferencesContextValue | undefined>(undefined)

export function AppPreferencesProvider({ children }: { children: React.ReactNode }) {
  const { value: preferences, setValue: setPreferences, ready, error } = useAccountPreference(APP_PREFERENCE_KEY, DEFAULT_APP_PREFERENCES, normalizeAppPreferences)
  const value = useMemo(() => ({ preferences, setPreferences, ready, error }), [preferences, setPreferences, ready, error])
  return <AppPreferencesContext.Provider value={value}>{children}</AppPreferencesContext.Provider>
}

export function useAppPreferences() {
  const context = useContext(AppPreferencesContext)
  if (!context) throw new Error('useAppPreferences must be used within an AppPreferencesProvider')
  return context
}
