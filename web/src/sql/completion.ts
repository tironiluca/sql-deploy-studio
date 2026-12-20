import type { DatabaseColumn, DatabaseObject } from '../api'

import type { DatabaseEngine } from '../connections'

export function quoteIdentifier(name:string, engine:DatabaseEngine = 'sqlserver') {
  if (engine === 'postgresql') return '"' + name.replaceAll('"', '""') + '"'
  if (engine === 'mysql') return '`' + name.replaceAll('`', '``') + '`'
  return `[${name.replace(/]/g, ']]')}]`
}
export const objectKey = (object:DatabaseObject) => JSON.stringify([object.type, object.schema, object.name])
export const qualifiedName = (object:DatabaseObject) => `${quoteIdentifier(object.schema, object.engine)}.${quoteIdentifier(object.name, object.engine)}`
const keywords = 'SELECT FROM WHERE JOIN INNER LEFT RIGHT FULL OUTER CROSS ON AS AND OR NOT NULL IS IN EXISTS BETWEEN LIKE DISTINCT TOP ORDER BY GROUP HAVING ASC DESC UNION ALL EXCEPT INTERSECT CASE WHEN THEN ELSE END WITH OFFSET FETCH NEXT ROWS ONLY OVER PARTITION'.split(' ')
const functions = ['COUNT', 'SUM', 'AVG', 'MIN', 'MAX', 'GETDATE', 'COALESCE', 'ISNULL', 'CAST', 'CONVERT', 'DATEADD', 'DATEDIFF', 'LEN', 'LOWER', 'UPPER', 'TRIM', 'STRING_AGG', 'ROW_NUMBER']
type Token = { text:string, name:string, start:number, end:number, depth:number, kind:'word'|'identifier'|'symbol'|'ignored', closed?:boolean }
// Preserve catalog spelling in native engines. In PostgreSQL only unquoted
// identifiers are folded to lower case; quoted identifiers denote exact names.
// MySQL table-name sensitivity depends on the server, so don't auto-bind a
// differently spelled table (especially when scripting writes from results).
const equal = (a:string, b:string, engine:DatabaseEngine = 'sqlserver') => engine === 'sqlserver' ? a.toLocaleLowerCase() === b.toLocaleLowerCase() : a === b
const tokenName = (token:Token, engine:DatabaseEngine) => engine === 'postgresql' && token.kind === 'word' ? token.name.toLowerCase() : token.name

// A tolerant lexer for unfinished statements, not a SQL validator. Preserve
// offsets and quoted identifiers, and never inspect SQL inside strings/comments.
function tokenize(sql:string, engine:DatabaseEngine): Token[] {
  const tokens:Token[] = []
  let i = 0, depth = 0
  while (i < sql.length) {
    if (/\s/.test(sql[i])) { i++; continue }
    const start = i
    let kind:Token['kind'] = 'symbol', closed = true
    if (engine === 'postgresql' && sql[i] === '$' && /^\$(?:[a-zA-Z_]\w*)?\$/.test(sql.slice(i))) {
      const tag = sql.slice(i, sql.indexOf('$', i + 1) + 1)
      const close = sql.indexOf(tag, i + tag.length)
      kind = 'ignored'; closed = close !== -1; i = closed ? close + tag.length : sql.length
    } else if (sql.startsWith('--', i) || (engine === 'mysql' && sql[i] === '#')) {
      kind = 'ignored'; i = sql.indexOf('\n', i); if (i < 0) { i = sql.length; closed = false }
    } else if (sql.startsWith('/*', i)) {
      kind = 'ignored'; i += 2; let nesting = 1
      while (i < sql.length && nesting) {
        if (sql.startsWith('/*', i)) { nesting++; i += 2 }
        else if (sql.startsWith('*/', i)) { nesting--; i += 2 } else i++
      }
      closed = nesting === 0
    } else if (sql[i] === "'" || sql[i] === '[' || sql[i] === '"' || (engine === 'mysql' && sql[i] === '`')) {
      const end = sql[i] === '[' ? ']' : sql[i]
      kind = sql[i] === "'" || (engine === 'mysql' && sql[i] === '"') ? 'ignored' : 'identifier'; i++; closed = false
      while (i < sql.length) {
        if (engine === 'mysql' && kind === 'ignored' && sql[i] === '\\') { i = Math.min(i + 2, sql.length); continue }
        if (sql[i++] !== end) continue
        if (sql[i] === end) { i++; continue }
        closed = true; break
      }
    } else if (/[\p{L}_@#]/u.test(sql[i])) {
      kind = 'word'; i++
      while (i < sql.length && /[\p{L}\p{N}_@$#]/u.test(sql[i])) i++
    } else i++
    const text = sql.slice(start, i)
    if (text === ')') depth = Math.max(0, depth - 1)
    const name = kind === 'identifier' ? text.slice(1, closed ? -1 : undefined).replaceAll((text[0] === '[' ? ']' : text[0]).repeat(2), text[0] === '[' ? ']' : text[0]) : text
    tokens.push({ text, name, start, end:i, depth, kind, closed })
    if (text === '(') depth++
  }
  return tokens
}

export type Binding = { object:DatabaseObject, alias?:string }
export type CompletionContext = { start:number, end:number, prefix:string, qualifier:string[], bindings:Binding[], relation:boolean, suppressed:boolean }
export function completionContext(sql:string, offset:number, objects:DatabaseObject[], engine:DatabaseEngine = objects[0]?.engine ?? 'sqlserver'):CompletionContext {
  const all = tokenize(sql, engine)
  const current = all.find(t => t.start < offset && (t.end > offset || (t.end === offset && (!t.closed || t.kind === 'word'))))
  const partial = current && (current.kind === 'word' || current.kind === 'identifier') ? current : undefined
  const start = partial?.start ?? offset
  const end = partial?.end ?? offset
  const prefix = sql.slice(start, offset).replace(/^[\["`]/, '').replace(/]]/g, ']')
  const suppressed = current?.kind === 'ignored'
  const boundary = (t:Token) => t.text === ';' || (engine === 'sqlserver' && t.kind === 'word' && /^GO$/i.test(t.text) && /^\s*$/m.test(sql.slice(sql.lastIndexOf('\n', t.start - 1) + 1, t.start)))
  const previousBoundary = all.filter(t => t.end <= start && boundary(t)).at(-1)?.end ?? 0
  const nextBoundary = all.find(t => t.start >= offset && boundary(t))?.start ?? sql.length
  const tokens = all.filter(t => t.kind !== 'ignored' && t.start >= previousBoundary && t.end <= nextBoundary)
  const before = tokens.filter(t => t.end <= start)
  const last = before.at(-1)
  let depth = last ? last.depth + (last.text === '(' ? 1 : 0) : 0
  // Function-call parentheses do not introduce a query scope; subqueries do.
  // Restrict each candidate scope to the parentheses containing the cursor so
  // aliases from sibling subqueries cannot be mistaken for local aliases.
  let scopeStart = previousBoundary, scopeEnd = nextBoundary
  while (depth > 0) {
    const open = before.filter(t => t.text === '(' && t.depth === depth - 1).at(-1)
    const close = open && tokens.find(t => t.start > open.start && t.text === ')' && t.depth === depth - 1)
    if (open && (!close || close.start >= offset) && tokens.some(t => t.depth === depth && /^SELECT$/i.test(t.text) && t.start > open.start && t.start < (close?.start ?? nextBoundary))) {
      scopeStart = open.end; scopeEnd = close?.start ?? nextBoundary; break
    }
    depth--
  }
  const qualifier:string[] = []
  let q = before.length - 1
  while (q >= 1 && before[q].text === '.' && ['word', 'identifier'].includes(before[q - 1].kind)) {
    qualifier.unshift(tokenName(before[q - 1], engine)); q -= 2
  }
  const relation = /^(FROM|JOIN|APPLY)$/i.test(before[q]?.text ?? '')
  const bindings:Binding[] = []
  for (let i = 0; i < tokens.length; i++) {
    if (tokens[i].start < scopeStart || tokens[i].start >= scopeEnd || tokens[i].depth !== depth || tokens[i].kind !== 'word' || !/^(FROM|JOIN|APPLY)$/i.test(tokens[i].text)) continue
    let j = i + 1
    const parts:string[] = []
    while (tokens[j] && ['word', 'identifier'].includes(tokens[j].kind)) {
      parts.push(tokenName(tokens[j++], engine))
      if (tokens[j]?.text !== '.') break
      j++
    }
    // Cross-database references must not borrow metadata from this database.
    if (!parts.length || parts.length > 2) continue
    const matches = objects.filter(o => ['table', 'view', 'tableFunction', 'synonym'].includes(o.type) && equal(o.name, parts.at(-1)!, engine) && (parts.length === 1 || equal(o.schema, parts[0], engine)))
    const object = matches.length === 1 ? matches[0] : undefined
    if (!object) continue
    if (object.type === 'tableFunction' && tokens[j]?.text === '(') {
      const open = tokens[j++]
      while (tokens[j] && !(tokens[j].text === ')' && tokens[j].depth === open.depth)) j++
      if (tokens[j]?.text === ')') j++
    }
    if (/^AS$/i.test(tokens[j]?.text ?? '')) j++
    const aliasToken = tokens[j]
    const alias = aliasToken && (aliasToken.kind === 'identifier' || (aliasToken.kind === 'word' && !keywords.includes(aliasToken.text.toUpperCase()) && !['LIMIT', 'RETURNING', 'USING', 'GO', 'OPTION', 'PIVOT', 'UNPIVOT', 'APPLY'].includes(aliasToken.text.toUpperCase()))) ? tokenName(aliasToken, engine) : undefined
    bindings.push({ object, alias })
  }
  return { start, end, prefix, qualifier, bindings, relation, suppressed }
}

export type SqlSuggestion = { label:string, insertText:string, detail:string, kind:'keyword'|'function'|'schema'|DatabaseObject['type']|'column'|'snippet', snippet?:boolean }
export function columnBindings(context:CompletionContext):Binding[] {
  if (context.relation) return []
  const q = context.qualifier
  if (!q.length) return context.bindings
  return context.bindings.filter(b => q.length === 1
    ? equal(b.alias ?? b.object.name, q[0], b.object.engine)
    : q.length === 2 && !b.alias && equal(b.object.schema, q[0], b.object.engine) && equal(b.object.name, q[1], b.object.engine))
}
export function sqlSuggestions(context:CompletionContext, objects:DatabaseObject[], columns:Map<string, DatabaseColumn[]>, engine:DatabaseEngine = objects[0]?.engine ?? 'sqlserver'):SqlSuggestion[] {
  if (context.suppressed) return []
  const suggestions:SqlSuggestion[] = []
  const q = context.qualifier
  const bindings = columnBindings(context)
  const candidates = bindings.flatMap(binding => (columns.get(objectKey(binding.object)) ?? []).map(column => ({ binding, column })))
  const columnCounts = new Map<string,number>()
  for (const { column } of candidates) {
    const name = engine === 'sqlserver' ? column.name.toLocaleLowerCase() : column.name
    columnCounts.set(name,(columnCounts.get(name) ?? 0) + 1)
  }
  for (const { binding, column } of candidates) {
    const qualifier = binding.alias ?? binding.object.name
    const ambiguous = !q.length && (columnCounts.get(engine === 'sqlserver' ? column.name.toLocaleLowerCase() : column.name) ?? 0) > 1
    if (ambiguous && bindings.some(other => other !== binding && equal(other.alias ?? other.object.name, qualifier, engine))) continue
    suggestions.push({
      label:column.name,
      insertText:ambiguous ? `${quoteIdentifier(qualifier, engine)}.${quoteIdentifier(column.name, engine)}` : quoteIdentifier(column.name, engine),
      kind:'column',
      detail:`${binding.alias ?? `${binding.object.schema}.${binding.object.name}`} · ${column.type}${column.isNullable ? ' · nullable' : ''}`,
    })
  }
  if (!q.length || (q.length === 1 && (!bindings.length || context.relation))) {
    for (const object of objects.filter(o => !q.length || equal(o.schema, q[0], engine))) {
      if (context.relation && !['table', 'view', 'tableFunction', 'synonym'].includes(object.type)) continue
      const callable = object.type === 'scalarFunction' || object.type === 'tableFunction'
      const name = q.length ? quoteIdentifier(object.name, engine) : qualifiedName(object)
      suggestions.push({
        label:q.length ? object.name : `${object.schema}.${object.name}`,
        insertText:callable ? `${name}($0)` : name, kind:object.type,
        detail:`${object.type} · ${object.schema}`, snippet:callable,
      })
    }
  }
  if (!q.length) {
    for (const schema of new Set(objects.map(o => o.schema))) suggestions.push({ label:schema, insertText:quoteIdentifier(schema, engine), detail:'Schema', kind:'schema' })
    const dialect = engine === 'sqlserver' ? 'T-SQL' : engine === 'postgresql' ? 'PostgreSQL' : 'MySQL'
    const words = engine === 'sqlserver' ? keywords : [...keywords.filter(word => word !== 'TOP'), 'LIMIT', ...(engine === 'postgresql' ? ['RETURNING','ILIKE'] : ['REGEXP'])]
    const builtins = engine === 'sqlserver' ? functions : [
      'COUNT', 'SUM', 'AVG', 'MIN', 'MAX', 'NOW', 'COALESCE', 'LENGTH', 'LOWER', 'UPPER', 'TRIM', 'ROW_NUMBER',
      ...(engine === 'postgresql' ? ['STRING_AGG','DATE_TRUNC','CURRENT_DATABASE'] : ['GROUP_CONCAT','IFNULL','DATABASE']),
    ]
    for (const keyword of new Set(words)) suggestions.push({ label:keyword, insertText:keyword, detail:`${dialect} keyword`, kind:'keyword' })
    for (const name of builtins) suggestions.push({ label:name, insertText:`${name}($0)`, detail:`${dialect} function`, kind:'function', snippet:true })
    suggestions.push(engine === 'sqlserver'
      ? { label:'select-top', insertText:'SELECT TOP ${1:100} ${2:*}\nFROM ${3:dbo.TableName};', detail:'Select the first rows', kind:'snippet', snippet:true }
      : { label:'select-limit', insertText:'SELECT ${1:*}\nFROM ${2:table_name}\nLIMIT ${3:100};', detail:'Select the first rows', kind:'snippet', snippet:true })
  }
  return suggestions.filter(s => !context.prefix || s.label.toLocaleLowerCase().includes(context.prefix.toLocaleLowerCase()))
}
