import { test } from 'node:test'
import assert from 'node:assert/strict'
import { bulkMetadataUpdates, hasValidName, isEditable, isEditorDirty, isValidMigrationFileName, maxBulkStep, migrationTemplate, newMigrationFileName } from '../src/migrationEditor'
import type { MigrationEditorState } from '../src/migrationEditor'
import type { MigrationFile, MigrationScript } from '../src/api'

const script: MigrationScript = { file: '0001_add_users.sql', version: '0001', content: 'select 1', revision: 'r1', topic: 'Users', releaseVersion: '1.0', step: 2 }
const saved = (mode: MigrationEditorState['mode'], changes: Partial<MigrationEditorState> = {}): MigrationEditorState =>
  ({ mode, script, file: script.file, content: script.content, metadata: { topic: 'Users', releaseVersion: '1.0', step: 2 }, ...changes })
const draft = (changes: Partial<MigrationEditorState> = {}): MigrationEditorState =>
  ({ mode: 'new', file: '2026_migration.sql', content: migrationTemplate, metadata: { topic: '', releaseVersion: '', step: 0 }, ...changes })

test('file names follow the server rule: a short .sql name without paths, special characters or a leading dot', () => {
  assert.equal(isValidMigrationFileName('0001_add_users.sql'), true)
  assert.equal(isValidMigrationFileName('  0001_add_users.SQL  '), true)
  assert.equal(isValidMigrationFileName('x.sql'), true)
  assert.equal(isValidMigrationFileName('.sql'), false)
  assert.equal(isValidMigrationFileName('0001_add_users.txt'), false)
  assert.equal(isValidMigrationFileName('.hidden_script.sql'), false)
  assert.equal(isValidMigrationFileName('folder/0001_add.sql'), false)
  assert.equal(isValidMigrationFileName('0001*add.sql'), false)
  assert.equal(isValidMigrationFileName(`${'a'.repeat(146)}.sql`), true)
  assert.equal(isValidMigrationFileName(`${'a'.repeat(147)}.sql`), false)
})

test('generated names are timestamped, end in .sql and carry the suffix', () => {
  assert.match(newMigrationFileName(), /^\d{17}_migration\.sql$/)
  assert.match(newMigrationFileName('pasted_migration'), /^\d{17}_pasted_migration\.sql$/)
  assert.equal(isValidMigrationFileName(newMigrationFileName()), true)
})

test('only new and edit open the editable dialog, and only a new script needs a valid name', () => {
  assert.deepEqual(['new', 'edit', 'view', 'delete'].map(mode => isEditable(saved(mode as MigrationEditorState['mode']))), [true, true, false, false])
  assert.equal(isEditable(undefined), false)
  assert.equal(hasValidName(draft({ file: 'bad' })), false)
  assert.equal(hasValidName(draft()), true)
  assert.equal(hasValidName(draft({ file: '0001_add_users.sql' })), true)
  assert.equal(hasValidName(saved('edit', { file: 'bad' })), true)
})

test('a new draft is dirty once its content, name or metadata change', () => {
  assert.equal(isEditorDirty(draft(), '2026_migration.sql'), false)
  assert.equal(isEditorDirty(draft({ content: 'select 1' }), '2026_migration.sql'), true)
  assert.equal(isEditorDirty(draft({ file: 'other.sql' }), '2026_migration.sql'), true)
  assert.equal(isEditorDirty(draft({ metadata: { topic: 'Users', releaseVersion: '', step: 0 } }), '2026_migration.sql'), true)
})

test('an edited script is dirty only when it differs from what was saved', () => {
  assert.equal(isEditorDirty(saved('edit'), ''), false)
  assert.equal(isEditorDirty(saved('edit', { content: 'select 2' }), ''), true)
  assert.equal(isEditorDirty(saved('edit', { metadata: { topic: 'Users', releaseVersion: '1.0', step: 3 } }), ''), true)
  assert.equal(isEditorDirty(saved('view', { content: 'select 2' }), ''), false)
  assert.equal(isEditorDirty(saved('delete'), ''), false)
  assert.equal(isEditorDirty(undefined, ''), false)
})

const file = (name: string, changes: Partial<MigrationFile> = {}): MigrationFile =>
  ({ file: name, version: name.slice(0, 4), hasDown: true, modifiedAt: '2026-01-01T00:00:00Z', revision: `rev-${name}`, topic: 'Old', releaseVersion: '0.9', step: 7, ...changes })
const items = [file('0001_a.sql'), file('0002_b.sql'), file('0003_c.sql', { topic: undefined, releaseVersion: undefined, step: undefined })]
const none = { topic: false, releaseVersion: false, step: false }
const values = { topic: 'New', releaseVersion: '2.0', step: 10 }

test('bulk updates change only the ticked fields and only the selected scripts', () => {
  const updates = bulkMetadataUpdates(items, ['0001_a.sql', '0003_c.sql'], { ...none, topic: true }, values, false)
  assert.deepEqual(updates, [
    { file: '0001_a.sql', revision: 'rev-0001_a.sql', metadata: { topic: 'New', releaseVersion: '0.9', step: 7 } },
    { file: '0003_c.sql', revision: 'rev-0003_c.sql', metadata: { topic: 'New', releaseVersion: '', step: 0 } },
  ])
})

test('bulk steps repeat the value, or count up in list order when sequential', () => {
  const selected = ['0001_a.sql', '0002_b.sql', '0003_c.sql']
  assert.deepEqual(bulkMetadataUpdates(items, selected, { ...none, step: true }, values, false).map(u => u.metadata.step), [10, 10, 10])
  assert.deepEqual(bulkMetadataUpdates(items, selected, { ...none, step: true }, values, true).map(u => u.metadata.step), [10, 11, 12])
  assert.deepEqual(bulkMetadataUpdates(items, selected, none, values, true).map(u => u.metadata.step), [7, 7, 0])
})

test('the largest bulk step leaves room for a full selection of consecutive steps', () => {
  assert.equal(maxBulkStep + 100, 2147483647)
})
