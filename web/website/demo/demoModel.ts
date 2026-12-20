import { compareQueryResults } from '../../src/sql/queryComparison'

export const engines = ['SQL Server', 'PostgreSQL', 'MySQL'] as const
export type Engine = typeof engines[number]
export const environments = ['Development', 'Testing', 'Production'] as const
export type Environment = typeof environments[number]
export const presets = ['All inventory', 'Low stock'] as const
export type Preset = typeof presets[number]

type InventoryRow = [number, string, number]
const inventory:Record<Environment, InventoryRow[]> = {
  Development: [[1, 'Pencils', 12], [2, 'Notebooks', 8], [3, 'Folders', 5], [4, 'Staplers', 2]],
  Testing: [[1, 'Pencils', 12], [2, 'Notebooks', 15], [3, 'Folders', 5], [5, 'Markers', 4]],
  Production: [[1, 'Pencils', 10], [2, 'Notebooks', 8], [4, 'Staplers', 2], [6, 'Labels', 20]],
}

function table(engine:Engine) {
  return engine === 'SQL Server' ? '[dbo].[inventory]' : engine === 'PostgreSQL' ? 'public.inventory' : '`inventory`'
}

export function querySql(engine:Engine, preset:Preset) {
  return `SELECT id, item, quantity\nFROM ${table(engine)}${preset === 'Low stock' ? '\nWHERE quantity < 10' : ''}\nORDER BY id;`
}

export function queryResult(environment:Environment, preset:Preset) {
  return { columns:['id', 'item', 'quantity'], rows:inventory[environment].filter(row => preset === 'All inventory' || row[2] < 10) }
}

export function compareInventory(baseline:Environment, candidate:Environment, preset:Preset) {
  return compareQueryResults(queryResult(baseline, preset), queryResult(candidate, preset), [JSON.stringify(['id', 1])])
}

export function schemaDefinition(engine:Engine, applied:boolean) {
  return `CREATE TABLE ${table(engine)} (\n  id INT NOT NULL PRIMARY KEY,\n  item VARCHAR(100) NOT NULL,\n  quantity INT NOT NULL${applied ? ',\n  reorder_point INT NULL' : ''}\n);`
}

export function migrationScript(engine:Engine) {
  const add = engine === 'SQL Server' ? 'ADD' : 'ADD COLUMN'
  const transaction = engine === 'MySQL' ? '-- +migrate Transaction External\n' : ''
  return `${transaction}-- +migrate Up\nALTER TABLE ${table(engine)} ${add} reorder_point INT NULL;\n\n-- +migrate Down\nALTER TABLE ${table(engine)} DROP COLUMN reorder_point;`
}

export type RolloutPhase = 'draft'|'checked'|'requested'|'approved'|'completed'
export type RolloutState = { phase:RolloutPhase; applied:Environment[]; events:string[] }
export type RolloutAction = 'check'|'request'|'approve'|'advance'
export function initialRollout():RolloutState {
  return { phase:'draft', applied:[], events:['Draft created from the synthetic release schema.'] }
}
export function rolloutTransition(state:RolloutState, action:RolloutAction, engine:Engine):RolloutState {
  const next = (phase:RolloutPhase, message:string, applied = state.applied):RolloutState =>
    ({ phase, applied, events:[...state.events, message] })
  if (action === 'check' && state.phase === 'draft') return next('checked', `Simulated ${engine} preflight passed.`)
  if (action === 'request' && state.phase === 'checked') return next('requested', 'Approval requested from the demo reviewer.')
  if (action === 'approve' && state.phase === 'requested') return next('approved', 'Demo reviewer approved the staged rollout.')
  if (action === 'advance' && state.phase === 'approved') {
    const environment = environments[state.applied.length]
    if (!environment) return state
    const applied = [...state.applied, environment]
    return next(applied.length === environments.length ? 'completed' : 'approved',
      `Simulated migration applied to ${environment}. No database was contacted.`, applied)
  }
  return state
}
