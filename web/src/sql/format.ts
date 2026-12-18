import { format, type IndentStyle } from 'sql-formatter'
import type { SqlFormatPreferences } from './preferences'

/** Reformats SQL text using the given preferences. Throws on unparsable SQL. */
export function formatSql(sql: string, preferences: SqlFormatPreferences, language:'tsql'|'postgresql'|'mysql' = 'tsql'): string {
  const leadingCommaAlias = preferences.indentStyle === 'leadingCommaAlias'
  const formatted = format(sql, {
    language,
    tabWidth: preferences.indentSize,
    useTabs: preferences.useTabs,
    indentStyle: (leadingCommaAlias ? 'standard' : preferences.indentStyle) as IndentStyle,
    keywordCase: preferences.keywordCase,
    functionCase: preferences.keywordCase,
    dataTypeCase: preferences.keywordCase,
    identifierCase: 'preserve',
    linesBetweenQueries: 2,
  })
  return leadingCommaAlias && language === 'tsql' ? toLeadingCommaAliasStyle(formatted, preferences.indentSize) : formatted
}

function leadingSpaces(line: string): number {
  return /^[ \t]*/.exec(line)![0].length
}

/** Marks lines that start inside a multiline string, quoted name, or block comment. */
function tokenContinuationLines(sql: string): boolean[] {
  const continued = [false]
  let quoteEnd = ''
  let commentDepth = 0
  for (let i = 0; i < sql.length; i++) {
    const char = sql[i]
    if (char === '\n') {
      continued.push(quoteEnd !== '' || commentDepth > 0)
    } else if (quoteEnd) {
      if (char === quoteEnd) {
        if (sql[i + 1] === quoteEnd) i++
        else quoteEnd = ''
      }
    } else if (sql.startsWith('/*', i)) {
      commentDepth++
      i++
    } else if (commentDepth > 0) {
      if (sql.startsWith('*/', i)) { commentDepth--; i++ }
    } else if (sql.startsWith('--', i)) {
      const end = sql.indexOf('\n', i)
      if (end < 0) break
      i = end - 1
    } else if (char === "'" || char === '"' || char === '`' || char === '[') {
      quoteEnd = char === '[' ? ']' : char
    }
  }
  return continued
}

/** Rewrites `expr AS alias` to `alias = expr` in every SELECT list found in the SQL. */
function rewriteAliasLine(line: string): string {
  const indent = /^[ \t]*/.exec(line)![0]
  const content = line.slice(indent.length)

  const asPositions: number[] = []
  const asPattern = /\bAS\b/gi
  let match: RegExpExecArray | null
  while ((match = asPattern.exec(content))) asPositions.push(match.index)
  if (asPositions.length === 0) return line

  // The real alias marker is the rightmost AS sitting outside all parens
  // (anything inside parens, e.g. CAST(x AS int), is a type cast, not an alias).
  let aliasAt = -1
  for (const pos of asPositions) {
    let depth = 0
    for (let i = 0; i < pos; i++) {
      if (content[i] === '(') depth++
      else if (content[i] === ')') depth--
    }
    if (depth === 0) aliasAt = pos
  }
  if (aliasAt === -1) return line

  const exprPart = content.slice(0, aliasAt).trimEnd()
  const afterAs = content.slice(aliasAt + 2).trim()
  const aliasMatch = /^(\[[^\]]+\]|"[^"]+"|`[^`]+`|'[^']+'|[^\s,]+)(\s*,)?\s*$/.exec(afterAs)
  if (!exprPart || !aliasMatch) return line

  const alias = aliasMatch[1]
  const trailingComma = aliasMatch[2] ? ',' : ''
  return `${indent}${alias} = ${exprPart}${trailingComma}`
}

/** Rewrites single-line AS aliases and aligns assignment aliases within each SELECT list. */
function applyAliasBeforeValue(lines: string[], continued: boolean[]): void {
  for (let i = 0; i < lines.length; i++) {
    if (continued[i] || !/^\s*SELECT\b/i.test(lines[i])) continue

    const selectIndent = leadingSpaces(lines[i])
    let idx = i + 1
    while (idx < lines.length && lines[idx].trim() === '') idx++
    if (idx >= lines.length || leadingSpaces(lines[idx]) <= selectIndent) continue
    const baseIndent = leadingSpaces(lines[idx])

    let clauseEnd = idx
    while (clauseEnd < lines.length) {
      if (!continued[clauseEnd] && lines[clauseEnd].trim() !== '' && leadingSpaces(lines[clauseEnd]) < baseIndent) break
      clauseEnd++
    }

    const assignments: Array<{ index: number, indent: string, alias: string, value: string }> = []
    let groupStart = idx
    for (let j = idx + 1; j <= clauseEnd; j++) {
      const isBoundary = j === clauseEnd || (!continued[j] && lines[j].trim() !== '' && leadingSpaces(lines[j]) === baseIndent)
      if (isBoundary) {
        if (j - groupStart === 1) lines[groupStart] = rewriteAliasLine(lines[groupStart])
        // Match the entire alias, including escaped delimiters, so an equals sign
        // inside a quoted name cannot be mistaken for the assignment operator.
        const assignment = /^([ \t]*)(\[(?:[^\]]|\]\])*\]|"(?:[^"]|"")*"|'(?:[^']|'')*'|`(?:[^`]|``)*`|[\p{L}_@#][\p{L}\p{N}_@$#]*)[ \t]*=[ \t]*(.*)$/u.exec(lines[groupStart])
        if (assignment) assignments.push({ index: groupStart, indent: assignment[1], alias: assignment[2], value: assignment[3] })
        groupStart = j
      }
    }

    const aliasWidth = assignments.reduce((width, assignment) => Math.max(width, assignment.alias.length), 0)
    for (const { index, indent, alias, value } of assignments) {
      lines[index] = `${indent}${alias.padEnd(aliasWidth)} = ${value}`
    }
    // Keep scanning inside this list so nested SELECTs use their own alias width.
  }
}

/** Moves each row-separating comma from the end of a row to the start of the next one. */
function applyLeadingCommas(lines: string[], tabWidth: number): string[] {
  const n = lines.length
  const strip = new Array<boolean>(n).fill(false)
  const receive = new Array<boolean>(n).fill(false)

  for (let i = 0; i < n; i++) {
    if (lines[i].trim() === '' || !lines[i].trimEnd().endsWith(',')) continue
    let j = i + 1
    while (j < n && lines[j].trim() === '') j++
    if (j < n && leadingSpaces(lines[j]) === leadingSpaces(lines[i])) {
      strip[i] = true
      receive[j] = true
    }
  }

  return lines.map((line, i) => {
    let content = line
    if (strip[i]) content = content.replace(/,\s*$/, '')
    if (receive[i]) {
      const indent = /^[ \t]*/.exec(content)![0]
      const rest = content.slice(indent.length)
      const newIndent = indent.endsWith('\t')
        ? indent.slice(0, -1) + ' '.repeat(tabWidth - 1)
        : indent.slice(0, -1)
      content = `${newIndent},${rest}`
    }
    return content
  })
}

function toLeadingCommaAliasStyle(sql: string, tabWidth: number): string {
  const lines = sql.split('\n')
  applyAliasBeforeValue(lines, tokenContinuationLines(sql))
  return applyLeadingCommas(lines, tabWidth).join('\n')
}
