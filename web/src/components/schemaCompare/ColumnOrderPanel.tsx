import type { SchemaObject } from '../../api'
import { movedColumns, plural } from './model'
import type { AdjustmentOutput } from './ConstraintNamesPanel'
import { CopyButton, DownloadButton, Icon, ScriptView, SideSelector, scriptFileName } from './primitives'

type Props = {
  /** Every table whose column order or column set differs. */
  tables: SchemaObject[]
  selected?: SchemaObject
  /** The ticked tables that can be reordered. */
  reorderTables: SchemaObject[]
  side: 'Source' | 'Destination'
  onSide: (side: 'Source' | 'Destination') => void
  sourceLabel: string
  destinationLabel: string
  busy: boolean
  current: boolean
  highlight: boolean
  onGenerate: (objects: SchemaObject[]) => void
  output?: AdjustmentOutput
  onCloseOutput: () => void
}

function ColumnChips({ columns, moved }: { columns: string[], moved: Set<string> }) {
  return <ol className="schema-column-chips">{columns.map((name, index) => <li key={`${name}-${index}`} className={moved.has(name.toLowerCase()) ? 'moved' : ''}><span>{index + 1}</span>{name}</li>)}</ol>
}

/** Tables whose columns are in a different order on the two sides, with a script that rebuilds a table in the other side's order. */
export default function ColumnOrderPanel({ tables, selected, reorderTables, side, onSide, sourceLabel, destinationLabel, busy, current, highlight, onGenerate, output, onCloseOutput }: Props) {
  const blocked = busy || !current
  const showOutput = current && output
  return <section className={`schema-names schema-order ${showOutput ? 'has-output' : ''}`} aria-label="Column order">
    <div className="schema-names-editor">
      <p className="hint">Column order is ignored by the comparison unless <strong>Match source column order</strong> is on in Options, which also puts the rebuild into the update script. To make one database match the other from here, choose the side to change and script the reorder. Both tables need the same columns.</p>
      <details className="schema-note"><summary>Before you run a reorder</summary>
        <p>The script rebuilds each table and copies its rows in a transaction, keeping definitions, identity values, constraints and ordinary indexes. Plan a maintenance window. Triggers, explicit permissions, extended properties and advanced table features need a dedicated migration.</p>
      </details>
      <div className="schema-names-toolbar">
        <SideSelector side={side} onChange={onSide} sourceLabel={sourceLabel} destinationLabel={destinationLabel} disabled={busy} />
        <div className="schema-panel-actions">
          <button type="button" className="schema-tool primary" disabled={blocked || !reorderTables.length} onClick={() => onGenerate(reorderTables)}>Reorder selected tables ({reorderTables.length})</button>
          {selected?.columnOrderMismatch?.canReorder && <button type="button" className="schema-tool" disabled={blocked} onClick={() => onGenerate([selected])}>Reorder columns on {selected.schema}.{selected.name}</button>}
        </div>
      </div>
      {!current && <p className="schema-banner warn" role="status"><Icon name="warning" /> The comparison is out of date. Compare again before generating scripts.</p>}
      {tables.length === 0
        ? <p className="schema-empty-note">No table has a different column order.</p>
        : <ul className="schema-order-list">{tables.map(object => {
          const mismatch = object.columnOrderMismatch!
          const moved = movedColumns(mismatch.sourceColumns, mismatch.destinationColumns)
          return <li key={object.key} className={selected?.key === object.key ? 'active' : ''}>
            <div className="schema-order-heading">
              <strong>{object.schema}.{object.name}</strong>
              <span className={`schema-chip-count ${mismatch.canReorder ? 'action-Adjust' : 'action-Delete'}`}>{mismatch.canReorder ? `${plural(moved.size, 'column')} out of place` : 'Column sets differ'}</span>
            </div>
            {mismatch.canReorder
              ? <div className="schema-order-compare">
                <div><span>Source</span><ColumnChips columns={mismatch.sourceColumns} moved={moved} /></div>
                <div><span>Destination</span><ColumnChips columns={mismatch.destinationColumns} moved={moved} /></div>
              </div>
              : <p className="hint">{mismatch.reason}</p>}
          </li>
        })}</ul>}
    </div>
    {showOutput && <div className="schema-names-output">
      <section className="schema-rename-output" aria-label="Schema adjustment script">
        <div className="schema-panel-header">
          <div><h3>{output.title} — {output.result.targetSide}: {output.result.targetLabel}</h3>
            <p className="hint">{plural(output.result.changeCount, 'change')} across {plural(output.result.objectCount, 'table')}. Run it on the {output.result.targetSide.toLowerCase()} database. Then compare again.</p></div>
          <div className="schema-panel-actions">
            <CopyButton text={output.result.script} ariaLabel="Copy adjustment script" />
            <DownloadButton fileName={scriptFileName('reorder-columns', output.result.targetLabel)} text={output.result.script} />
            <button type="button" className="schema-icon-button" onClick={onCloseOutput} aria-label="Close adjustment script" title="Close"><Icon name="close" /></button>
          </div>
        </div>
        <ScriptView text={output.result.script} label={output.title} highlight={highlight} />
      </section>
    </div>}
  </section>
}
