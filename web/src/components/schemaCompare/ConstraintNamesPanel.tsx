import type { ConstraintRenameScripts, SchemaAdjustmentScript, SchemaObject } from '../../api'
import { duplicateNames, maxConstraintNameLength, plural, renameCandidates, renameKey, validateConstraintName } from './model'
import { CopyButton, DownloadButton, Icon, ScriptView, SideSelector, scriptFileName } from './primitives'

export type AdjustmentOutput = { title: string, action: 'rename-keys' | 'reorder-columns', result: SchemaAdjustmentScript }

type Props = {
  /** Tables whose constraint names are proposed here: ticked for the script, or the one being reviewed. */
  tables: SchemaObject[]
  selected?: SchemaObject
  /** The ticked tables that have a rename to script, and how many constraints that is. */
  renameTables: SchemaObject[]
  renameCount: number
  names: Record<string, string>
  onName: (key: string, value: string) => void
  onUseSuggestions: () => void
  side: 'Source' | 'Destination'
  onSide: (side: 'Source' | 'Destination') => void
  sourceLabel: string
  destinationLabel: string
  busy: boolean
  current: boolean
  highlight: boolean
  onGenerate: (objects: SchemaObject[]) => void
  onGenerateBoth: (object: SchemaObject) => void
  output?: AdjustmentOutput
  onCloseOutput: () => void
  bothScripts?: { table: string, scripts: ConstraintRenameScripts }
  onCloseBothScripts: () => void
}

/**
 * Proposes one name per matching constraint pair and builds the rename scripts: for one database
 * (destination or source), or for both at once so they end up with identical names.
 */
export default function ConstraintNamesPanel({ tables, selected, renameTables, renameCount, names, onName, onUseSuggestions, side, onSide, sourceLabel, destinationLabel, busy, current, highlight, onGenerate, onGenerateBoth, output, onCloseOutput, bothScripts, onCloseBothScripts }: Props) {
  const nameFor = (object: SchemaObject, key: string, suggested: string) => names[key] ?? suggested
  const problems = new Map<string, string>()
  for (const object of tables) {
    const candidates = renameCandidates(object)
    const duplicates = duplicateNames(candidates.map(item => nameFor(object, renameKey(object, item), item.suggestedName)))
    for (const item of candidates) {
      const key = renameKey(object, item); const value = nameFor(object, key, item.suggestedName)
      const message = validateConstraintName(value) || (duplicates.has(value.trim().toLowerCase()) ? 'Another constraint on this table gets the same name.' : '')
      if (message) problems.set(key, message)
    }
  }
  const blocked = busy || !current || problems.size > 0
  const showOutput = current && (output || bothScripts)
  const edited = tables.some(object => renameCandidates(object).some(item => names[renameKey(object, item)] !== undefined))

  return <section className={`schema-names ${showOutput ? 'has-output' : ''}`} aria-label="Constraint names">
    <div className="schema-names-editor">
      <p className="hint">Matching constraints that differ only by name get one proposed name each. Edit a name if you prefer another, then script the rename for one database, or for both at once so they end up identical.</p>
      <details className="schema-note"><summary>How this works</summary>
        <p>Nothing runs from this page. <strong>Rename all selected keys</strong> and <strong>Rename keys on …</strong> build a script for the chosen database; run it, then script the other database with the same names. <strong>Generate rename scripts</strong> builds both at once. Run each through the deployment process and compare again: the names will match.</p>
      </details>
      <div className="schema-names-toolbar">
        <SideSelector side={side} onChange={onSide} sourceLabel={sourceLabel} destinationLabel={destinationLabel} disabled={busy} />
        <div className="schema-panel-actions">
          <button type="button" className="schema-tool" disabled={busy || !edited} onClick={onUseSuggestions}><Icon name="undo" />Use suggested names</button>
          <button type="button" className="schema-tool primary" disabled={blocked || !renameCount} onClick={() => onGenerate(renameTables)}>Rename all selected keys ({renameCount})</button>
          {selected?.renameMismatches?.length ? <button type="button" className="schema-tool" disabled={blocked} onClick={() => onGenerate([selected])}>Rename keys on {selected.schema}.{selected.name}</button> : null}
        </div>
      </div>
      {!current && <p className="schema-banner warn" role="status"><Icon name="warning" /> The comparison is out of date. Compare again before generating scripts.</p>}
      {tables.length === 0
        ? <p className="schema-empty-note">No constraint name differences in the selection. Tick, or select, a table whose constraints differ only by name to propose names here.</p>
        : <div className="schema-rename-proposals">{tables.map(object => <fieldset key={object.key}>
          <legend>{object.schema}.{object.name}</legend>
          {object.nameMismatches?.length ? <button type="button" className="schema-tool schema-fieldset-action" disabled={blocked} aria-label={`Generate rename scripts for ${object.schema}.${object.name}`} onClick={() => onGenerateBoth(object)}>Generate rename scripts</button> : null}
          {renameCandidates(object).map(item => {
            const key = renameKey(object, item); const value = nameFor(object, key, item.suggestedName); const problem = problems.get(key)
            return <div className={`schema-name-row ${problem ? 'invalid' : ''}`} key={key}>
              <span className="kbd">{item.kind}</span>
              <span className="schema-name-pair"><code data-side="Source" title={item.sourceName}>{item.sourceName}</code><code data-side="Dest." title={item.destinationName}>{item.destinationName}</code></span>
              <span className="schema-name-arrow" aria-hidden="true">→</span>
              <span className="schema-name-field">
                <input className="input" value={value} disabled={busy || !current} maxLength={maxConstraintNameLength} spellCheck={false} aria-invalid={!!problem} aria-label={`Proposed name for ${object.schema}.${object.name} ${item.sourceName}`}
                  onChange={event => onName(key, event.target.value)} />
                {names[key] !== undefined && names[key] !== item.suggestedName && <button type="button" className="schema-icon-button" title={`Use ${item.suggestedName}`} aria-label={`Use suggested name ${item.suggestedName}`} onClick={() => onName(key, item.suggestedName)}><Icon name="undo" /></button>}
                {problem && <small role="alert">{problem}</small>}
              </span>
            </div>
          })}
        </fieldset>)}</div>}
    </div>
    {showOutput && <div className="schema-names-output">
      {output && <section className="schema-rename-output" aria-label="Schema adjustment script">
        <div className="schema-panel-header">
          <div><h3>{output.title} — {output.result.targetSide}: {output.result.targetLabel}</h3>
            <p className="hint">{plural(output.result.changeCount, 'change')} across {plural(output.result.objectCount, 'table')}. Run it on the {output.result.targetSide.toLowerCase()} database. Then generate and run the {output.result.targetSide === 'Source' ? 'destination' : 'source'} script with the same names so both match, and compare again.</p></div>
          <div className="schema-panel-actions">
            <CopyButton text={output.result.script} ariaLabel="Copy adjustment script" />
            <DownloadButton fileName={scriptFileName('rename-keys', output.result.targetLabel)} text={output.result.script} />
            <button type="button" className="schema-icon-button" onClick={onCloseOutput} aria-label="Close adjustment script" title="Close"><Icon name="close" /></button>
          </div>
        </div>
        <ScriptView text={output.result.script} label={output.title} highlight={highlight} />
      </section>}
      {bothScripts && <section className="schema-rename-output" aria-label="Constraint rename scripts">
        <div className="schema-panel-header">
          <div><h3>Constraint rename scripts for {bothScripts.table}</h3>
            <p className="hint">Run each script on its own database through the approved deployment process, then compare again: the names will match.</p></div>
          <button type="button" className="schema-tool" onClick={onCloseBothScripts}><Icon name="close" />Close</button>
        </div>
        <div className="schema-rename-scripts">
          {([['Source', bothScripts.scripts.sourceLabel, bothScripts.scripts.sourceScript], ['Destination', bothScripts.scripts.destinationLabel, bothScripts.scripts.destinationScript]] as const).map(([which, label, text], index) =>
            <div className="schema-rename-script" key={which}>
              <div className="schema-panel-header">
                <h4><span className="schema-step">{index + 1}</span>{which}: {label}</h4>
                <div className="schema-panel-actions">
                  <CopyButton text={text} ariaLabel={`Copy ${which.toLowerCase()} rename script`} />
                  <DownloadButton fileName={scriptFileName('rename', which, label)} text={text} label="Download" ariaLabel={`Download ${which.toLowerCase()} rename script`} />
                </div>
              </div>
              <ScriptView text={text} label={`${which} rename script`} highlight={highlight} />
            </div>)}
        </div>
      </section>}
    </div>}
  </section>
}
