import React from 'react'
import { useSqlPreferences } from './preferences'

// A broad but not exhaustive set of T-SQL reserved words / clause keywords -
// good enough for readable highlighting without pulling in a full parser.
const KEYWORDS = new Set([
  'ADD','ALL','ALTER','AND','ANY','AS','ASC','AUTHORIZATION','BACKUP','BEGIN','BETWEEN','BREAK','BROWSE','BULK','BY',
  'CASCADE','CASE','CHECK','CHECKPOINT','CLOSE','CLUSTERED','COALESCE','COLLATE','COLUMN','COMMIT','COMPUTE','CONSTRAINT',
  'CONTAINS','CONTAINSTABLE','CONTINUE','CONVERT','CREATE','CROSS','CURRENT','CURRENT_DATE','CURRENT_TIME',
  'CURRENT_TIMESTAMP','CURRENT_USER','CURSOR','DATABASE','DBCC','DEALLOCATE','DECLARE','DEFAULT','DELETE','DENY','DESC',
  'DISK','DISTINCT','DISTRIBUTED','DOUBLE','DROP','DUMP','ELSE','END','ERRLVL','ESCAPE','EXCEPT','EXEC','EXECUTE',
  'EXISTS','EXIT','EXTERNAL','FETCH','FILE','FILLFACTOR','FOR','FOREIGN','FREETEXT','FREETEXTTABLE','FROM','FULL',
  'FUNCTION','GO','GOTO','GRANT','GROUP','HAVING','HOLDLOCK','IDENTITY','IDENTITY_INSERT','IDENTITYCOL','IF','IN',
  'INDEX','INNER','INSERT','INTERSECT','INTO','IS','JOIN','KEY','KILL','LEFT','LIKE','LINENO','LOAD','MERGE',
  'NATIONAL','NOCHECK','NONCLUSTERED','NOT','NULL','NULLIF','OF','OFF','OFFSETS','ON','OPEN','OPENDATASOURCE',
  'OPENQUERY','OPENROWSET','OPENXML','OPTION','OR','ORDER','OUTER','OVER','PARTITION','PERCENT','PIVOT','PLAN',
  'PRECISION','PRIMARY','PRINT','PROC','PROCEDURE','PUBLIC','RAISERROR','READ','READTEXT','RECONFIGURE','REFERENCES',
  'REPLICATION','RESTORE','RESTRICT','RETURN','REVERT','REVOKE','RIGHT','ROLLBACK','ROWCOUNT','ROWGUIDCOL','RULE',
  'SAVE','SCHEMA','SECURITYAUDIT','SELECT','SEMANTICKEYPHRASETABLE','SEMANTICSIMILARITYDETAILSTABLE',
  'SEMANTICSIMILARITYTABLE','SESSION_USER','SET','SETUSER','SHUTDOWN','SOME','STATISTICS','SYSTEM_USER','TABLE',
  'TABLESAMPLE','TEXTSIZE','THEN','TO','TOP','TRAN','TRANSACTION','TRIGGER','TRUNCATE','TRY_CONVERT','TSEQUAL',
  'UNION','UNIQUE','UNPIVOT','UPDATE','UPDATETEXT','USE','USER','VALUES','VARYING','VIEW','WAITFOR','WHEN','WHERE',
  'WHILE','WITH','WITHIN','WRITETEXT','OUTPUT','INCLUDE','NOLOCK','READPAST','ROWLOCK','TABLOCK',
  'TABLOCKX','UPDLOCK','XLOCK','ROLLUP','CUBE','GROUPING','SETS','MATCHED','TARGET','SOURCE','THROW','SEQUENCE',
  'SYNONYM','SCHEMABINDING',
])

const FUNCTIONS = new Set([
  'ABS','AVG','CAST','CEILING','CHARINDEX','COALESCE','COUNT','COUNT_BIG','DATEADD','DATEDIFF','DATEFROMPARTS',
  'DATENAME','DATEPART','DAY','FLOOR','FORMAT','GETDATE','GETUTCDATE','ISDATE','ISNULL','ISNUMERIC','LEFT','LEN',
  'LOWER','LTRIM','MAX','MIN','MONTH','NEWID','NEWSEQUENTIALID','NULLIF','OBJECT_ID','OBJECT_NAME','PARSENAME',
  'PATINDEX','QUOTENAME','REPLACE','REPLICATE','REVERSE','RIGHT','ROUND','ROW_NUMBER','RANK','DENSE_RANK','NTILE',
  'RTRIM','SCOPE_IDENTITY','SPACE','SQRT','STDEV','STR','STRING_AGG','STRING_SPLIT','STUFF','SUBSTRING','SUM',
  'SUSER_SNAME','SWITCHOFFSET','SYSDATETIME','SYSUTCDATETIME','TOP','TRIM','TRY_CAST','TRY_PARSE','TYPE_NAME',
  'UPPER','YEAR','LAG','LEAD','FIRST_VALUE','LAST_VALUE',
])

const TOKEN_PATTERN = /\/\*[\s\S]*?\*\/|--[^\r\n]*|N?'(?:''|[^'])*'|\[[^\]]*\]|@@?[A-Za-z_][A-Za-z0-9_]*|\b\d+\.?\d*(?:[eE][+-]?\d+)?\b|\b[A-Za-z_][A-Za-z0-9_]*\b/g

export type SqlTokenKind = 'comment' | 'string' | 'bracket' | 'variable' | 'number' | 'keyword' | 'function' | 'text'

export interface SqlToken {
  kind: SqlTokenKind
  text: string
}

function classify(token: string): SqlTokenKind {
  if (token.startsWith('--') || token.startsWith('/*')) return 'comment'
  if (token.startsWith("'") || token.startsWith("N'")) return 'string'
  if (token.startsWith('[')) return 'bracket'
  if (token.startsWith('@')) return 'variable'
  if (/^\d/.test(token)) return 'number'
  const upper = token.toUpperCase()
  if (KEYWORDS.has(upper)) return 'keyword'
  if (FUNCTIONS.has(upper)) return 'function'
  return 'text'
}

/** Splits SQL text into classified tokens for highlighting. */
export function tokenizeSql(sql: string): SqlToken[] {
  const tokens: SqlToken[] = []
  let cursor = 0
  let match: RegExpExecArray | null
  TOKEN_PATTERN.lastIndex = 0
  while ((match = TOKEN_PATTERN.exec(sql)) !== null) {
    if (match.index > cursor) tokens.push({ kind: 'text', text: sql.slice(cursor, match.index) })
    tokens.push({ kind: classify(match[0]), text: match[0] })
    cursor = match.index + match[0].length
  }
  if (cursor < sql.length) tokens.push({ kind: 'text', text: sql.slice(cursor) })
  return tokens
}

const CLASS_BY_KIND: Partial<Record<SqlTokenKind, string>> = {
  comment: 'sql-comment',
  string: 'sql-string',
  bracket: 'sql-bracket',
  variable: 'sql-variable',
  number: 'sql-number',
  keyword: 'sql-keyword',
  function: 'sql-function',
}

/** Renders SQL as highlighted spans, or plain text when `enabled` is false. */
export function renderSql(sql: string, enabled: boolean): React.ReactNode {
  if (!enabled || !sql) return sql
  return tokenizeSql(sql).map((token, index) => {
    const className = CLASS_BY_KIND[token.kind]
    return className ? <span className={className} key={index}>{token.text}</span> : <React.Fragment key={index}>{token.text}</React.Fragment>
  })
}

/** A `<code>` block that highlights SQL according to the current user preferences. */
export function SqlCode({ sql, className }: { sql: string, className?: string }) {
  const { preferences } = useSqlPreferences()
  return <code className={className}>{renderSql(sql, preferences.highlightEnabled)}</code>
}
