import type { DatabaseEngine } from '../../../src/connections'

// Parses the part of SQL that the demo's sample databases understand. Anything else is refused by name,
// so a visitor learns that the demo is limited rather than seeing a wrong result.

export type Value = string | number | boolean | null
export type Kind = 'int' | 'decimal' | 'text' | 'bool' | 'date' | 'null'
export type ColumnDefinition = { name:string, type:string, nullable:boolean, defaultValue?:Value, identity?:boolean, primaryKey?:boolean, references?:{ table:string[], column:string } }
export type Expression =
  | { k:'literal', value:Value, kind:Kind }
  | { k:'column', table?:string, name:string }
  | { k:'parameter', name:string }
  | { k:'unary', op:'-' | 'NOT', value:Expression }
  | { k:'binary', op:string, left:Expression, right:Expression }
  | { k:'isNull', value:Expression, not:boolean }
  | { k:'in', value:Expression, list:Expression[], not:boolean }
  | { k:'between', value:Expression, low:Expression, high:Expression, not:boolean }
  | { k:'like', value:Expression, pattern:Expression, not:boolean, ignoreCase:boolean }
  | { k:'case', subject?:Expression, branches:[Expression, Expression][], otherwise?:Expression }
  | { k:'call', name:string, args:Expression[], distinct:boolean, star:boolean }
  | { k:'cast', value:Expression, type:string }
export type SelectItem = { k:'star', table?:string } | { k:'value', value:Expression, alias?:string }
export type TableReference = { name:string[], alias?:string }
export type Join = { type:'INNER' | 'LEFT' | 'RIGHT' | 'FULL' | 'CROSS', table:TableReference, on?:Expression }
export type Select = {
  distinct:boolean, items:SelectItem[], from?:TableReference, joins:Join[], where?:Expression, groupBy:Expression[], having?:Expression,
  orderBy:{ value:Expression, descending:boolean }[], limit?:Expression, offset?:Expression,
}
export type ForeignKey = { name?:string, column:string, table:string[], references:string }
export type StatementBody =
  | { k:'select', select:Select }
  | { k:'insert', table:string[], columns?:string[], rows?:Expression[][], select?:Select }
  | { k:'update', table:string[], set:[string, Expression][], where?:Expression }
  | { k:'delete', table:string[], where?:Expression }
  | { k:'createTable', name:string[], ifNotExists:boolean, columns:ColumnDefinition[], primaryKey?:{ name?:string, columns:string[] }, foreignKeys:ForeignKey[] }
  | { k:'alterTable', name:string[], actions:({ add:ColumnDefinition } | { drop:string, ifExists:boolean })[] }
  | { k:'drop', type:'TABLE' | 'VIEW', names:string[][], ifExists:boolean }
  | { k:'view', name:string[], mode:'create' | 'alter' | 'replace', select:Select, text:string }
  | { k:'transaction', action:'begin' | 'commit' | 'rollback' }
  | { k:'none' }
export type Statement = StatementBody & { line:number }

export class SqlError extends Error {
  constructor(message:string, readonly line?:number) { super(message) }
}
export function unsupported(what:string, line?:number) {
  return new SqlError(`${what} is not available in this browser demo. Its sample databases run SELECT, simple INSERT, UPDATE and DELETE, and changes to tables, columns and views.`, line)
}

type Token = { kind:'word' | 'quoted' | 'number' | 'string' | 'parameter' | 'symbol' | 'end', text:string, upper:string, start:number, end:number, line:number }

const symbols = ['<>', '!=', '<=', '>=', '||', '::']
function tokenize(sql:string, engine:DatabaseEngine, firstLine:number):Token[] {
  const tokens:Token[] = []
  let position = 0, line = firstLine
  const add = (kind:Token['kind'], text:string, start:number, end:number) => {
    tokens.push({ kind, text, upper:kind === 'word' || kind === 'symbol' ? text.toUpperCase() : '', start, end, line })
  }
  // Reads up to the closing character, where a doubled one stands for itself.
  const quoted = (close:string) => {
    let text = '', index = position + 1
    while (true) {
      if (index >= sql.length) throw new SqlError(`Unclosed quotation mark near '${text.slice(0, 30)}'.`, line)
      if (sql[index] === close) {
        if (sql[index + 1] !== close) return { text, end:index + 1 }
        index++
      }
      text += sql[index++]
    }
  }
  while (position < sql.length) {
    const rest = sql.slice(position)
    const start = position
    const blank = /^(\s+|--[^\n]*|\/\*[\s\S]*?\*\/)/.exec(rest) ?? (engine === 'mysql' ? /^#[^\n]*/.exec(rest) : null)
    if (blank) { line += blank[0].split('\n').length - 1; position += blank[0].length; continue }
    if (rest.startsWith('/*')) throw new SqlError("Missing end comment mark '*/'.", line)
    const character = sql[position]
    const prefix = /^N'/i.test(rest) ? 1 : 0
    if (character === "'" || prefix) {
      position += prefix
      const { text, end } = quoted("'")
      add('string', text, start, end); line += text.split('\n').length - 1; position = end; continue
    }
    if (character === '"' && engine === 'mysql') { const { text, end } = quoted('"'); add('string', text, start, end); position = end; continue }
    if (character === '"' || (character === '`' && engine === 'mysql') || (character === '[' && engine === 'sqlserver')) {
      const { text, end } = quoted(character === '[' ? ']' : character)
      add('quoted', text, start, end); position = end; continue
    }
    const match = /^(\d+(?:\.\d+)?|\.\d+)/.exec(rest)
    if (match) { add('number', match[0], start, position + match[0].length); position += match[0].length; continue }
    const word = /^(@{0,2}[\p{L}_#][\p{L}\p{N}_$#]*)/u.exec(rest)
    if (word) {
      const parameter = /^@[^@]/.test(word[0])
      add(parameter ? 'parameter' : 'word', parameter ? word[0].slice(1) : word[0], start, position + word[0].length)
      position += word[0].length; continue
    }
    const symbol = symbols.find(item => rest.startsWith(item)) ?? character
    if (!symbols.includes(symbol) && !'(),.;=<>+-*/%'.includes(symbol)) throw new SqlError(`Incorrect syntax near '${symbol}'.`, line)
    add('symbol', symbol, start, position + symbol.length); position += symbol.length
  }
  add('end', '', sql.length, sql.length)
  return tokens
}

const reserved = new Set(('ADD ALL ALTER AND AS ASC BEGIN BETWEEN BY CASE CAST COLUMN COMMIT CONSTRAINT CREATE CROSS DELETE DESC DISTINCT DROP ELSE END EXCEPT EXEC EXISTS FETCH FOR FOREIGN FROM FULL GROUP HAVING '
  + 'IN INNER INSERT INTERSECT INTO IS JOIN LEFT LIKE LIMIT MERGE NOT NULL OFFSET ON OR ORDER OUTER PRIMARY REFERENCES RIGHT ROLLBACK SELECT SET TABLE THEN TOP TRUNCATE UNION UPDATE USE VALUES VIEW WHEN WHERE WITH GO').split(' '))
const cannot = new Map(Object.entries({
  WITH:'WITH (common table expressions)', MERGE:'MERGE', EXEC:'Running procedures', EXECUTE:'Running procedures', CALL:'Running procedures', DECLARE:'DECLARE', TRUNCATE:'TRUNCATE',
  GRANT:'GRANT', REVOKE:'REVOKE', DENY:'DENY', USE:'USE', IF:'IF', WHILE:'WHILE', PRINT:'PRINT', EXPLAIN:'EXPLAIN', SHOW:'SHOW', DESCRIBE:'DESCRIBE', DO:'DO', COPY:'COPY', BACKUP:'BACKUP', RESTORE:'RESTORE',
}))

const typeNames:Record<DatabaseEngine, Record<string, string>> = {
  sqlserver:{ INTEGER:'int', DEC:'decimal' },
  postgresql:{ INT:'integer', INT4:'integer', INT8:'bigint', INT2:'smallint', SERIAL:'integer', BIGSERIAL:'bigint', VARCHAR:'character varying', CHAR:'character', DECIMAL:'numeric', BOOL:'boolean', TIMESTAMP:'timestamp without time zone', TIMESTAMPTZ:'timestamp with time zone' },
  mysql:{ INTEGER:'int', NUMERIC:'decimal', BOOLEAN:'tinyint(1)', BOOL:'tinyint(1)' },
}
export function kindOf(type:string):Kind {
  if (/^(small|big|tiny|medium)?int(eger)?\b/i.test(type)) return /^tinyint\(1\)/i.test(type) ? 'bool' : 'int'
  if (/^(decimal|numeric|float|real|double|money|smallmoney)/i.test(type)) return 'decimal'
  if (/^(bit|bool)/i.test(type)) return 'bool'
  if (/^(date|time)/i.test(type)) return 'date'
  return 'text'
}

class Parser {
  private index = 0
  private readonly tokens:Token[]
  constructor(private readonly sql:string, private readonly engine:DatabaseEngine, firstLine:number) { this.tokens = tokenize(sql, engine, firstLine) }

  private current() { return this.tokens[this.index] }
  private at(...words:string[]) { return words.every((word, offset) => this.tokens[this.index + offset]?.upper === word) }
  private accept(...words:string[]) { if (!this.at(...words)) return false; this.index += words.length; return true }
  private expect(...words:string[]) { if (!this.accept(...words)) throw this.syntax() }
  private syntax() {
    const { kind, text, line } = this.current()
    return new SqlError(kind === 'end' ? 'Incorrect syntax: the statement is incomplete.' : `Incorrect syntax near '${text}'.`, line)
  }
  private identifier() {
    const token = this.current()
    if (token.kind !== 'quoted' && (token.kind !== 'word' || reserved.has(token.upper))) throw this.syntax()
    this.index++
    return token.text
  }
  private objectName() {
    const parts = [this.identifier()]
    while (this.accept('.')) parts.push(this.identifier())
    return parts
  }
  private names() {
    this.expect('(')
    const items = [this.identifier()]
    while (this.accept(',')) items.push(this.identifier())
    this.expect(')')
    return items
  }

  script():Statement[] {
    const statements:Statement[] = []
    while (true) {
      while (this.accept(';')) { /* empty statement */ }
      if (this.current().kind === 'end') return statements
      const { line } = this.current()
      statements.push({ line, ...this.statement() })
      // SQL Server lets the next statement follow without a semicolon.
      if (this.current().kind !== 'end' && !this.at(';') && !(this.engine === 'sqlserver' && this.current().kind === 'word')) throw this.syntax()
    }
  }

  private statement():StatementBody {
    const { upper, line } = this.current()
    if (upper === 'SELECT') return { k:'select', select:this.select() }
    if (this.accept('INSERT')) return this.insert()
    if (this.accept('UPDATE')) {
      const table = this.objectName()
      this.expect('SET')
      const set:[string, Expression][] = []
      do { const column = this.objectName().at(-1)!; this.expect('='); set.push([column, this.expression()]) } while (this.accept(','))
      if (this.at('FROM')) throw unsupported('UPDATE … FROM', this.current().line)
      return { k:'update', table, set, where:this.accept('WHERE') ? this.expression() : undefined }
    }
    if (this.accept('DELETE')) {
      this.accept('FROM')
      const table = this.objectName()
      return { k:'delete', table, where:this.accept('WHERE') ? this.expression() : undefined }
    }
    if (this.accept('CREATE', 'TABLE')) return this.createTable()
    if (this.accept('ALTER', 'TABLE')) return this.alterTable()
    if (this.accept('CREATE', 'OR', 'ALTER', 'VIEW') || this.accept('CREATE', 'OR', 'REPLACE', 'VIEW')) return this.view('replace')
    if (this.accept('CREATE', 'VIEW')) return this.view('create')
    if (this.accept('ALTER', 'VIEW')) return this.view('alter')
    if (this.at('DROP', 'TABLE') || this.at('DROP', 'VIEW')) {
      this.index++
      const type = this.tokens[this.index++].upper as 'TABLE' | 'VIEW'
      const ifExists = this.accept('IF', 'EXISTS')
      const names = [this.objectName()]
      while (this.accept(',')) names.push(this.objectName())
      return { k:'drop', type, names, ifExists }
    }
    // The app wraps scripts it opens in Query in TRY/CATCH. A failure already rolls the script back here.
    if (this.accept('BEGIN', 'TRY') || this.accept('END', 'TRY')) return { k:'none' }
    if (this.accept('BEGIN', 'CATCH')) {
      while (!this.at('END', 'CATCH')) { if (this.current().kind === 'end') throw this.syntax(); this.index++ }
      this.index += 2
      return { k:'none' }
    }
    for (const [action, words] of [['begin', ['BEGIN', 'START']], ['commit', ['COMMIT']], ['rollback', ['ROLLBACK']]] as const) {
      if (!(words as readonly string[]).includes(upper)) continue
      this.index++
      if (!this.accept('TRANSACTION') && !this.accept('TRAN')) this.accept('WORK')
      return { k:'transaction', action }
    }
    // Session options such as NOCOUNT, XACT_ABORT, IDENTITY_INSERT or the isolation level change nothing here.
    if (this.accept('SET')) {
      if (this.current().kind === 'parameter') throw unsupported('SET @variable', line)
      while (this.current().kind !== 'end' && !this.at(';')) {
        const { upper:word } = this.current()
        this.index++
        if (word === 'ON' || word === 'OFF') break
      }
      return { k:'none' }
    }
    if (upper === 'CREATE' || upper === 'ALTER' || upper === 'DROP') {
      const next = this.tokens[this.index + 1]
      throw next.kind === 'word' ? unsupported(`${upper} ${next.upper}`, line) : this.syntax()
    }
    throw cannot.has(upper) ? unsupported(cannot.get(upper)!, line) : this.syntax()
  }

  private insert() {
    this.accept('INTO')
    const table = this.objectName()
    if (this.accept('DEFAULT', 'VALUES')) return { k:'insert' as const, table, columns:[], rows:[[]] }
    const columns = this.at('(') ? this.tokens[this.index + 1].upper === ')' ? (this.index += 2, []) : this.names() : undefined
    this.accept('OVERRIDING', 'SYSTEM', 'VALUE')
    if (this.at('SELECT')) return { k:'insert' as const, table, columns, select:this.select() }
    this.expect('VALUES')
    const rows:Expression[][] = []
    do { this.expect('('); rows.push(this.at(')') ? [] : this.list()); this.expect(')') } while (this.accept(','))
    return { k:'insert' as const, table, columns, rows }
  }

  private dataType() {
    const token = this.current()
    if (token.kind !== 'word' && token.kind !== 'quoted') throw this.syntax()
    this.index++
    let name = token.text.toUpperCase()
    if (name === 'CHARACTER' && this.accept('VARYING')) name = 'VARCHAR'
    if (name === 'DOUBLE') this.accept('PRECISION')
    let size = ''
    if (this.accept('(')) {
      const parts:string[] = []
      do { parts.push(this.current().text.toLowerCase()); this.index++ } while (this.accept(','))
      this.expect(')')
      size = `(${parts.join(',')})`
    }
    if (name === 'TIMESTAMP') { if (this.accept('WITH', 'TIME', 'ZONE')) name = 'TIMESTAMPTZ'; else this.accept('WITHOUT', 'TIME', 'ZONE') }
    if (!/^(TINY|SMALL|MEDIUM|BIG)?INT(EGER|2|4|8)?$|^(BIG)?SERIAL$|CHAR$|TEXT$|^(DEC|DECIMAL|NUMERIC|FLOAT|REAL|DOUBLE|MONEY|BIT|BOOL|BOOLEAN|DATE|TIME|DATETIME2?|DATETIMEOFFSET|SMALLDATETIME|TIMESTAMP|TIMESTAMPTZ|UNIQUEIDENTIFIER|UUID)$/.test(name))
      throw unsupported(`The data type ${token.text}`, token.line)
    return (typeNames[this.engine][name] ?? name.toLowerCase()) + size
  }

  private column():ColumnDefinition {
    const name = this.identifier()
    const { upper } = this.current()
    const column:ColumnDefinition = { name, type:this.dataType(), nullable:true }
    if (upper.endsWith('SERIAL')) { column.identity = true; column.nullable = false }
    while (true) {
      const { line } = this.current()
      if (this.accept('NOT', 'NULL')) column.nullable = false
      else if (this.accept('NULL')) column.nullable = true
      else if (this.accept('PRIMARY', 'KEY')) { column.primaryKey = true; column.nullable = false; if (!this.accept('CLUSTERED')) this.accept('NONCLUSTERED') }
      else if (this.accept('IDENTITY')) { column.identity = true; column.nullable = false; if (this.accept('(')) while (!this.accept(')')) { if (this.current().kind === 'end') throw this.syntax(); this.index++ } }
      else if (this.accept('AUTO_INCREMENT') || this.accept('GENERATED', 'ALWAYS', 'AS', 'IDENTITY') || this.accept('GENERATED', 'BY', 'DEFAULT', 'AS', 'IDENTITY')) { column.identity = true; column.nullable = false }
      else if (this.accept('CONSTRAINT')) this.identifier()
      else if (this.accept('DEFAULT')) {
        const depth = this.current().upper === '('
        const value = depth ? this.primary() : this.unary()
        const plain = value.k === 'unary' && value.op === '-' && value.value.k === 'literal' ? -Number(value.value.value) : value.k === 'literal' ? value.value : undefined
        if (plain === undefined) throw unsupported('A default other than a constant', line)
        column.defaultValue = plain
        this.accept('WITH', 'VALUES')
      }
      else if (this.accept('REFERENCES')) { const table = this.objectName(); column.references = { table, column:this.names()[0] } }
      else if (this.at('UNIQUE') || this.at('CHECK') || this.at('COLLATE')) throw unsupported(`${this.current().upper} on a column`, line)
      else return column
    }
  }

  private createTable() {
    const ifNotExists = this.accept('IF', 'NOT', 'EXISTS')
    const name = this.objectName()
    const columns:ColumnDefinition[] = [], foreignKeys:ForeignKey[] = []
    let primaryKey:{ name?:string, columns:string[] } | undefined
    this.expect('(')
    do {
      const constraint = this.accept('CONSTRAINT') ? this.identifier() : undefined
      if (this.accept('PRIMARY', 'KEY')) {
        if (!this.accept('CLUSTERED')) this.accept('NONCLUSTERED')
        primaryKey = { name:constraint, columns:this.names() }
      } else if (this.accept('FOREIGN', 'KEY')) {
        const [column] = this.names()
        this.expect('REFERENCES')
        const table = this.objectName()
        foreignKeys.push({ name:constraint, column, table, references:this.names()[0] })
      } else if (constraint || this.at('UNIQUE') || this.at('CHECK') || this.at('INDEX') || this.at('KEY')) throw unsupported('This table constraint', this.current().line)
      else {
        const column = this.column()
        if (column.primaryKey) primaryKey = { columns:[column.name] }
        if (column.references) foreignKeys.push({ column:column.name, table:column.references.table, references:column.references.column })
        columns.push(column)
      }
    } while (this.accept(','))
    this.expect(')')
    // MySQL table options such as ENGINE=InnoDB.
    if (this.engine === 'mysql') while (this.current().kind !== 'end' && !this.at(';')) this.index++
    for (const column of columns) if (primaryKey?.columns.some(key => key.toLowerCase() === column.name.toLowerCase())) column.nullable = false
    return { k:'createTable' as const, name, ifNotExists, columns, primaryKey, foreignKeys }
  }

  private alterTable() {
    const name = this.objectName()
    const actions:({ add:ColumnDefinition } | { drop:string, ifExists:boolean })[] = []
    let adding = false
    do {
      const { line } = this.current()
      if (this.accept('ADD')) { adding = true; this.accept('COLUMN') }
      else if (this.accept('DROP')) {
        adding = false
        if (!this.accept('COLUMN')) throw unsupported('This ALTER TABLE change', line)
      } else if (!actions.length) throw unsupported('This ALTER TABLE change', line)
      if (adding) {
        if (this.at('CONSTRAINT') || this.at('PRIMARY') || this.at('FOREIGN') || this.at('UNIQUE') || this.at('CHECK') || this.at('DEFAULT') || this.at('INDEX')) throw unsupported('Adding a constraint or index', line)
        actions.push({ add:this.column() })
        if (this.engine === 'mysql' && !this.accept('FIRST') && this.accept('AFTER')) this.identifier()
      } else actions.push({ ifExists:this.accept('IF', 'EXISTS'), drop:this.identifier() })
    } while (this.accept(','))
    return { k:'alterTable' as const, name, actions }
  }

  private view(mode:'create' | 'alter' | 'replace') {
    const name = this.objectName()
    if (this.at('(')) throw unsupported('A column list on a view', this.current().line)
    this.expect('AS')
    const { start } = this.current()
    const select = this.select()
    if (select.orderBy.length && !select.limit && this.engine === 'sqlserver')
      throw new SqlError('The ORDER BY clause is invalid in views, inline functions, derived tables, subqueries, and common table expressions, unless TOP, OFFSET or FOR XML is also specified.', this.current().line)
    return { k:'view' as const, name, mode, select, text:this.sql.slice(start, this.tokens[this.index - 1].end) }
  }

  select():Select {
    this.expect('SELECT')
    const query:Select = { distinct:this.accept('DISTINCT'), items:[], joins:[], groupBy:[], orderBy:[] }
    if (this.engine === 'sqlserver' && this.accept('TOP')) {
      query.limit = this.primary()
      if (this.at('PERCENT') || this.at('WITH', 'TIES')) throw unsupported('TOP … PERCENT or WITH TIES', this.current().line)
    }
    do query.items.push(this.selectItem()); while (this.accept(','))
    if (this.at('INTO')) throw unsupported('SELECT … INTO', this.current().line)
    if (this.accept('FROM')) {
      query.from = this.tableReference()
      while (true) {
        let type:Join['type'] | undefined
        if (this.at('JOIN') || this.accept('INNER')) type = 'INNER'
        else if (this.accept('CROSS')) type = 'CROSS'
        else for (const side of ['LEFT', 'RIGHT', 'FULL'] as const) if (this.accept(side)) { type = side; this.accept('OUTER') }
        if (!type) {
          if (!this.accept(',')) break
          query.joins.push({ type:'CROSS', table:this.tableReference() })
          continue
        }
        if (this.at('APPLY')) throw unsupported('APPLY', this.current().line)
        this.expect('JOIN')
        const table = this.tableReference()
        if (type !== 'CROSS') this.expect('ON')
        query.joins.push({ type, table, on:type === 'CROSS' ? undefined : this.expression() })
      }
    }
    if (this.accept('WHERE')) query.where = this.expression()
    if (this.accept('GROUP', 'BY')) query.groupBy = this.list()
    if (this.accept('HAVING')) query.having = this.expression()
    for (const word of ['UNION', 'INTERSECT', 'EXCEPT', 'WINDOW', 'FOR', 'OPTION']) if (this.at(word)) throw unsupported(word, this.current().line)
    if (this.accept('ORDER', 'BY')) {
      do {
        const value = this.expression()
        const descending = this.accept('DESC')
        if (!descending) this.accept('ASC')
        query.orderBy.push({ value, descending })
      } while (this.accept(','))
    }
    if (this.engine !== 'sqlserver' && this.accept('LIMIT')) {
      query.limit = this.primary()
      if (this.engine === 'mysql' && this.accept(',')) { query.offset = query.limit; query.limit = this.primary() }
    }
    if (this.accept('OFFSET')) {
      query.offset = this.primary()
      if (!this.accept('ROWS')) this.accept('ROW')
      if (this.accept('FETCH')) {
        if (!this.accept('NEXT')) this.expect('FIRST')
        query.limit = this.primary()
        if (!this.accept('ROWS')) this.expect('ROW')
        this.expect('ONLY')
      }
    }
    return query
  }

  private selectItem():SelectItem {
    if (this.accept('*')) return { k:'star' }
    const [first, second, third] = this.tokens.slice(this.index, this.index + 3)
    if ((first.kind === 'word' || first.kind === 'quoted') && second.upper === '.' && third?.upper === '*') { this.index += 3; return { k:'star', table:first.text } }
    // T-SQL also names a column as "alias = expression".
    if (this.engine === 'sqlserver' && second.upper === '=' && (first.kind === 'quoted' || (first.kind === 'word' && !reserved.has(first.upper)))) { this.index += 2; return { k:'value', value:this.expression(), alias:first.text } }
    const value = this.expression()
    const alias = this.accept('AS') ? this.current().kind === 'string' ? this.tokens[this.index++].text : this.identifier()
      : this.current().kind === 'quoted' || (this.current().kind === 'word' && !reserved.has(this.current().upper)) ? this.identifier() : undefined
    return { k:'value', value, alias }
  }

  private tableReference():TableReference {
    if (this.at('(')) throw unsupported('A subquery in FROM', this.current().line)
    const name = this.objectName()
    const alias = this.accept('AS') || this.current().kind === 'quoted' || (this.current().kind === 'word' && !reserved.has(this.current().upper) && this.current().upper !== 'OPTION' && this.current().upper !== 'WINDOW') ? this.identifier() : undefined
    if (this.engine === 'sqlserver' && this.accept('WITH', '(')) while (!this.accept(')')) { if (this.current().kind === 'end') throw this.syntax(); this.index++ }
    return { name, alias }
  }

  private list() {
    const items = [this.expression()]
    while (this.accept(',')) items.push(this.expression())
    return items
  }

  expression():Expression {
    let left = this.conjunction()
    while (this.accept('OR')) left = { k:'binary', op:'OR', left, right:this.conjunction() }
    return left
  }
  private conjunction() {
    let left = this.negation()
    while (this.accept('AND')) left = { k:'binary', op:'AND', left, right:this.negation() }
    return left
  }
  private negation():Expression { return this.accept('NOT') ? { k:'unary', op:'NOT', value:this.negation() } : this.predicate() }
  private predicate():Expression {
    const value = this.sum()
    if (this.accept('IS')) { const not = this.accept('NOT'); this.expect('NULL'); return { k:'isNull', value, not } }
    const not = this.accept('NOT')
    if (this.accept('IN', '(')) {
      if (this.at('SELECT')) throw unsupported('A subquery', this.current().line)
      const list = this.list()
      this.expect(')')
      return { k:'in', value, list, not }
    }
    if (this.accept('BETWEEN')) { const low = this.sum(); this.expect('AND'); return { k:'between', value, low, high:this.sum(), not } }
    if (this.at('LIKE') || (this.engine === 'postgresql' && this.at('ILIKE'))) { const ignoreCase = this.at('ILIKE') || this.engine !== 'postgresql'; this.index++; return { k:'like', value, pattern:this.sum(), not, ignoreCase } }
    if (not) throw this.syntax()
    const { upper } = this.current()
    if (['=', '<>', '!=', '<', '>', '<=', '>='].includes(upper)) { this.index++; return { k:'binary', op:upper === '!=' ? '<>' : upper, left:value, right:this.sum() } }
    return value
  }
  private sum() {
    let left = this.product()
    while (this.at('+') || this.at('-') || (this.engine !== 'mysql' && this.at('||'))) { const op = this.tokens[this.index++].text; left = { k:'binary', op, left, right:this.product() } }
    return left
  }
  private product() {
    let left = this.unary()
    while (this.at('*') || this.at('/') || this.at('%')) { const op = this.tokens[this.index++].text; left = { k:'binary', op, left, right:this.unary() } }
    return left
  }
  private unary():Expression {
    if (this.accept('-')) return { k:'unary', op:'-', value:this.unary() }
    this.accept('+')
    let value = this.primary()
    while (this.engine === 'postgresql' && this.accept('::')) value = { k:'cast', value, type:this.dataType() }
    return value
  }
  private primary():Expression {
    const token = this.current()
    if (token.kind === 'number') { this.index++; return { k:'literal', value:Number(token.text), kind:token.text.includes('.') ? 'decimal' : 'int' } }
    if (token.kind === 'string') { this.index++; return { k:'literal', value:token.text, kind:'text' } }
    if (token.kind === 'parameter') { this.index++; return { k:'parameter', name:token.text } }
    if (this.accept('NULL')) return { k:'literal', value:null, kind:'null' }
    if (this.engine !== 'sqlserver' && (this.at('TRUE') || this.at('FALSE'))) { this.index++; return { k:'literal', value:token.upper === 'TRUE', kind:'bool' } }
    if (this.accept('(')) {
      if (this.at('SELECT')) throw unsupported('A subquery', token.line)
      const value = this.expression()
      this.expect(')')
      return value
    }
    if (this.at('EXISTS')) throw unsupported('A subquery', token.line)
    if (this.accept('CASE')) {
      const subject = this.at('WHEN') ? undefined : this.expression()
      const branches:[Expression, Expression][] = []
      while (this.accept('WHEN')) { const when = this.expression(); this.expect('THEN'); branches.push([when, this.expression()]) }
      const otherwise = this.accept('ELSE') ? this.expression() : undefined
      if (!branches.length) throw this.syntax()
      this.expect('END')
      return { k:'case', subject, branches, otherwise }
    }
    if (this.accept('CAST', '(')) {
      const value = this.expression()
      this.expect('AS')
      const type = this.dataType()
      this.expect(')')
      return { k:'cast', value, type }
    }
    if (this.accept('CURRENT_TIMESTAMP')) return { k:'call', name:'NOW', args:[], distinct:false, star:false }
    if (token.kind === 'word' && this.tokens[this.index + 1].upper === '(') {
      this.index += 2
      const distinct = this.accept('DISTINCT')
      const star = this.accept('*')
      const args = star || this.at(')') ? [] : this.list()
      this.expect(')')
      if (this.at('OVER')) throw unsupported('A window function', token.line)
      return { k:'call', name:token.upper, args, distinct, star }
    }
    if (token.upper.startsWith('@@')) { this.index++; return { k:'call', name:token.upper, args:[], distinct:false, star:false } }
    const parts = this.objectName()
    return { k:'column', name:parts.at(-1)!, table:parts.at(-2) }
  }
}

export function parseSql(sql:string, engine:DatabaseEngine, firstLine = 1):Statement[] { return new Parser(sql, engine, firstLine).script() }

/** Splits a SQL Server script at its GO lines; other engines run a script as one batch. */
export function splitBatches(sql:string, engine:DatabaseEngine):{ text:string, startLine:number, endLine:number }[] {
  const lines = sql.split('\n')
  if (engine !== 'sqlserver') return [{ text:sql, startLine:1, endLine:lines.length }]
  const batches:{ text:string, startLine:number, endLine:number }[] = []
  let start = 0
  for (let index = 0; index <= lines.length; index++) {
    if (index < lines.length && !/^\s*GO\s*;?\s*$/i.test(lines[index])) continue
    const text = lines.slice(start, index).join('\n')
    if (text.trim()) batches.push({ text, startLine:start + 1, endLine:index })
    start = index + 1
  }
  return batches
}
