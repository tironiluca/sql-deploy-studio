import { forwardRef, useEffect, useImperativeHandle, useRef } from 'react'
import * as monaco from 'monaco-editor/editor/editor.api'
import 'monaco-editor/features/codeEditor/register'
import 'monaco-editor/features/suggest/register'
import 'monaco-editor/editor/contrib/suggest/browser/suggestController'
import 'monaco-editor/features/snippet/register'
import 'monaco-editor/features/find/register'
import 'monaco-editor/features/folding/register'
import 'monaco-editor/features/bracketMatching/register'
import 'monaco-editor/features/comment/register'
import 'monaco-editor/features/clipboard/register'
import 'monaco-editor/features/contextmenu/register'
import 'monaco-editor/features/hover/register'
import 'monaco-editor/features/multicursor/register'
import 'monaco-editor/features/wordOperations/register'
import 'monaco-editor/features/codicon/register'
import 'monaco-editor/languages/definitions/sql/register'
import EditorWorker from 'monaco-editor/editor/editor.worker?worker'
import type { DatabaseColumn, DatabaseObject, DatabaseParameter, DatabaseRelationship, DatabaseScriptAction } from '../api'
import { columnBindings, completionContext, objectKey, sqlSuggestions } from '../sql/completion'
import { formatSql } from '../sql/format'
import { queryFontSizeSpec, useSqlPreferences } from '../sql/preferences'
import { useTheme } from '../theme/preferences'
import { errorLine } from '../errors'

self.MonacoEnvironment = { getWorker: () => new EditorWorker() }

export type QueryMetadata = {
  engine:import('../connections').DatabaseEngine,
  loadRelationships:() => Promise<DatabaseRelationship[]>
  objects:DatabaseObject[], loadColumns:(object:DatabaseObject) => Promise<DatabaseColumn[]>,
  loadParameters:(object:DatabaseObject) => Promise<DatabaseParameter[]>,
  loadScript:(object:DatabaseObject, action:DatabaseScriptAction) => Promise<string>,
}
export type QueryEditorHandle = { getSql:() => string, getStartLine:() => number, insert:(text:string) => void, format:() => void, find:() => void, focus:() => void }
export type QueryEditorModels = Map<string, { model:monaco.editor.ITextModel, viewState:monaco.editor.ICodeEditorViewState | null }>
export type QueryEditorProps = {
  engine:import('../connections').DatabaseEngine | 'mixed',
  documentId:string, openDocumentIds:string[],
  models:QueryEditorModels,
  initialValue:string, onChange:(value:string) => void, onRun:() => void,
  metadata?:QueryMetadata, onError:(message:string) => void,
  range?:[number,number], onPosition:(line:number, column:number, selected:boolean, range?:[number,number]) => void, wordWrap:boolean,
}

export default forwardRef<QueryEditorHandle, QueryEditorProps>(function QueryEditor(props, ref) {
  const host = useRef<HTMLDivElement>(null)
  const editorRef = useRef<monaco.editor.IStandaloneCodeEditor>()
  const models = useRef(props.models)
  const activeModelId = useRef(props.documentId)
  const { preferences } = useSqlPreferences()
  const { palette, colorScheme, overrides } = useTheme()
  const latest = useRef({ ...props, preferences })
  latest.current = { ...props, preferences }

  function format() {
    const editor = editorRef.current, model = editor?.getModel()
    if (!editor || !model) return
    try {
      const selection = editor.getSelection()
      const range = selection && !selection.isEmpty() ? selection : model.getFullModelRange()
      const engine = latest.current.engine
      if (engine === 'mixed') return
      const text = formatSql(model.getValueInRange(range), latest.current.preferences.format, engine === 'sqlserver' ? 'tsql' : engine)
      editor.pushUndoStop()
      editor.executeEdits('format-sql', [{ range, text }])
      editor.pushUndoStop()
      latest.current.onError('')
      editor.focus()
    } catch (error) { latest.current.onError(errorLine(error, 'Could not format SQL.')) }
  }

  useImperativeHandle(ref, () => ({
    getSql() {
      const editor = editorRef.current, selection = editor?.getSelection(), model = editor?.getModel()
      return selection && !selection.isEmpty() ? model?.getValueInRange(selection) ?? '' : model?.getValue() ?? latest.current.initialValue
    },
    getStartLine() {
      const selection = editorRef.current?.getSelection()
      return selection && !selection.isEmpty() ? selection.startLineNumber : 1
    },
    insert(text) {
      const editor = editorRef.current, selection = editor?.getSelection()
      if (!editor || !selection) return
      editor.pushUndoStop()
      editor.executeEdits('insert-object', [{ range:selection, text, forceMoveMarkers:true }])
      editor.pushUndoStop(); editor.focus()
    },
    format,
    find() { editorRef.current?.focus(); void editorRef.current?.getAction('actions.find')?.run() },
    focus() { editorRef.current?.focus() },
  }), [])

  useEffect(() => {
    const id = latest.current.documentId
    let entry = models.current.get(id)
    if (!entry) {
      entry = { model:monaco.editor.createModel(latest.current.initialValue, 'sql', monaco.Uri.parse(`file:///queries/${id}.sql`)), viewState:null }
      models.current.set(id, entry)
    }
    const initialFontSize = queryFontSizeSpec(latest.current.preferences.queryFontSize)
    const editor = monaco.editor.create(host.current!, {
      model:entry.model, automaticLayout:true, ariaLabel:'SQL query editor', minimap:{ enabled:false },
      fontFamily:'Consolas, "Cascadia Code", monospace', fontSize:initialFontSize.monacoFontSize, lineHeight:initialFontSize.monacoLineHeight,
      padding:{ top:14, bottom:14 }, scrollBeyondLastLine:false, lineNumbersMinChars:3,
      renderLineHighlight:'all', roundedSelection:false, folding:true,
      fixedOverflowWidgets:true, wordBasedSuggestions:'off', tabCompletion:'off',
      quickSuggestions:{ other:true, comments:false, strings:false },
      suggest:{ showWords:false, preview:true }, accessibilitySupport:'auto',
      stickyScroll:{ enabled:false },
    })
    if (entry.viewState) editor.restoreViewState(entry.viewState)
    editorRef.current = editor
    const position = editor.getPosition(), selection = editor.getSelection()
    latest.current.onPosition(position?.lineNumber ?? 1, position?.column ?? 1, !!selection && !selection.isEmpty())
    const disposables:monaco.IDisposable[] = [
      editor.onDidChangeModelContent(() => { if (activeModelId.current === latest.current.documentId) latest.current.onChange(editor.getValue()) }),
      editor.onDidChangeCursorSelection(e => latest.current.onPosition(e.selection.positionLineNumber, e.selection.positionColumn, !e.selection.isEmpty())),
      editor.addAction({ id:'query.execute', label:'Run selected SQL or entire query', keybindings:[monaco.KeyMod.CtrlCmd | monaco.KeyCode.Enter, monaco.KeyCode.F5], run:() => latest.current.onRun() }),
      editor.addAction({ id:'query.format', label:'Format SQL', keybindings:[monaco.KeyMod.Shift | monaco.KeyMod.Alt | monaco.KeyCode.KeyF], run:format }),
      monaco.languages.registerCompletionItemProvider('sql', {
        triggerCharacters:['.'],
        async provideCompletionItems(activeModel, position, _context, token) {
          const engine = latest.current.engine
          if (activeModel !== editor.getModel() || engine === 'mixed') return { suggestions:[] }
          const model = activeModel
          const metadata = latest.current.metadata
          const version = model.getVersionId()
          const context = completionContext(model.getValue(), model.getOffsetAt(position), metadata?.objects ?? [], engine)
          if (context.suppressed) return { suggestions:[] }
          const columns = new Map<string, DatabaseColumn[]>()
          if (metadata) await Promise.all(columnBindings(context).map(async binding => {
            try { columns.set(objectKey(binding.object), await metadata.loadColumns(binding.object)) }
            catch { /* The workspace shows metadata errors; keywords stay available. */ }
          }))
          if (token.isCancellationRequested || model.isDisposed() || version !== model.getVersionId() || metadata !== latest.current.metadata || engine !== latest.current.engine) return { suggestions:[] }
          const start = model.getPositionAt(context.start), end = model.getPositionAt(context.end)
          const range = new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column)
          const kinds = monaco.languages.CompletionItemKind
          const kindMap = { keyword:kinds.Keyword, function:kinds.Function, schema:kinds.Module, table:kinds.Class, view:kinds.Interface, scalarFunction:kinds.Function, tableFunction:kinds.Function, procedure:kinds.Method, userDefinedType:kinds.TypeParameter, tableType:kinds.Struct, synonym:kinds.Reference, column:kinds.Field, snippet:kinds.Snippet }
          return { suggestions:sqlSuggestions(context, metadata?.objects ?? [], columns, engine).map(item => ({
            label:item.label, insertText:item.insertText, detail:item.detail, kind:kindMap[item.kind], range,
            // Bracketed identifiers and schema-qualified labels need to match the typed fragment.
            filterText:`${model.getValue().slice(context.start, model.getOffsetAt(position))}${item.label}`,
            sortText:`${item.label.toLocaleLowerCase().startsWith(context.prefix.toLocaleLowerCase()) ? '0' : '1'}${item.kind === 'column' ? '0' : item.kind === 'table' || item.kind === 'view' ? '1' : '2'}${item.label}`,
            insertTextRules:item.snippet ? monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet : undefined,
          })) }
        },
      }),
    ]
    return () => {
      const entry = models.current.get(activeModelId.current)
      if (entry) entry.viewState = editor.saveViewState()
      disposables.forEach(d => d.dispose()); editor.dispose(); editorRef.current = undefined
    }
  }, [])

  useEffect(() => {
    // Monaco owns open documents. React receives edit snapshots, which may lag behind
    // typing or completion; replaying them with setValue resets the cursor and undo.
    const editor = editorRef.current
    if (!editor) return
    if (activeModelId.current !== props.documentId) {
      const previous = models.current.get(activeModelId.current)
      if (previous) previous.viewState = editor.saveViewState()
      let next = models.current.get(props.documentId)
      if (!next) {
        next = { model:monaco.editor.createModel(props.initialValue, 'sql', monaco.Uri.parse(`file:///queries/${props.documentId}.sql`)), viewState:null }
        models.current.set(props.documentId, next)
      }
      activeModelId.current = props.documentId
      editor.setModel(next.model)
      if (next.viewState) editor.restoreViewState(next.viewState)
      const position = editor.getPosition(), selection = editor.getSelection()
      latest.current.onPosition(position?.lineNumber ?? 1, position?.column ?? 1, !!selection && !selection.isEmpty())
    }
  }, [props.documentId])

  useEffect(() => {
    for (const [id, entry] of models.current) {
      if (!props.openDocumentIds.includes(id)) { entry.model.dispose(); models.current.delete(id) }
    }
  }, [props.openDocumentIds])

  useEffect(() => {
    const styles = getComputedStyle(document.documentElement)
    const color = (key: string) => styles.getPropertyValue(key).trim()
    monaco.editor.defineTheme('sql-deploy-query', {
      base:colorScheme === 'light' ? 'vs' : 'vs-dark', inherit:preferences.highlightEnabled,
      rules:preferences.highlightEnabled ? [
        { token:'keyword', foreground:color('--sql-keyword').slice(1) }, { token:'predefined', foreground:color('--sql-function').slice(1) },
        { token:'string', foreground:color('--sql-string').slice(1) }, { token:'number', foreground:color('--sql-number').slice(1) },
        { token:'comment', foreground:color('--sql-comment').slice(1), fontStyle:'italic' },
      ] : [{ token:'', foreground:color('--code-text').slice(1) }],
      colors:{
        'editor.background':color('--code-bg'), 'editor.foreground':color('--code-text'),
        'editorLineNumber.foreground':color('--diff-line-number'), 'editorLineNumber.activeForeground':color('--text'),
        'editor.lineHighlightBackground':color('--panel'), 'editor.selectionBackground':color('--row-selected'),
        'editorCursor.foreground':color('--accent'), 'editorWidget.background':color('--panel-raised'),
        'editorWidget.foreground':color('--text'), 'editorWidget.border':color('--border'),
      },
    })
    monaco.editor.setTheme('sql-deploy-query')
    const fontSize = queryFontSizeSpec(preferences.queryFontSize)
    editorRef.current?.updateOptions({
      tabSize:preferences.format.indentSize, insertSpaces:!preferences.format.useTabs, wordWrap:props.wordWrap ? 'on' : 'off',
      fontSize:fontSize.monacoFontSize, lineHeight:fontSize.monacoLineHeight,
    })
  }, [preferences, props.wordWrap, props.documentId, palette, colorScheme, overrides])

  return <div className="query-monaco" ref={host} />
})
