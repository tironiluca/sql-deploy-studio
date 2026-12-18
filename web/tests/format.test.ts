import { test } from 'node:test'
import assert from 'node:assert/strict'
import { formatSql } from '../src/sql/format'
import type { SqlFormatPreferences } from '../src/sql/preferences'

const preferences: SqlFormatPreferences = {
  keywordCase: 'upper', indentSize: 4, useTabs: false, indentStyle: 'leadingCommaAlias',
}

test('leading commas style aligns alias assignments as in the SELECT example', () => {
  const sql = `SELECT PCS_PO_ID, PCS_CUT_MATERIAL, PCS_ID = MIN(PCS_ID),
    PCS_DEMAND_NMBR = TRIM(PCS_DEMAND_NMBR),
    PCS_ORIGINAL_CUT_ORDER = IIF(DPT_TYPE = 'SOP', 0, PCS_ORIGINAL_CUT_ORDER),
    CUT_PCS = COUNT(*) FROM PCS`
  const expected = `SELECT
    PCS_PO_ID
   ,PCS_CUT_MATERIAL
   ,PCS_ID                 = MIN(PCS_ID)
   ,PCS_DEMAND_NMBR        = TRIM(PCS_DEMAND_NMBR)
   ,PCS_ORIGINAL_CUT_ORDER = IIF(DPT_TYPE = 'SOP', 0, PCS_ORIGINAL_CUT_ORDER)
   ,CUT_PCS                = COUNT(*)
FROM
    PCS`
  const actual = formatSql(sql, preferences)
  assert.equal(actual, expected)
  assert.equal(formatSql(actual, preferences), actual)
})

test('AS aliases share the same alignment as existing assignments', () => {
  assert.equal(formatSql('SELECT MIN(id) AS id, total_count = COUNT(*), CAST(code AS int) AS code FROM items', preferences), `SELECT
    id          = MIN(id)
   ,total_count = COUNT(*)
   ,code        = CAST(code AS INT)
FROM
    items`)
})

test('each CTE, UNION branch, and nested SELECT aligns its own aliases', () => {
  const sql = `WITH source AS (SELECT x = 1, longer_cte = 2)
    SELECT a = 1, outer_name = (SELECT n = 3, nested_long_name = 4) FROM source
    UNION ALL SELECT b = 5, tail = 6 FROM source`
  const actual = formatSql(sql, preferences)
  assert.match(actual, /x {10}= 1/)
  assert.match(actual, /longer_cte = 2/)
  assert.match(actual, /a {10}= 1/)
  assert.match(actual, /outer_name = \(/)
  assert.match(actual, /n {16}= 3/)
  assert.match(actual, /nested_long_name = 4/)
  assert.match(actual, /b {4}= 5/)
  assert.match(actual, /tail = 6/)
  assert.equal(formatSql(actual, preferences), actual)
})

test('multiline values keep their layout while assignment equals signs align', () => {
  assert.equal(formatSql('SELECT flag = CASE WHEN code = 1 THEN 2 ELSE 3 END, longer_alias = COUNT(*) FROM items', preferences), `SELECT
    flag         = CASE
        WHEN code = 1 THEN 2
        ELSE 3
    END
   ,longer_alias = COUNT(*)
FROM
    items`)
})

test('quoted aliases preserve embedded equals signs and escaped delimiters', () => {
  assert.equal(formatSql(`SELECT [a=b]]c] = 1, "long alias" = 2, 'x=y' = 3`, preferences), `SELECT
    [a=b]]c]     = 1
   ,"long alias" = 2
   ,'x=y'        = 3`)
})

test('tab indentation keeps the first and subsequent assignment columns aligned', () => {
  assert.equal(formatSql('SELECT a = 1, longer_name = 2', { ...preferences, useTabs: true }), `SELECT
\ta           = 1
   ,longer_name = 2`)
})

test('alignment leaves assignment-like text inside multiline strings and comments intact', () => {
  const literal = `'text
    fake = value
    SELECT
        a = 1
        much_longer_name = 2
    tail'`
  const comment = `/* outer
    SELECT
        a = 1
        much_longer_name = 2
*/`
  const sql = `SELECT text_value = ${literal}, ${comment} x = 1, longer_alias = 2 FROM items`
  const actual = formatSql(sql, preferences)
  assert.ok(actual.includes(literal))
  const standard = formatSql(sql, { ...preferences, indentStyle: 'standard' })
  assert.equal(/\/\*[\s\S]*?\*\//.exec(actual)?.[0], /\/\*[\s\S]*?\*\//.exec(standard)?.[0])
})

test('standard style retains its original trailing commas and AS aliases', () => {
  assert.equal(formatSql('SELECT MIN(id) AS id, total_count = COUNT(*) FROM items', { ...preferences, indentStyle: 'standard' }), `SELECT
    MIN(id) AS id,
    total_count = COUNT(*)
FROM
    items`)
})
