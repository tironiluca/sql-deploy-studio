import { useAccountPreference } from '../useAccountPreference'
import React, { createContext, useContext, useLayoutEffect, useMemo, useState } from 'react'
import type { IndentStyle, KeywordCase } from 'sql-formatter'
import type { SchemaCompareOptions } from '../api'
import { schemaObjectTypes } from '../schemaObjectTypes'
import { DEFAULT_QUERY_DEFAULTS, normalizeQueryDefaults, type QueryDefaults } from './queryDefaults'

export type SqlHighlightTheme = 'ocean' | 'sunset' | 'mono' | 'highContrast'

/** Personalized text size for the query workspace: object explorer, SQL editor, and results grid. */
export type QueryFontSize = 'small' | 'medium' | 'large'

export interface QueryFontSizeSpec { label: string, cssPx: number, monacoFontSize: number, monacoLineHeight: number }

/** 'medium' mirrors the sizes the query workspace used before this setting existed, so the
 *  default look is unchanged: 12px for the explorer/grid, and Monaco's prior fontSize/lineHeight. */
export const QUERY_FONT_SIZES: Record<QueryFontSize, QueryFontSizeSpec> = {
  small: { label: 'Small', cssPx: 11, monacoFontSize: 12, monacoLineHeight: 19 },
  medium: { label: 'Medium (default)', cssPx: 12, monacoFontSize: 14, monacoLineHeight: 22 },
  large: { label: 'Large', cssPx: 14, monacoFontSize: 16, monacoLineHeight: 25 },
}

export function queryFontSizeSpec(size: QueryFontSize): QueryFontSizeSpec {
  return QUERY_FONT_SIZES[size] ?? QUERY_FONT_SIZES.medium
}

/** Adds a style on top of sql-formatter's 'standard' layout: field alias before the value
 *  (`alias = expr` instead of `expr AS alias`), aligned equals signs within each SELECT
 *  list, and a leading comma at the start of each row. */
export type SqlIndentStyle = IndentStyle | 'leadingCommaAlias'

export interface SqlFormatPreferences {
  keywordCase: KeywordCase
  indentSize: number
  useTabs: boolean
  indentStyle: SqlIndentStyle
}

/** Schema Compare stores object scope and comparison rules as user preferences. */
export interface SchemaComparePreferences {
  includedObjectTypes: string[]
  options: SchemaCompareOptions
}

export interface SqlPreferences {
  highlightEnabled: boolean
  theme: SqlHighlightTheme
  queryFontSize: QueryFontSize
  format: SqlFormatPreferences
  schemaCompare: SchemaComparePreferences
  query: QueryDefaults
}

export const DEFAULT_SQL_PREFERENCES: SqlPreferences = {
  highlightEnabled: true,
  theme: 'ocean',
  queryFontSize: 'medium',
  format: { keywordCase: 'upper', indentSize: 2, useTabs: false, indentStyle: 'standard' },
  // Matches the supplied Azure Schema Compare profile: tables, views,
  // stored procedures, scalar/table-valued functions, synonyms, and alias
  // types have Exclude<Type> = False.  The profile excludes the remaining
  // object types supported by this app.
  schemaCompare: {
    includedObjectTypes: ['Table', 'View', 'StoredProcedure', 'Function', 'Synonym', 'UserDefinedType'],
    options: {
      ignoreCase: false, ignoreWhitespace: false, ignoreComments: false, ignoreIdentifierDelimiters: true,
      defaultSchema: 'dbo', ignoreDefaultSchemaQualifiers: false, ignoreColumnCollation: false,
      ignoreIdentitySeed: false, ignoreIncrement: false, ignoreWithNocheckOnCheckConstraints: false,
      ignoreWithNocheckOnForeignKeys: false,
      ignoreCheckConstraintValueOrder: false, matchSourceColumnOrder: false, blockOnPossibleDataLoss: false,
    },
  },
  query: DEFAULT_QUERY_DEFAULTS,
}

const STORAGE_KEY = 'sqlDeploy.sqlPreferences.v1'

export function normalizeSqlPreferences(parsed:any): SqlPreferences {
  try {
    if (!parsed || typeof parsed !== "object") return DEFAULT_SQL_PREFERENCES
    return {
      ...DEFAULT_SQL_PREFERENCES,
      ...parsed,
      format: { ...DEFAULT_SQL_PREFERENCES.format, ...(parsed?.format || {}) },
      schemaCompare: {
        ...DEFAULT_SQL_PREFERENCES.schemaCompare,
        ...(parsed?.schemaCompare || {}),
        // Older preferences have only object scope; retain defaults for missing rules.
        options: { ...DEFAULT_SQL_PREFERENCES.schemaCompare.options, ...(parsed?.schemaCompare?.options || {}) },
        // Ignore removed/unknown types in older or hand-edited preferences.
        includedObjectTypes: (parsed?.schemaCompare?.includedObjectTypes || DEFAULT_SQL_PREFERENCES.schemaCompare.includedObjectTypes)
          .filter((type: unknown): type is string => typeof type === 'string' && schemaObjectTypes.some(([value]) => value === type)),
      },
      // Older preferences have no query defaults.
      query: normalizeQueryDefaults(parsed?.query),
    }
  } catch {
    return DEFAULT_SQL_PREFERENCES
  }
}

interface SqlPreferencesContextValue {
  preferences: SqlPreferences
  accountError:string
  accountReady:boolean
  setPreferences: React.Dispatch<React.SetStateAction<SqlPreferences>>
  resetPreferences: () => void
}

const SqlPreferencesContext = createContext<SqlPreferencesContextValue | undefined>(undefined)

export function SqlPreferencesProvider({ children }: { children: React.ReactNode }) {
  const {value:preferences,setValue:setPreferences,error:accountError,ready:accountReady}=useAccountPreference('sql',DEFAULT_SQL_PREFERENCES,normalizeSqlPreferences)

  useLayoutEffect(() => {
    document.documentElement.dataset.sqlTheme = preferences.theme
    // Query workspace views (object explorer, editor, results grid) read this token for their base font size.
    document.documentElement.style.setProperty('--query-font-size', `${queryFontSizeSpec(preferences.queryFontSize).cssPx}px`)
  }, [preferences])

  const value = useMemo<SqlPreferencesContextValue>(() => ({
    preferences, accountError, accountReady,
    setPreferences,
    resetPreferences: () => setPreferences(DEFAULT_SQL_PREFERENCES),
  }), [preferences,accountError,accountReady])

  return <SqlPreferencesContext.Provider value={value}>{children}</SqlPreferencesContext.Provider>
}

export function useSqlPreferences() {
  const context = useContext(SqlPreferencesContext)
  if (!context) throw new Error('useSqlPreferences must be used within a SqlPreferencesProvider')
  return context
}
