import type * as api from '../../../src/api'
import type { DatabaseEngine } from '../../../src/connections'

// Migration files as the server reads them: Up and Down sections, versions, hashes and the advisory checks.

export type MigrationFile = { file:string, content:string, modifiedAt:string } & api.MigrationMetadata
export type Migration = { file:string, version:string, up:string, down:string, hash:string, mode:'Atomic' | 'External' }

export async function sha256(text:string) {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text))
  return [...new Uint8Array(digest)].map(byte => byte.toString(16).padStart(2, '0')).join('').toUpperCase()
}
export const versionOf = (file:string) => file.split(/[\\/]/).at(-1)!.split('_')[0]

export async function parseMigration({ file, content }:Pick<MigrationFile, 'file' | 'content'>):Promise<Migration> {
  const up = /^\s*--\s*\+migrate\s+Up\s*$/im.exec(content)
  const down = /^\s*--\s*\+migrate\s+Down\s*$/im.exec(content)
  const mode = /^\s*--\s*\+migrate\s+Transaction\s+External\s*$/im.test(content) ? 'External' : 'Atomic'
  const upSql = up ? content.slice(up.index + up[0].length, down && down.index > up.index ? down.index : undefined) : down ? '' : content
  const downSql = down ? content.slice(down.index + down[0].length, up && up.index > down.index ? up.index : undefined) : ''
  return { file, version:versionOf(file), up:upSql.trim(), down:downSql.trim(), mode, hash:await sha256((mode === 'External' ? 'external\0' : '') + upSql.trim()) }
}
export async function loadMigrations(files:MigrationFile[]) {
  const migrations = await Promise.all(files.map(parseMigration))
  return migrations.sort((left, right) => left.version < right.version ? -1 : left.version > right.version ? 1 : 0)
}

/** Blanks comments and literals so that the checks below only see SQL. */
function code(sql:string) {
  return sql.replace(/--[^\n]*|\/\*[\s\S]*?\*\/|'(?:''|[^'])*'/g, text => text.replace(/[^\n]/g, ' '))
}
const changesSchema = (sql:string) => /\b(CREATE|ALTER|DROP)\s+(OR\s+(ALTER|REPLACE)\s+)?(TABLE|VIEW)\b/i.test(code(sql))
/** MySQL cannot undo a schema change with a transaction, so a script that has one must say so. */
export function transactionProblem(migration:Migration, engine:DatabaseEngine) {
  return engine === 'mysql' && migration.mode === 'Atomic' && (changesSchema(migration.up) || changesSchema(migration.down)) 
    ? `MySQL migration ${migration.version} requires -- +migrate Transaction External for DDL and non-DML statements.` : undefined
}

const checks:[RegExp, api.MigrationFinding['severity'], string, string][] = [
  [/\bDROP\s+TABLE\b/gi, 'High', 'DROP_TABLE', 'Drops a table; its rows are lost.'],
  [/\bDROP\s+COLUMN\b/gi, 'High', 'DROP_COLUMN', 'Drops a column; its data is lost.'],
  [/\bTRUNCATE\s+TABLE\b/gi, 'High', 'TRUNCATE', 'Removes every row from a table.'],
  [/\bDELETE\s+(?:FROM\s+)?[^\s;]+\s*(?:;|$)/gi, 'High', 'DELETE_WITHOUT_WHERE', 'DELETE has no WHERE clause and removes every row.'],
  [/\bUPDATE\s+(?:(?!\bWHERE\b)[^;])+(?:;|$)/gi, 'Warning', 'UPDATE_WITHOUT_WHERE', 'UPDATE has no WHERE clause and changes every row.'],
  [/\bALTER\s+COLUMN\b/gi, 'Warning', 'ALTER_COLUMN', 'ALTER COLUMN can rewrite the table, hold a long schema lock, or truncate data.'],
  [/\bDROP\s+VIEW\b/gi, 'Info', 'DROP_PROGRAMMABILITY', 'Drops a view, procedure, function or trigger; usually recreated right after.'],
]
function checkScript(sql:string):api.MigrationFinding[] {
  const text = code(sql)
  return checks.flatMap(([pattern, severity, code, message]) => [...text.matchAll(pattern)].map(match => ({ severity, code, message, line:text.slice(0, match.index).split('\n').length })))
}

export function findingsFor(migration:Migration, engine:DatabaseEngine, direction:'Up' | 'Down'):api.MigrationFinding[] {
  const findings:api.MigrationFinding[] = []
  if (migration.mode === 'External') findings.push({ severity:'High', code:'EXTERNAL_TRANSACTION_MODE', message:'External scripts may commit independently of migration history; transaction simulation is unavailable. Review recovery before deployment.' })
  const problem = transactionProblem(migration, engine)
  if (problem) findings.push({ severity:'High', code:'NATIVE_TRANSACTION_POLICY', message:problem })
  if (engine === 'sqlserver') findings.push(...checkScript(direction === 'Up' ? migration.up : migration.down))
  if (direction === 'Up' && !migration.down) findings.push({ severity:'Warning', code:'NO_DOWN', message:'There is no Down script: this migration cannot be rolled back, and a partial failure on other connections cannot be compensated here.' })
  if (engine !== 'sqlserver') findings.push({ severity:'Info', code:'NATIVE_CHECK_SCOPE', message:'Native checks cover transaction policy, not full SQL syntax, permissions or data-loss risks. Review and test on a disposable database.' })
  return findings
}
export function lint(migration:Migration, engine:DatabaseEngine):api.MigrationLint {
  const known = new Set(['EXTERNAL_TRANSACTION_MODE', 'NATIVE_TRANSACTION_POLICY', 'NATIVE_CHECK_SCOPE'])
  const findings = [...findingsFor(migration, engine, 'Up'), ...(migration.down ? findingsFor(migration, engine, 'Down').filter(item => !known.has(item.code)).map(item => ({ ...item, message:`(Down script) ${item.message}` })) : [])]
  const worst = (['High', 'Warning', 'Info'] as const).find(severity => findings.some(item => item.severity === severity)) ?? null
  return { version:migration.version, file:migration.file, worst, findings }
}

export async function adapt(content:string, file:string, engine:DatabaseEngine):Promise<api.MigrationAdaptation> {
  const migration = await parseMigration({ file, content })
  if (!transactionProblem(migration, engine)) return { sql:content, mode:migration.mode, deployable:true, changed:false, changes:[], warnings:[] }
  return { sql:`-- +migrate Transaction External\n${/^\s*--\s*\+migrate\s+Up\s*$/im.test(content) ? '' : '-- +migrate Up\n'}${content}`, mode:'External', deployable:true, changed:true,
    changes:['Declared the External transaction mode, because MySQL commits schema changes implicitly.'], warnings:['A failure can leave part of this script applied. Review recovery before deployment.'] }
}
