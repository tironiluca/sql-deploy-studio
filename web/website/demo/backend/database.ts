import type { DatabaseEngine } from '../../../src/connections'
import { quoteIdentifier } from '../../../src/sql/completion'
import { kindOf, parseSql, splitBatches, SqlError, unsupported } from './sqlParser'
import type { ColumnDefinition, Expression, Kind, Select, Statement, TableReference, Value } from './sqlParser'

// A small in-memory database for the demo: tables, foreign keys and views, with the SQL that sqlParser accepts.

export type Table = {
  schema:string, name:string, columns:ColumnDefinition[], primaryKey?:{ name:string, columns:string[] },
  foreignKeys:{ name:string, column:string, table:string, references:string }[], rows:Value[][],
}
export type View = { schema:string, name:string, text:string }
export type Database = { engine:DatabaseEngine, name:string, schema:string, tables:Table[], views:View[] }
export type ResultSet = { columns:string[], rows:Value[][] }
export type BatchResult = { startLine:number, endLine:number, sets:ResultSet[], affected?:number, error?:string, errorLine?:number }
export type Parameters = Record<string, Value>

type Relation = { columns:{ name:string, kind:Kind, type:string, table?:string }[], rows:Value[][] }
type Context = { database:Database, columns:Relation['columns'], row:Value[], group?:Value[][], parameters:Parameters }

export function createDatabase(engine:DatabaseEngine, name:string):Database {
  return { engine, name, schema:engine === 'sqlserver' ? 'dbo' : engine === 'postgresql' ? 'public' : name, tables:[], views:[] }
}
export function cloneDatabase(database:Database):Database { return structuredClone(database) }
function restore(database:Database, saved:Database) { database.tables = saved.tables; database.views = saved.views }

const same = (left:string, right:string) => left.toLowerCase() === right.toLowerCase()
export function qualified(database:Pick<Database, 'engine'>, schema:string, name:string) { return `${quoteIdentifier(schema, database.engine)}.${quoteIdentifier(name, database.engine)}` }
function matches(database:Database, item:{ schema:string, name:string }, name:string[]) {
  return same(item.name, name.at(-1)!) && same(item.schema, name.at(-2) || database.schema)
}
export function findTable(database:Database, name:string[]) { return database.tables.find(item => matches(database, item, name)) }
export function findView(database:Database, name:string[]) { return database.views.find(item => matches(database, item, name)) }
function missing(database:Database, name:string[], what = 'relation') {
  const text = name.join('.')
  return new SqlError(database.engine === 'sqlserver' ? `Invalid object name '${text}'.` : database.engine === 'postgresql' ? `${what} "${text}" does not exist` : `Table '${name.length > 1 ? text : `${database.schema}.${text}`}' doesn't exist`)
}
function requireTable(database:Database, name:string[]) {
  const table = findTable(database, name)
  if (table) return table
  throw findView(database, name) ? unsupported('Changing data through a view') : missing(database, name)
}

const aggregates = new Set(['COUNT', 'SUM', 'AVG', 'MIN', 'MAX'])
function children(expression:Expression):Expression[] {
  const present = (...items:(Expression | undefined)[]) => items.filter(item => !!item) as Expression[]
  switch (expression.k) {
    case 'unary': case 'isNull': case 'cast': return [expression.value]
    case 'binary': return [expression.left, expression.right]
    case 'in': return [expression.value, ...expression.list]
    case 'between': return [expression.value, expression.low, expression.high]
    case 'like': return [expression.value, expression.pattern]
    case 'case': return present(expression.subject, expression.otherwise, ...expression.branches.flat())
    case 'call': return expression.args
    default: return []
  }
}
function some(expression:Expression | undefined, test:(item:Expression) => boolean):boolean {
  return !!expression && (test(expression) || children(expression).some(item => some(item, test)))
}
const isAggregate = (expression:Expression) => expression.k === 'call' && aggregates.has(expression.name)

function columnIndex(columns:Relation['columns'], reference:{ table?:string, name:string }, engine:DatabaseEngine) {
  const found = columns.flatMap((column, index) => same(column.name, reference.name) && (!reference.table || same(column.table ?? '', reference.table)) ? [index] : [])
  const label = reference.table ? `${reference.table}.${reference.name}` : reference.name
  if (found.length > 1) throw new SqlError(engine === 'postgresql' ? `column reference "${label}" is ambiguous` : engine === 'mysql' ? `Column '${label}' in field list is ambiguous` : `Ambiguous column name '${label}'.`)
  if (!found.length) throw new SqlError(engine === 'postgresql' ? `column "${label}" does not exist` : engine === 'mysql' ? `Unknown column '${label}' in 'field list'` : `Invalid column name '${reference.name}'.`)
  return found[0]
}

function kindOfExpression(expression:Expression, columns:Relation['columns'], database:Database):Kind {
  const kind = (item:Expression) => kindOfExpression(item, columns, database)
  switch (expression.k) {
    case 'literal': return expression.kind
    case 'column': return columns[columnIndex(columns, expression, database.engine)].kind
    case 'parameter': return 'text'
    case 'cast': return kindOf(expression.type)
    case 'unary': return expression.op === 'NOT' ? 'bool' : kind(expression.value)
    case 'binary': {
      if (!'+-*/%||'.includes(expression.op)) return 'bool'
      const kinds = [kind(expression.left), kind(expression.right)]
      if (expression.op === '||') return 'text'
      if (kinds.every(item => item === 'text')) return 'text'
      return kinds.includes('decimal') || (expression.op === '/' && database.engine === 'mysql') ? 'decimal' : 'int'
    }
    case 'case': return [...expression.branches.map(branch => branch[1]), ...(expression.otherwise ? [expression.otherwise] : [])].map(kind).find(item => item !== 'null') ?? 'null'
    case 'call':
      if (expression.name === 'AVG') return database.engine === 'sqlserver' ? kind(expression.args[0]) : 'decimal'
      if (['SUM', 'MIN', 'MAX', 'COALESCE', 'ISNULL', 'IFNULL', 'NULLIF', 'ABS', 'ROUND'].includes(expression.name) && expression.args.length) return expression.args.map(kind).find(item => item !== 'null') ?? 'null'
      if (['COUNT', 'LEN', 'LENGTH', 'CHAR_LENGTH'].includes(expression.name)) return 'int'
      return ['NOW', 'GETDATE', 'SYSDATETIME', 'GETUTCDATE'].includes(expression.name) ? 'date' : 'text'
    default: return 'bool'
  }
}
function typeOfExpression(expression:Expression, columns:Relation['columns'], database:Database) {
  if (expression.k === 'column') return columns[columnIndex(columns, expression, database.engine)].type
  if (expression.k === 'cast') return expression.type
  const { engine } = database
  switch (kindOfExpression(expression, columns, database)) {
    case 'int': return isAggregateCount(expression) && engine !== 'sqlserver' ? 'bigint' : engine === 'postgresql' ? 'integer' : 'int'
    case 'decimal': return engine === 'postgresql' ? 'numeric' : 'decimal(18,4)'
    case 'bool': return engine === 'postgresql' ? 'boolean' : engine === 'mysql' ? 'tinyint(1)' : 'bit'
    case 'date': return engine === 'sqlserver' ? 'datetime2' : engine === 'postgresql' ? 'timestamp without time zone' : 'datetime'
    default: return engine === 'postgresql' ? 'text' : engine === 'mysql' ? 'varchar(255)' : 'nvarchar(255)'
  }
}
const isAggregateCount = (expression:Expression) => expression.k === 'call' && (expression.name === 'COUNT' || expression.name === 'SUM')

/** Converts a value to a column's kind, or explains why it does not fit. */
function convert(value:Value, type:string, engine:DatabaseEngine):Value {
  if (value === null) return null
  const kind = kindOf(type)
  if (kind === 'int' || kind === 'decimal') {
    const number = typeof value === 'string' ? value.trim() === '' ? NaN : Number(value) : Number(value)
    if (Number.isNaN(number)) throw new SqlError(engine === 'postgresql' ? `invalid input syntax for type ${type}: "${value}"` : engine === 'mysql' ? `Incorrect ${type} value: '${value}'` : `Conversion failed when converting the varchar value '${value}' to data type ${type}.`)
    return kind === 'int' ? Math.trunc(number) : number
  }
  if (kind === 'bool') return typeof value === 'string' ? /^(1|t|true)$/i.test(value) : Boolean(value)
  const text = typeof value === 'boolean' ? (value ? '1' : '0') : String(value)
  const size = /char\w*(?: varying)?\((\d+)\)$/i.exec(type)?.[1]
  if (size && text.length > Number(size)) throw new SqlError(engine === 'postgresql' ? `value too long for type ${type}` : engine === 'mysql' ? 'Data too long for column' : 'String or binary data would be truncated.')
  return text
}

function compare(left:Value, right:Value, engine:DatabaseEngine):number {
  if (typeof left === 'string' && typeof right === 'string') {
    // SQL Server and MySQL compare text without regard to case under their usual collations.
    const [a, b] = engine === 'postgresql' ? [left, right] : [left.toLowerCase(), right.toLowerCase()]
    return a < b ? -1 : a > b ? 1 : 0
  }
  const type = typeof left === 'string' || typeof right === 'string' ? 'int' : 'decimal'
  const number = (value:Value) => typeof value === 'string' && value.includes('.') ? Number(value) : Number(convert(value, type, engine))
  return number(left) - number(right)
}

function evaluate(expression:Expression, context:Context):Value {
  const { database:{ engine } } = context
  const value = (item:Expression) => evaluate(item, context)
  switch (expression.k) {
    case 'literal': return expression.value
    case 'parameter': {
      const name = Object.keys(context.parameters).find(item => same(item, expression.name))
      if (name === undefined) throw new SqlError(`Must declare the scalar variable "@${expression.name}".`)
      return context.parameters[name]
    }
    case 'column': return context.row[columnIndex(context.columns, expression, engine)] ?? null
    case 'cast': return convert(value(expression.value), expression.type, engine)
    case 'unary': {
      const inner = value(expression.value)
      return inner === null ? null : expression.op === 'NOT' ? !inner : -Number(inner)
    }
    case 'isNull': return (value(expression.value) === null) !== expression.not
    case 'in': {
      const subject = value(expression.value)
      if (subject === null) return null
      const items = expression.list.map(value)
      if (items.some(item => item !== null && compare(subject, item, engine) === 0)) return !expression.not
      return items.includes(null) ? null : expression.not
    }
    case 'between': {
      const [subject, low, high] = [expression.value, expression.low, expression.high].map(value)
      if (subject === null || low === null || high === null) return null
      return (compare(subject, low, engine) >= 0 && compare(subject, high, engine) <= 0) !== expression.not
    }
    case 'like': {
      const subject = value(expression.value), pattern = value(expression.pattern)
      if (subject === null || pattern === null) return null
      const source = String(pattern).replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replace(/%/g, '[\\s\\S]*').replace(/_/g, '[\\s\\S]')
      return new RegExp(`^${source}$`, expression.ignoreCase ? 'i' : '').test(String(subject)) !== expression.not
    }
    case 'case': {
      const subject = expression.subject && value(expression.subject)
      for (const [when, then] of expression.branches) {
        const test = value(when)
        if (expression.subject ? subject !== null && test !== null && compare(subject!, test, engine) === 0 : test === true) return value(then)
      }
      return expression.otherwise ? value(expression.otherwise) : null
    }
    case 'binary': return binary(expression, context)
    case 'call': return call(expression, context)
  }
}

function binary(expression:Extract<Expression, { k:'binary' }>, context:Context):Value {
  const { op } = expression
  const { engine } = context.database
  const left = evaluate(expression.left, context)
  if (op === 'AND') { if (left === false) return false; const right = evaluate(expression.right, context); return right === false ? false : left === null || right === null ? null : true }
  if (op === 'OR') { if (left === true) return true; const right = evaluate(expression.right, context); return right === true ? true : left === null || right === null ? null : false }
  const right = evaluate(expression.right, context)
  if (left === null || right === null) return null
  switch (op) {
    case '=': return compare(left, right, engine) === 0
    case '<>': return compare(left, right, engine) !== 0
    case '<': return compare(left, right, engine) < 0
    case '>': return compare(left, right, engine) > 0
    case '<=': return compare(left, right, engine) <= 0
    case '>=': return compare(left, right, engine) >= 0
    case '||': return String(left) + String(right)
  }
  if (op === '+' && typeof left === 'string' && typeof right === 'string' && engine === 'sqlserver') return left + right
  const [a, b] = [left, right].map(item => Number(convert(item, 'decimal', engine)))
  if (op === '+') return a + b
  if (op === '-') return a - b
  if (op === '*') return a * b
  if (b === 0) { if (engine === 'mysql') return null; throw new SqlError(engine === 'postgresql' ? 'division by zero' : 'Divide by zero error encountered.') }
  if (op === '%') return a % b
  return kindOfExpression(expression, context.columns, context.database) === 'int' ? Math.trunc(a / b) : Math.round(a / b * 1e6) / 1e6
}

function call(expression:Extract<Expression, { k:'call' }>, context:Context):Value {
  const { name, args } = expression
  const { database, database:{ engine } } = context
  if (aggregates.has(name)) {
    if (!context.group) throw new SqlError(`An aggregate such as ${name} may not appear here.`)
    if (expression.star) return context.group.length
    if (args.length !== 1) throw new SqlError(`${name} requires one argument.`)
    if (some(args[0], isAggregate)) throw new SqlError('Cannot perform an aggregate function on an expression containing an aggregate.')
    let values = context.group.map(row => evaluate(args[0], { ...context, row, group:undefined })).filter(item => item !== null)
    if (expression.distinct) values = [...new Set(values)]
    if (name === 'COUNT') return values.length
    if (!values.length) return null
    if (name === 'MIN' || name === 'MAX') return values.reduce((best, item) => (name === 'MIN' ? compare(item, best, engine) < 0 : compare(item, best, engine) > 0) ? item : best)
    const total = values.reduce<number>((sum, item) => sum + Number(convert(item, 'decimal', engine)), 0)
    if (name === 'SUM') return total
    return kindOfExpression(expression, context.columns, database) === 'int' ? Math.trunc(total / values.length) : Math.round(total / values.length * 1e4) / 1e4
  }
  const values = args.map(item => evaluate(item, context))
  const [first, second] = values
  const need = (count:number) => { if (values.length !== count) throw new SqlError(`The ${name.toLowerCase()} function requires ${count} argument(s).`) }
  switch (name) {
    case 'COALESCE': return values.find(item => item !== null) ?? null
    case 'ISNULL': case 'IFNULL':
      need(2)
      if ((name === 'ISNULL') !== (engine === 'sqlserver') || engine === 'postgresql') break
      return first ?? second
    case 'NULLIF': need(2); return first !== null && second !== null && compare(first, second, engine) === 0 ? null : first
    case 'UPPER': need(1); return first === null ? null : String(first).toUpperCase()
    case 'LOWER': need(1); return first === null ? null : String(first).toLowerCase()
    case 'TRIM': need(1); return first === null ? null : String(first).trim()
    case 'LEN': case 'LENGTH': case 'CHAR_LENGTH':
      need(1)
      if ((name === 'LEN') !== (engine === 'sqlserver')) break
      return first === null ? null : String(first).length
    case 'ABS': need(1); return first === null ? null : Math.abs(Number(first))
    case 'ROUND': { if (first === null) return null; const scale = 10 ** Number(second ?? 0); return Math.round(Number(first) * scale) / scale }
    case 'CONCAT': return engine === 'mysql' && values.includes(null) ? null : values.map(item => item ?? '').join('')
    case 'NOW': case 'GETDATE': case 'SYSDATETIME': case 'GETUTCDATE': return new Date().toISOString().slice(0, 19)
    case 'DB_NAME': case 'DATABASE': case 'CURRENT_DATABASE': return database.name
    case '@@VERSION': case 'VERSION': return 'SQL Deploy Studio browser demo (no database server)'
  }
  if (name.startsWith('@@')) throw unsupported(name)
  throw engine === 'postgresql' ? new SqlError(`function ${name.toLowerCase()} does not exist in this browser demo`) : new SqlError(`'${name}' is not a function that this browser demo recognizes.`)
}

function catalogRelation(database:Database, name:string):Relation | undefined {
  const objects = [...database.tables.map(item => ({ item, type:'BASE TABLE' })), ...database.views.map(item => ({ item, type:'VIEW' }))]
  const relation = (names:string[], rows:Value[][]):Relation => ({ columns:names.map(item => ({ name:item, kind:'text', type:'nvarchar(128)' })), rows })
  if (same(name, 'TABLES')) return relation(['TABLE_CATALOG', 'TABLE_SCHEMA', 'TABLE_NAME', 'TABLE_TYPE'], objects.map(({ item, type }) => [database.name, item.schema, item.name, type]))
  if (!same(name, 'COLUMNS')) return undefined
  const result = relation(['TABLE_CATALOG', 'TABLE_SCHEMA', 'TABLE_NAME', 'COLUMN_NAME', 'ORDINAL_POSITION', 'IS_NULLABLE', 'DATA_TYPE'], objects.flatMap(({ item }) => columnsOf(database, item)
    .map((column, index) => [database.name, item.schema, item.name, column.name, index + 1, column.nullable ? 'YES' : 'NO', column.type.replace(/\(.*\)/, '')])))
  result.columns[4].kind = 'int'
  return result
}

function readSource(database:Database, reference:TableReference, parameters:Parameters):Relation {
  const { name } = reference
  const alias = reference.alias ?? name.at(-1)!
  const table = findTable(database, name)
  const view = table ? undefined : findView(database, name)
  const relation:Relation | undefined = table ? { columns:table.columns.map(column => ({ name:column.name, type:column.type, kind:kindOf(column.type) })), rows:table.rows }
    : view ? runSelect(database, viewSelect(database, view), parameters)
      : name.length > 1 && same(name.at(-2)!, 'information_schema') ? catalogRelation(database, name.at(-1)!) : undefined
  if (!relation) throw missing(database, name)
  return { columns:relation.columns.map(column => ({ ...column, table:alias })), rows:relation.rows }
}
function viewSelect(database:Database, view:View) {
  const [statement] = parseSql(view.text, database.engine)
  if (statement?.k !== 'select') throw new SqlError(`The view ${view.name} cannot be read.`)
  return statement.select
}

function runSelect(database:Database, query:Select, parameters:Parameters):Relation {
  const { engine } = database
  let source:Relation = query.from ? readSource(database, query.from, parameters) : { columns:[], rows:[[]] }
  for (const join of query.joins) {
    const right = readSource(database, join.table, parameters)
    const columns = [...source.columns, ...right.columns]
    const matchedRight = new Set<number>()
    const rows = source.rows.flatMap(left => {
      const found = right.rows.flatMap((row, index) => {
        const combined = [...left, ...row]
        if (join.on && evaluate(join.on, { database, columns, row:combined, parameters }) !== true) return []
        matchedRight.add(index)
        return [combined]
      })
      return found.length || (join.type !== 'LEFT' && join.type !== 'FULL') ? found : [[...left, ...right.columns.map(() => null)]]
    })
    if (join.type === 'RIGHT' || join.type === 'FULL')
      right.rows.forEach((row, index) => { if (!matchedRight.has(index)) rows.push([...source.columns.map(() => null), ...row]) })
    source = { columns, rows }
  }
  const { columns } = source
  const context = (row:Value[], group?:Value[][]):Context => ({ database, columns, row, group, parameters })
  const items = query.items.flatMap(item => {
    if (item.k === 'value') return [{ value:item.value, name:item.alias ?? (item.value.k === 'column' ? columns[columnIndex(columns, item.value, engine)].name : engine === 'postgresql' && item.value.k === 'call' ? item.value.name.toLowerCase() : '') }]
    const starred = columns.filter(column => !item.table || same(column.table ?? '', item.table))
    if (!starred.length) throw item.table ? missing(database, [item.table]) : new SqlError('Must specify table to select from.')
    return starred.map(column => ({ value:{ k:'column', table:column.table, name:column.name } as Expression, name:column.name }))
  })
  // Name mistakes must be reported even when no row reaches the expression.
  for (const expression of [...items.map(item => item.value), query.where, ...query.groupBy, query.having]) some(expression, item => { if (item.k === 'column') columnIndex(columns, item, engine); return false })
  if (some(query.where, isAggregate)) throw new SqlError('An aggregate may not appear in the WHERE clause.')
  const filtered = source.rows.filter(row => !query.where || evaluate(query.where, context(row)) === true)

  const grouped = query.groupBy.length > 0 || !!query.having || items.some(item => some(item.value, isAggregate)) || query.orderBy.some(item => some(item.value, isAggregate))
  let contexts:Context[]
  if (grouped) {
    const keyed = new Set(query.groupBy.flatMap(item => item.k === 'column' ? [columnIndex(columns, item, engine)] : []))
    const text = new Set(query.groupBy.map(item => JSON.stringify(item)))
    const check = (item:Expression):void => {
      if (isAggregate(item) || text.has(JSON.stringify(item))) return
      if (item.k === 'column' && !keyed.has(columnIndex(columns, item, engine))) throw new SqlError(engine === 'sqlserver'
        ? `Column '${item.name}' is invalid in the select list because it is not contained in either an aggregate function or the GROUP BY clause.`
        : `column "${item.name}" must appear in the GROUP BY clause or be used in an aggregate function`)
      children(item).forEach(check)
    }
    for (const expression of [...items.map(item => item.value), ...(query.having ? [query.having] : [])]) check(expression)
    const groups = new Map<string, Value[][]>()
    if (!query.groupBy.length) groups.set('', filtered)
    else for (const row of filtered) {
      const key = JSON.stringify(query.groupBy.map(item => { const value = evaluate(item, context(row)); return typeof value === 'string' && engine !== 'postgresql' ? value.toLowerCase() : value }))
      groups.set(key, [...(groups.get(key) ?? []), row])
    }
    contexts = [...groups.values()].map(rows => context(rows[0] ?? columns.map(() => null), rows)).filter(item => !query.having || evaluate(query.having, item) === true)
  } else contexts = filtered.map(row => context(row))

  let output = contexts.map(item => ({ item, row:items.map(({ value }) => evaluate(value, item)) }))
  if (query.distinct) { const seen = new Set<string>(); output = output.filter(({ row }) => { const key = JSON.stringify(row); return !seen.has(key) && !!seen.add(key) }) }
  if (query.orderBy.length) {
    const sorted = query.orderBy.map(({ value, descending }) => {
      const position = value.k === 'literal' && typeof value.value === 'number' ? value.value - 1 : value.k === 'column' && !value.table ? items.findIndex(item => same(item.name, value.name)) : -1
      if (value.k === 'literal' && !items[position]) throw new SqlError(`The ORDER BY position number ${value.value} is out of range of the number of items in the select list.`)
      if (position < 0) some(value, item => { if (item.k === 'column') columnIndex(columns, item, engine); return false })
      return { read:(entry:typeof output[number]) => position >= 0 ? entry.row[position] : evaluate(value, entry.item), descending }
    })
    output.sort((left, right) => {
      for (const { read, descending } of sorted) {
        const [a, b] = [read(left), read(right)]
        // PostgreSQL sorts NULL as the largest value, the others as the smallest.
        const order = a === null || b === null ? (a === b ? 0 : (a === null) === (engine === 'postgresql') ? 1 : -1) : compare(a, b, engine)
        if (order) return descending ? -order : order
      }
      return 0
    })
  }
  const count = (expression:Expression | undefined, fallback:number) => expression ? Math.max(0, Number(evaluate(expression, context([])))) : fallback
  const offset = count(query.offset, 0)
  return {
    columns:items.map(item => ({ name:item.name, kind:kindOfExpression(item.value, columns, database), type:typeOfExpression(item.value, columns, database) })),
    rows:output.slice(offset, offset + count(query.limit, output.length)).map(item => item.row),
  }
}

/** The columns of a table or view, as the object explorer shows them. */
export function columnsOf(database:Database, item:Table | View):{ name:string, type:string, nullable:boolean, identity:boolean }[] {
  if ('columns' in item) return item.columns.map(column => ({ name:column.name, type:column.type, nullable:column.nullable, identity:!!column.identity }))
  try { return runSelect(database, viewSelect(database, item), {}).columns.map(column => ({ name:column.name, type:column.type, nullable:true, identity:false })) }
  catch { return [] } // The view depends on something that was dropped.
}

function checkRows(database:Database, table:Table) {
  const { engine } = database
  const at = (owner:Table, name:string) => owner.columns.findIndex(column => same(column.name, name))
  for (const row of table.rows) for (const [index, column] of table.columns.entries())
    if (!column.nullable && row[index] === null) throw new SqlError(engine === 'postgresql' ? `null value in column "${column.name}" of relation "${table.name}" violates not-null constraint`
      : engine === 'mysql' ? `Column '${column.name}' cannot be null` : `Cannot insert the value NULL into column '${column.name}', table '${database.name}.${table.schema}.${table.name}'; column does not allow nulls.`)
  if (table.primaryKey) {
    const keys = table.primaryKey.columns.map(name => at(table, name))
    const seen = new Set<string>()
    for (const row of table.rows) {
      const values = keys.map(index => row[index])
      const key = JSON.stringify(values.map(item => typeof item === 'string' && engine !== 'postgresql' ? item.toLowerCase() : item))
      if (seen.has(key)) throw new SqlError(engine === 'postgresql' ? `duplicate key value violates unique constraint "${table.primaryKey.name}"` : engine === 'mysql' ? `Duplicate entry '${values.join('-')}' for key '${table.name}.PRIMARY'`
        : `Violation of PRIMARY KEY constraint '${table.primaryKey.name}'. Cannot insert duplicate key in object '${table.schema}.${table.name}'. The duplicate key value is (${values.join(', ')}).`)
      seen.add(key)
    }
  }
  for (const child of database.tables) for (const key of child.foreignKeys) {
    const parent = findTable(database, [key.table])
    if (!parent || (child !== table && parent !== table)) continue
    const known = new Set(parent.rows.map(row => row[at(parent, key.references)]))
    if (child.rows.some(row => { const value = row[at(child, key.column)]; return value !== null && !known.has(value) }))
      throw new SqlError(engine === 'postgresql' ? `update or delete on table "${table.name}" violates foreign key constraint "${key.name}"` : engine === 'mysql' ? `Cannot add or update a child row or delete a parent row: a foreign key constraint fails (\`${key.name}\`)`
        : `The statement conflicted with the FOREIGN KEY constraint "${key.name}". The conflict occurred in table "${child === table ? parent.name : child.name}", column '${child === table ? key.references : key.column}'.`)
  }
}

type Session = { transaction?:Database }

function execute(database:Database, statement:Statement, parameters:Parameters, session:Session):{ set?:ResultSet, affected?:number } {
  const { engine } = database
  const index = (table:Table, name:string) => columnIndex(table.columns.map(column => ({ name:column.name, kind:'text', type:column.type })), { name }, engine)
  const relation = (table:Table):Relation['columns'] => table.columns.map(column => ({ name:column.name, type:column.type, kind:kindOf(column.type), table:table.name }))
  const change = (table:Table, rows:Value[][], affected:number) => {
    const before = table.rows
    table.rows = rows
    try { checkRows(database, table) } catch (error) { table.rows = before; throw error }
    return { affected }
  }
  const exists = (name:string[]) => findTable(database, name) ?? findView(database, name)
  const taken = (name:string[]) => new SqlError(engine === 'sqlserver' ? `There is already an object named '${name.at(-1)}' in the database.` : engine === 'postgresql' ? `relation "${name.at(-1)}" already exists` : `Table '${name.at(-1)}' already exists`)
  // MySQL commits an open transaction before it changes a table or view.
  if (engine === 'mysql' && ['createTable', 'alterTable', 'drop', 'view'].includes(statement.k)) session.transaction = undefined
  switch (statement.k) {
    case 'none': return {}
    case 'transaction':
      if (statement.action === 'begin') session.transaction ??= cloneDatabase(database)
      else {
        if (!session.transaction && engine === 'sqlserver') throw new SqlError(`The ${statement.action.toUpperCase()} TRANSACTION request has no corresponding BEGIN TRANSACTION.`)
        if (session.transaction && statement.action === 'rollback') restore(database, session.transaction)
        session.transaction = undefined
      }
      return {}
    case 'select': {
      const { columns, rows } = runSelect(database, statement.select, parameters)
      return { set:{ columns:columns.map(column => column.name), rows } }
    }
    case 'insert': {
      const table = requireTable(database, statement.table)
      const targets = (statement.columns?.length ? statement.columns : statement.rows?.length === 1 && !statement.rows[0].length ? [] : table.columns.filter(column => !column.identity || statement.columns).map(column => column.name)).map(name => index(table, name))
      const values = statement.select ? runSelect(database, statement.select, parameters).rows : statement.rows!.map(row => row.map(item => evaluate(item, { database, columns:[], row:[], parameters })))
      const rows = [...table.rows]
      for (const row of values) {
        if (row.length !== targets.length) throw new SqlError('The number of supplied values does not match the table definition or the column list.')
        rows.push(table.columns.map((column, position) => {
          const supplied = targets.indexOf(position)
          if (supplied >= 0) return convert(row[supplied], column.type, engine)
          return column.identity ? Math.max(0, ...rows.map(item => Number(item[position]))) + 1 : column.defaultValue ?? null
        }))
      }
      return change(table, rows, values.length)
    }
    case 'update': case 'delete': {
      const table = requireTable(database, statement.table)
      const columns = relation(table)
      let affected = 0
      const rows = table.rows.flatMap(row => {
        const context:Context = { database, columns, row, parameters }
        if (statement.where && evaluate(statement.where, context) !== true) return [row]
        affected++
        if (statement.k === 'delete') return []
        const next = [...row]
        for (const [name, value] of statement.set) { const position = index(table, name); next[position] = convert(evaluate(value, context), table.columns[position].type, engine) }
        return [next]
      })
      return change(table, rows, affected)
    }
    case 'createTable': {
      const { name } = statement
      if (exists(name)) { if (statement.ifNotExists) return {}; throw taken(name) }
      const plain = name.at(-1)!
      const table:Table = {
        schema:name.at(-2) ?? database.schema, name:plain, columns:statement.columns, rows:[],
        primaryKey:statement.primaryKey && { name:statement.primaryKey.name ?? (engine === 'sqlserver' ? `PK_${plain}` : engine === 'postgresql' ? `${plain}_pkey` : 'PRIMARY'), columns:statement.primaryKey.columns },
        foreignKeys:statement.foreignKeys.map(key => ({ name:key.name ?? (engine === 'sqlserver' ? `FK_${plain}_${key.table.at(-1)}` : `${plain}_${key.column}_fkey`), column:key.column, table:key.table.at(-1)!, references:key.references })),
      }
      for (const key of statement.foreignKeys) index(requireTable(database, key.table), key.references)
      for (const column of table.primaryKey?.columns ?? []) index(table, column)
      database.tables.push(table)
      return {}
    }
    case 'alterTable': {
      const table = requireTable(database, statement.name)
      const next = structuredClone(table)
      for (const action of statement.actions) {
        if ('add' in action) {
          const column = action.add
          if (next.columns.some(item => same(item.name, column.name))) throw new SqlError(engine === 'sqlserver' ? `Column names in each table must be unique. Column name '${column.name}' in table '${statement.name.join('.')}' is specified more than once.`
            : engine === 'postgresql' ? `column "${column.name}" of relation "${table.name}" already exists` : `Duplicate column name '${column.name}'`)
          if (!column.nullable && column.defaultValue === undefined && next.rows.length) throw new SqlError(engine === 'postgresql' ? `column "${column.name}" of relation "${table.name}" contains null values`
            : `ALTER TABLE can only add a NOT NULL column to a table with rows when it has a DEFAULT. Column '${column.name}' has none.`)
          next.columns.push(column)
          next.rows = next.rows.map(row => [...row, column.nullable && engine === 'sqlserver' ? null : column.defaultValue ?? null])
        } else {
          const position = next.columns.findIndex(item => same(item.name, action.drop))
          if (position < 0) { if (action.ifExists) continue; index(next, action.drop) }
          const used = next.primaryKey?.columns.some(name => same(name, action.drop)) || next.foreignKeys.some(key => same(key.column, action.drop)) || database.tables.some(item => item.foreignKeys.some(key => same(key.table, table.name) && same(key.references, action.drop)))
          if (used) throw new SqlError(`ALTER TABLE DROP COLUMN ${action.drop} failed because one or more objects access this column.`)
          next.columns.splice(position, 1)
          next.rows = next.rows.map(row => row.filter((_, item) => item !== position))
        }
      }
      Object.assign(table, next)
      return {}
    }
    case 'drop':
      for (const name of statement.names) {
        const found = statement.type === 'TABLE' ? findTable(database, name) : findView(database, name)
        if (!found) { if (statement.ifExists) continue; throw engine === 'sqlserver' ? new SqlError(`Cannot drop the ${statement.type.toLowerCase()} '${name.join('.')}', because it does not exist or you do not have permission.`) : missing(database, name, statement.type.toLowerCase()) }
        if (statement.type === 'TABLE' && database.tables.some(item => item !== found && item.foreignKeys.some(key => same(key.table, found.name)))) throw new SqlError(`Could not drop table '${name.join('.')}' because it is referenced by a FOREIGN KEY constraint.`)
        database.tables = database.tables.filter(item => item !== found)
        database.views = database.views.filter(item => item !== found)
      }
      return {}
    case 'view': {
      const { name, mode } = statement
      const current = findView(database, name)
      if (mode === 'alter' && !current) throw missing(database, name)
      if ((mode === 'create' && exists(name)) || (mode === 'replace' && findTable(database, name))) throw taken(name)
      const unnamed = runSelect(database, statement.select, {}).columns.findIndex(column => !column.name)
      if (unnamed >= 0) throw new SqlError(`Create View or Function failed because no column name was specified for column ${unnamed + 1}.`)
      if (current) current.text = statement.text
      else database.views.push({ schema:name.at(-2) ?? database.schema, name:name.at(-1)!, text:statement.text })
      return {}
    }
  }
}

/** Runs a script the way the Query page's server does: batch by batch, stopping at the first failure. */
export function runScript(database:Database, sql:string, parameters:Parameters = {}):{ batches:BatchResult[], messages:string[] } {
  const session:Session = {}
  const batches:BatchResult[] = []
  const messages:string[] = []
  for (const { text, startLine, endLine } of splitBatches(sql, database.engine)) {
    const batch:BatchResult = { startLine, endLine, sets:[] }
    batches.push(batch)
    // Without a transaction of its own, a PostgreSQL script is one transaction.
    const before = database.engine === 'postgresql' ? cloneDatabase(database) : undefined
    let line = startLine
    try {
      const statements = parseSql(text, database.engine, startLine)
      const view = statements.find((statement, position) => statement.k === 'view' && (position > 0 || statements.length > 1) && !statements.some(item => item.k === 'transaction'))
      if (view && database.engine === 'sqlserver') throw new SqlError("'CREATE VIEW' must be the only statement in the batch. Separate batches with GO.", view.line)
      for (const statement of statements) {
        line = statement.line
        const { set, affected } = execute(database, statement, parameters, session)
        if (set) batch.sets.push(set)
        if (affected !== undefined) batch.affected = (batch.affected ?? 0) + affected
      }
    } catch (error) {
      if (!(error instanceof SqlError)) throw error
      batch.error = error.message
      batch.errorLine = error.line ?? line
      if (session.transaction) restore(database, session.transaction)
      else if (before) restore(database, before)
      session.transaction = undefined
      break
    }
  }
  if (session.transaction) {
    restore(database, session.transaction)
    if (database.engine === 'sqlserver') messages.push('An open transaction was rolled back when the script ended. Include COMMIT in the same run to persist it.')
  }
  return { batches, messages }
}

/** Runs one migration script. Like the deployment runner, it leaves nothing behind when it fails, except on MySQL. */
export function runMigration(database:Database, sql:string) {
  const saved = cloneDatabase(database)
  const failed = runScript(database, sql).batches.find(batch => batch.error)
  if (!failed) return
  if (database.engine !== 'mysql') restore(database, saved)
  throw new SqlError(failed.error!, failed.errorLine)
}
