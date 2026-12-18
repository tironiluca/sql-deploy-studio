import type { SchemaObject, SchemaCompareOptions } from '../api'

export type Segment = { text:string, changed:boolean }
type DiffLine = { kind:'same'|'add'|'remove', text:string, counterpartText?:string, sourceLine?:number, destinationLine?:number, tokens?:ComparisonToken[] }
type SideBySideRow = { source?:DiffLine, destination?:DiffLine, kind:'same'|'changed', sourceChanged?:boolean, destinationChanged?:boolean, sourceSegments?:Segment[], destinationSegments?:Segment[] }
type ColumnOrderMismatch = NonNullable<SchemaObject['columnOrderMismatch']>
type ComparisonToken = { text:string, value:string, ignored:boolean, space:boolean, comment:boolean, literal:boolean, identifier:boolean, group?:number }

const ordinaryIdentifier = /^[\p{L}_@#][\p{L}\p{N}_@#$]*$/u
const identifierName = (text:string) => text.startsWith('[') ? text.slice(1, -1).replace(/\]\]/g, ']')
  : text.startsWith('"') ? text.slice(1, -1).replace(/""/g, '"') : text

// Keep these rules in sync with SchemaCompareSql. Metadata rules run on SQL
// tokens before formatting rules, so literals and quoted names stay intact.
function comparisonTokens(sql:string, options:SchemaCompareOptions): ComparisonToken[] {
  const pattern = /--[^\r\n]*|N?'(?:[^']|'')*'|\[(?:[^\]]|\]\])*\]|"(?:[^"]|"")*"|\s+|[\p{L}\p{N}_@#$]+|./isuy
  const raw:string[] = []
  for (let index = 0; index < sql.length;) {
    const start = index
    if (sql.startsWith('/*', index)) {
      let depth = 1; index += 2
      while (index < sql.length && depth > 0) {
        if (sql.startsWith('/*', index)) { depth++; index += 2 }
        else if (sql.startsWith('*/', index)) { depth--; index += 2 }
        else index++
      }
    } else { pattern.lastIndex = index; index += pattern.exec(sql)![0].length }
    raw.push(sql.slice(start, index))
  }
  const tokens = raw.map(text => ({
    text, value:text, ignored:false, space:/^\s/.test(text), comment:text.startsWith('--') || text.startsWith('/*'),
    literal:/^(?:N)?'/i.test(text), identifier:text.startsWith('[') || text.startsWith('"'),
  }))
  const significant = tokens.map((_, index) => index).filter(index => !tokens[index].space && !tokens[index].comment)
  const is = (position:number, word:string) => position >= 0 && position < significant.length &&
    !tokens[significant[position]].identifier && !tokens[significant[position]].literal && tokens[significant[position]].text.toUpperCase() === word.toUpperCase()
  const ignore = (first:number, last:number, leadingSpace = false, trailingSpace = false) => {
    let start = significant[first]; let end = significant[last]
    if (leadingSpace) while (start > 0 && tokens[start - 1].space) start--
    if (trailingSpace) while (end + 1 < tokens.length && tokens[end + 1].space) end++
    for (let index = start; index <= end; index++) if (!tokens[index].comment || options.ignoreComments) tokens[index].ignored = true
  }
  const ignoreIdentityValue = (first:number, last:number, replacement:string) => {
    if (first > last || !/^[+-]?\d+$/.test(significant.slice(first, last + 1).map(index => tokens[index].text).join(''))) return
    ignore(first, last)
    tokens[significant[first]].ignored = false; tokens[significant[first]].value = replacement
  }
  for (let position = 0; position < significant.length; position++) {
    const token = tokens[significant[position]]
    if (options.ignoreDefaultSchemaQualifiers && options.defaultSchema.trim() && !token.literal &&
      identifierName(token.text).toUpperCase() === options.defaultSchema.trim().toUpperCase() && is(position + 1, '.')) ignore(position, position + 1, false, true)
    if (options.ignoreColumnCollation && is(position, 'COLLATE') && position + 1 < significant.length) {
      const name = tokens[significant[position + 1]]
      if (name.identifier || ordinaryIdentifier.test(name.text)) ignore(position, position + 1, true)
    }
    const check = options.ignoreWithNocheckOnCheckConstraints && is(position, 'CHECK')
    const foreignKey = options.ignoreWithNocheckOnForeignKeys && is(position, 'FOREIGN') && is(position + 1, 'KEY')
    const marker = position + (foreignKey ? 2 : 1)
    if ((check || foreignKey) && is(marker, 'NOT') && is(marker + 1, 'TRUSTED')) ignore(marker, marker + 1, true)
    if ((options.ignoreIdentitySeed || options.ignoreIncrement) && is(position, 'IDENTITY') && is(position + 1, '(')) {
      let comma = position + 2
      while (comma < significant.length && !is(comma, ',') && !is(comma, ')')) comma++
      let close = comma + 1
      while (close < significant.length && !is(close, ')')) close++
      if (is(comma, ',') && is(close, ')')) {
        if (options.ignoreIdentitySeed) ignoreIdentityValue(position + 2, comma - 1, '0')
        if (options.ignoreIncrement) ignoreIdentityValue(comma + 1, close - 1, '1')
      }
    }
  }
  if (options.ignoreComments) for (let index = 0; index < tokens.length; index++) if (tokens[index].comment)
    for (let space = index - 1; space >= 0 && tokens[space].space; space--) tokens[space].ignored = true
  for (const token of tokens) {
    if (token.identifier && options.ignoreIdentifierDelimiters) {
      token.value = identifierName(token.value)
      if (!ordinaryIdentifier.test(token.value)) token.value = '[' + token.value.replace(/\]/g, ']]') + ']'
    }
    if (options.ignoreCase && token.literal && token.value.startsWith("n'")) token.value = 'N' + token.value.slice(1)
    if (options.ignoreCase && !token.literal && !token.comment) token.value = token.value.toUpperCase()
  }
  if (options.ignoreCheckConstraintValueOrder) normalizeCheckValueLists(tokens, options)
  return tokens
}

// Keep the conservative grammar and ordinal sorting in sync with SchemaCompareSql.
function normalizeCheckValueLists(tokens:ComparisonToken[], options:SchemaCompareOptions) {
  const significant = tokens.filter(token => !token.space && !token.comment)
  const is = (index:number, value:string) => index < significant.length && !significant[index].identifier && !significant[index].literal && significant[index].text.toUpperCase() === value
  const close = (first:number, end:number) => {
    let depth = 0
    for (let index = first; index < end; index++) {
      if (is(index, '(')) depth++
      if (is(index, ')') && --depth === 0) return index
    }
    return -1
  }
  for (let index = 0; index < significant.length; index++) {
    if (!is(index, 'CHECK')) continue
    let first = index + 1
    if (is(first, 'NOT') && is(first + 1, 'TRUSTED')) first += 2
    if (is(first, 'DISABLED')) first++
    if (is(first, 'NOT') && is(first + 1, 'FOR') && is(first + 2, 'REPLICATION')) first += 3
    if (!is(first, '(')) continue
    const last = close(first, significant.length)
    if (last < 0) continue
    const startToken = tokens.indexOf(significant[first]); const endToken = tokens.indexOf(significant[last])
    if (!options.ignoreComments && tokens.slice(startToken, endToken + 1).some(token => token.comment)) continue
    let column:string | undefined; const values:string[] = []
    const readColumn = (position:number) => {
      const token = significant[position]
      if (token.literal || token.ignored || !(token.identifier || ordinaryIdentifier.test(token.text))) return false
      if (column !== undefined && column !== token.value) return false
      column = token.value; return true
    }
    const parse = (begin:number, end:number):boolean => {
      while (is(begin, '(') && close(begin, end) === end - 1) { begin++; end-- }
      let part = begin
      for (let position = begin; position < end; position++) {
        if (is(position, '(')) { position = close(position, end); if (position < 0) return false }
        else if (is(position, 'OR')) { if (!parse(part, position)) return false; part = position + 1 }
      }
      if (part !== begin) return parse(part, end)
      if (end - begin === 3 && readColumn(begin) && is(begin + 1, '=') && significant[begin + 2].literal) {
        values.push(significant[begin + 2].value); return true
      }
      if (end - begin < 5 || !readColumn(begin) || !is(begin + 1, 'IN') || !is(begin + 2, '(') || close(begin + 2, end) !== end - 1) return false
      for (let position = begin + 3; position < end - 1; position += 2) {
        if (!significant[position].literal || (position + 1 < end - 1 && !is(position + 1, ','))) return false
        values.push(significant[position].value)
      }
      return (end - begin) % 2 === 1
    }
    if (!parse(first, last + 1) || values.length < 2 || /[\r\n]/.test(column ?? '') || values.some(value => /[\r\n]/.test(value)) || new Set(values.map(value => /^N'/i.test(value))).size !== 1) continue
    for (let position = startToken; position <= endToken; position++) { tokens[position].ignored = true; tokens[position].group = startToken }
    significant[first].ignored = false
    significant[first].value = `(${column} IN (${values.sort().join(',')}))`
  }
}

function requiresSeparator(previous:string, value:string) {
  const word = (character:string) => /^[\p{L}\p{N}_@#$]$/u.test(character)
  const current = value[0]
  return ((word(previous) || [']', '"', ')', "'"].includes(previous)) && (word(current) || ['[', '"', "'"].includes(current))) ||
    (previous === '-' && current === '-') || (previous === '/' && current === '*') || (previous === '*' && current === '/') ||
    (value.startsWith('--') && previous !== '')
}

export function normalizeSchemaSql(sql:string, options:SchemaCompareOptions) {
  return renderComparisonTokens(comparisonTokens(sql, options), options).trim()
}

function renderComparisonTokens(tokens:ComparisonToken[], options:SchemaCompareOptions) {
  let output = ''; let pendingSpace = false; let previousToken:ComparisonToken | undefined
  for (const token of tokens) {
    if (token.ignored) continue
    if (!token.value) continue
    if (token.comment && options.ignoreComments) { pendingSpace = output.length > 0; continue }
    if (token.space && options.ignoreWhitespace) {
      if (previousToken?.text.startsWith('--') && token.text.includes('\n')) { output += '\n'; pendingSpace = false }
      else pendingSpace = output.length > 0
      continue
    }
    if (options.ignoreWhitespace && !token.space) pendingSpace = output.length > 0
    if (pendingSpace) { if (requiresSeparator(output.slice(-1), token.value)) output += ' '; pendingSpace = false }
    output += token.value; previousToken = token
  }
  return output
}

function mergeSegments(segments:Segment[]): Segment[] {
  const merged:Segment[] = []
  for (const segment of segments) {
    const last = merged[merged.length - 1]
    if (last && last.changed === segment.changed) last.text += segment.text
    else merged.push({...segment})
  }
  return merged
}

export function tokenDiff(oldText:string, newText:string, options:SchemaCompareOptions) {
  return diffTokens(comparisonTokens(oldText, options), comparisonTokens(newText, options), options)
}

function diffTokens(oldTokens:ComparisonToken[], newTokens:ComparisonToken[], options:SchemaCompareOptions) {
  const changes = tokenChanges(oldTokens, newTokens, options)
  return {oldSegments:mergeSegments(changes.oldSegments), newSegments:mergeSegments(changes.newSegments)}
}

function tokenChanges(oldTokens:ComparisonToken[], newTokens:ComparisonToken[], options:SchemaCompareOptions) {
  const active = (tokens:ComparisonToken[]) => tokens.map((token, index) => ({token, index})).filter(({token}) =>
    !token.ignored && !(options.ignoreWhitespace && token.space) && !(options.ignoreComments && token.comment))
  const left = active(oldTokens); const right = active(newTokens)
  const matrix = Array.from({length:left.length + 1}, () => Array<number>(right.length + 1).fill(0))
  for (let i = left.length - 1; i >= 0; i--) for (let j = right.length - 1; j >= 0; j--)
    matrix[i][j] = left[i].token.value === right[j].token.value ? matrix[i + 1][j + 1] + 1 : Math.max(matrix[i + 1][j], matrix[i][j + 1])
  const oldChanged = new Set<number>(); const newChanged = new Set<number>(); let i = 0; let j = 0
  while (i < left.length || j < right.length) {
    if (i < left.length && j < right.length && left[i].token.value === right[j].token.value) { i++; j++; continue }
    if (j < right.length && (i === left.length || matrix[i][j + 1] >= matrix[i + 1][j])) newChanged.add(right[j++].index)
    else oldChanged.add(left[i++].index)
  }
  const expandGroups = (tokens:ComparisonToken[], changed:Set<number>) => {
    const groups = new Set([...changed].map(index => tokens[index].group).filter(group => group !== undefined))
    tokens.forEach((token, index) => { if (token.group !== undefined && groups.has(token.group) && !(token.comment && options.ignoreComments)) changed.add(index) })
  }
  expandGroups(oldTokens, oldChanged); expandGroups(newTokens, newChanged)
  return {
    oldSegments:oldTokens.map((token, index) => ({text:token.text, changed:oldChanged.has(index)})),
    newSegments:newTokens.map((token, index) => ({text:token.text, changed:newChanged.has(index)})),
  }
}

type PreparedLine = { text:string, key:string, line:number, tokens:ComparisonToken[] }
function alignColumns(lines:PreparedLine[], order:string[]): PreparedLine[] {
  const start = lines.findIndex(line => line.text === 'COLUMNS:') + 1
  const end = lines.findIndex((line, index) => index >= start && line.text === 'KEYS:')
  if (start === 0 || end < start) return lines
  const names = new Set(order.map(name => name.toUpperCase()))
  const blocks:{name:string, lines:PreparedLine[]}[] = []
  for (const line of lines.slice(start, end)) {
    const identifier = line.text.match(/^  (\[(?:[^\]]|\]\])*\]|"(?:[^"]|"")*"|[\p{L}\p{N}_@#$]+)/u)?.[1]
    const name = identifier ? identifierName(identifier).toUpperCase() : ''
    if (names.has(name)) blocks.push({name, lines:[line]})
    else if (blocks.length) blocks[blocks.length - 1].lines.push(line)
    else return lines
  }
  if (blocks.length !== order.length || new Set(blocks.map(block => block.name)).size !== order.length) return lines
  const byName = new Map(blocks.map(block => [block.name, block.lines]))
  return [...lines.slice(0, start), ...order.flatMap(name => byName.get(name.toUpperCase())!), ...lines.slice(end)]
}

export function sideBySideDiff(source:string | undefined, destination:string | undefined, options:SchemaCompareOptions, columnOrder?:ColumnOrderMismatch): SideBySideRow[] {
  const prepare = (definition?:string) => {
    const sql = (definition || '').replace(/\r\n/g, '\n')
    let lines:PreparedLine[] = sql.split('\n').map((text, index) => ({text, key:'', line:index + 1, tokens:[]}))
    // Lex the complete definition so a line inside a multiline literal or
    // nested comment cannot be mistaken for executable metadata.
    let line = 0
    for (const token of comparisonTokens(sql, options)) {
      const text = token.text.split('\n'); const value = token.value.split('\n')
      for (let index = 0; index < text.length; index++) {
        if (text[index]) lines[line].tokens.push({...token, text:text[index], value:value[index] ?? text[index]})
        if (index + 1 < text.length) {
          lines[line].tokens.push({...token, text:'', value:'\n'})
          line++
        }
      }
    }
    for (const row of lines) row.key = renderComparisonTokens(row.tokens, options)
    if (columnOrder?.canReorder) lines = alignColumns(lines, columnOrder.sourceColumns)
    return lines.filter(line => line.key.length > 0)
  }
  const left = prepare(source); const right = prepare(destination)
  // Line wrapping and removed multiline comments may change the number of
  // display rows while leaving the whole SQL definition equivalent.
  if (normalizeSchemaSql(source || '', options) === normalizeSchemaSql(destination || '', options))
    return Array.from({length:Math.max(left.length, right.length)}, (_, index) => ({kind:'same' as const,
      source:left[index] ? {kind:'same' as const, text:left[index].text, sourceLine:left[index].line} : undefined,
      destination:right[index] ? {kind:'same' as const, text:right[index].text, destinationLine:right[index].line} : undefined,
    }))
  const matrix = Array.from({length:left.length + 1}, () => Array<number>(right.length + 1).fill(0))
  for (let i = left.length - 1; i >= 0; i--) for (let j = right.length - 1; j >= 0; j--)
    matrix[i][j] = left[i].key === right[j].key ? matrix[i + 1][j + 1] + 1 : Math.max(matrix[i + 1][j], matrix[i][j + 1])
  const diff:DiffLine[] = []; let i = 0; let j = 0
  while (i < left.length || j < right.length) {
    if (i < left.length && j < right.length && left[i].key === right[j].key) {
      diff.push({kind:'same', text:left[i].text, counterpartText:right[j].text, sourceLine:left[i++].line, destinationLine:right[j++].line}); continue
    }
    if (j < right.length && (i === left.length || matrix[i][j + 1] >= matrix[i + 1][j])) diff.push({kind:'add', text:right[j].text, tokens:right[j].tokens, destinationLine:right[j++].line})
    else diff.push({kind:'remove', text:left[i].text, tokens:left[i].tokens, sourceLine:left[i++].line})
  }
  const rows:SideBySideRow[] = []; const removed:DiffLine[] = []; const added:DiffLine[] = []
  const flush = () => {
    // Compare the whole changed block so ignored line wrapping cannot make
    // unchanged tokens look edited beside a real change on another line.
    const changes = tokenChanges(removed.flatMap(line => line.tokens!), added.flatMap(line => line.tokens!), options)
    let sourceOffset = 0; let destinationOffset = 0
    for (let index = 0; index < Math.max(removed.length, added.length); index++) {
      const source = removed[index]; const destination = added[index]
      const sourceChanges = changes.oldSegments.slice(sourceOffset, sourceOffset + (source?.tokens?.length || 0))
      const destinationChanges = changes.newSegments.slice(destinationOffset, destinationOffset + (destination?.tokens?.length || 0))
      sourceOffset += sourceChanges.length; destinationOffset += destinationChanges.length
      const sourceChanged = sourceChanges.some(segment => segment.changed); const destinationChanged = destinationChanges.some(segment => segment.changed)
      rows.push({source, destination, kind:sourceChanged || destinationChanged ? 'changed' : 'same', sourceChanged, destinationChanged,
        sourceSegments:source ? mergeSegments(sourceChanges) : undefined, destinationSegments:destination ? mergeSegments(destinationChanges) : undefined})
    }
    removed.length = 0; added.length = 0
  }
  for (const line of diff) {
    if (line.kind === 'same') { flush(); rows.push({source:line, destination:{...line, text:line.counterpartText || ''}, kind:'same'}) }
    else if (line.kind === 'remove') removed.push(line)
    else added.push(line)
  }
  flush()
  return rows
}
