/** Query page defaults, stored with the account's SQL preferences. */
export interface QueryDefaults {
  /** Start new Query sessions with word wrap on. */
  wordWrap: boolean
  /** Start new Query sessions with "Keep SQL history" on. */
  keepHistory: boolean
  /** Connection that new Query sessions start on, by workspace id. Connection ids belong to one workspace. */
  defaultConnections: Record<string, string>
}

export const DEFAULT_QUERY_DEFAULTS: QueryDefaults = { wordWrap: false, keepHistory: false, defaultConnections: {} }

const MAX_WORKSPACES = 100

export function normalizeQueryDefaults(value: any): QueryDefaults {
  const stored = value?.defaultConnections
  const entries = stored && typeof stored === 'object' && !Array.isArray(stored)
    ? Object.entries(stored).filter((entry): entry is [string, string] => !!entry[0] && typeof entry[1] === 'string' && !!entry[1]).slice(0, MAX_WORKSPACES)
    : []
  return { wordWrap: value?.wordWrap === true, keepHistory: value?.keepHistory === true, defaultConnections: Object.fromEntries(entries) }
}

/** The preferred connection when it is still available, otherwise the first one. */
export function defaultQueryTarget<T extends { id: string }>(targets: T[], preferredId?: string): T | undefined {
  return targets.find(target => target.id === preferredId) ?? targets[0]
}

/** Sets, or with no target clears, the default connection for one workspace. */
export function withDefaultConnection(defaults: QueryDefaults, workspaceId: string, targetId?: string): QueryDefaults {
  const others = Object.fromEntries(Object.entries(defaults.defaultConnections).filter(([id]) => id !== workspaceId))
  return { ...defaults, defaultConnections: targetId ? { ...others, [workspaceId]: targetId } : others }
}
