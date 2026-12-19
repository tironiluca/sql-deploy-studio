import * as api from './api'
import type { DatabaseEngine } from './connections'

export const migrationTemplate = '-- +migrate Up\n-- Add the forward change here.\n\n\n-- +migrate Down\n-- Add the rollback here.\n'

// A timestamped name, so files created at different moments sort in creation order.
export const newMigrationFileName = (suffix = 'migration') => `${new Date().toISOString().replace(/\D/g, '')}_${suffix}.sql`

// The same rule the server applies: a .sql name of up to 150 characters, no path or special characters, no leading dot.
export const isValidMigrationFileName = (file: string) => {
  const name = file.trim()
  return name.length > 4 && name.length <= 150 && !name.startsWith('.') && /\.sql$/i.test(name) && !/[<>:"/\\|?*\x00-\x1f]/.test(name)
}

export type MigrationEditorState = { mode: 'new' | 'view' | 'edit' | 'delete', script?: api.MigrationScript, file: string, content: string, metadata: api.MigrationMetadata, engine?: DatabaseEngine, adaptation?: api.MigrationAdaptation }

export const isEditable = (editor: MigrationEditorState | undefined) => editor?.mode === 'new' || editor?.mode === 'edit'

// Only a new script's name is typed; an existing one keeps the name it was saved with.
export const hasValidName = (editor: MigrationEditorState) => editor.mode !== 'new' || isValidMigrationFileName(editor.file)

export const sameMetadata = (a: api.MigrationMetadata, b: api.MigrationMetadata) => JSON.stringify(a) === JSON.stringify(b)

// The saved metadata an open script is compared against; a new script starts from none.
export const savedMetadata = (editor: MigrationEditorState) => api.migrationMetadata(editor.script ?? {})

// `initialName` is the name generated for a new draft, so that name alone does not count as an edit.
export const isEditorDirty = (editor: MigrationEditorState | undefined, initialName: string) => {
  if (!editor) return false
  if (editor.mode === 'new') return editor.content !== migrationTemplate || editor.file !== initialName || !sameMetadata(editor.metadata, api.migrationMetadata({}))
  return editor.mode === 'edit' && (editor.content !== editor.script?.content || !sameMetadata(editor.metadata, savedMetadata(editor)))
}

export const maxBulkScripts = 100
// 100 below the largest step the server stores, so consecutive steps for a full selection still fit.
export const maxBulkStep = 2147483647 - maxBulkScripts
export type BulkFields = { topic: boolean, releaseVersion: boolean, step: boolean }
export type BulkValues = { topic: string, releaseVersion: string, step: number }
export type MigrationMetadataUpdate = { file: string, revision: string, metadata: api.MigrationMetadata }

// Ticked fields take the bulk value for every selected script; the others keep what each script has.
// With `sequential`, the step counts up from the bulk value in list order.
export const bulkMetadataUpdates = (items: api.MigrationFile[], selected: string[], fields: BulkFields, values: BulkValues, sequential: boolean): MigrationMetadataUpdate[] =>
  items.filter(item => selected.includes(item.file)).map((item, index) => ({
    file: item.file,
    revision: item.revision!,
    metadata: {
      topic: fields.topic ? values.topic : item.topic ?? '',
      releaseVersion: fields.releaseVersion ? values.releaseVersion : item.releaseVersion ?? '',
      step: fields.step ? values.step + (sequential ? index : 0) : item.step ?? 0,
    },
  }))
