import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import type { SchemaCompareOptions } from '../src/api'
import { normalizeSchemaSql, sideBySideDiff } from '../src/sql/schemaCompare'

const flags = ['ignoreCase', 'ignoreWhitespace', 'ignoreComments', 'ignoreIdentifierDelimiters', 'ignoreDefaultSchemaQualifiers',
  'ignoreColumnCollation', 'ignoreIdentitySeed', 'ignoreIncrement', 'ignoreWithNocheckOnCheckConstraints', 'ignoreWithNocheckOnForeignKeys', 'ignoreCheckConstraintValueOrder'] as const
const cases:{name:string, requiredFlags:string[]|null, source:string, destination:string}[] = JSON.parse(readFileSync(new URL('../../tests/fixtures/schema-compare-rules.json', import.meta.url), 'utf8'))

for (const item of cases) test(item.name + ': all flag combinations', () => {
  for (let mask = 0; mask < 1 << flags.length; mask++) {
    const enabled = flags.filter((_, index) => (mask & (1 << index)) !== 0)
    const options = Object.fromEntries([['defaultSchema', 'dbo'], ...flags.map(flag => [flag, enabled.includes(flag)])]) as SchemaCompareOptions
    const identical = item.requiredFlags !== null && item.requiredFlags.every(flag => (enabled as readonly string[]).includes(flag))
    const context = item.name + '; enabled: ' + enabled.join(', ')
    assert.equal(normalizeSchemaSql(item.source, options) === normalizeSchemaSql(item.destination, options), identical, context)
    const diff = sideBySideDiff(item.source, item.destination, options)
    assert.equal(diff.every(row => row.kind === 'same'), identical, context + '; displayed diff')
    if (identical) assert.ok(diff.every(row => !row.sourceSegments?.some(segment => segment.changed) && !row.destinationSegments?.some(segment => segment.changed)), context)
  }
})
