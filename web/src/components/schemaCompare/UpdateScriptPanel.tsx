import { useEffect, useId, useMemo, useRef, useState, type FormEvent } from 'react'
import { formatSql } from '../../sql/format'
import { useSqlPreferences } from '../../sql/preferences'
import { actionLabel, plural, type ObjectAction } from './model'
import { CopyButton, DownloadButton, Icon, ScriptView, scriptFileName } from './primitives'
import { errorLine } from '../../errors'
import type { ScriptIssue } from '../../api'

type Props = {
  script: string
  /** False when the endpoints, scope or rules changed after the script was built. */
  current: boolean
  /** False when only how the script is written (such as blocking on data loss) changed since it was built. */
  settingsCurrent?: boolean
  /** What to know before running the script: what will stop it, what it leaves broken and what it handles. */
  issues?: ScriptIssue[]
  building: boolean
  /** The live selection, shown before a script exists. */
  summary: Record<ObjectAction, number>
  /** What the shown script was built from (the selection can change afterwards). */
  builtSummary: Record<ObjectAction, number>
  selectedCount: number
  includeDrops: boolean
  /** Destination-only objects in the results, which stay out of the script unless drops are enabled. */
  droppableCount: number
  sourceLabel: string
  destinationLabel: string
  onOpenQuery?: (script: string) => void
}

const summaryActions: ObjectAction[] = ['Add', 'Change', 'Delete', 'Adjust']

export function SelectionSummary({ summary }: { summary: Record<ObjectAction, number> }) {
  const parts = summaryActions.filter(action => summary[action] > 0)
  if (!parts.length) return <span className="schema-summary-chips">Nothing selected</span>
  return <span className="schema-summary-chips">{parts.map(action => <span key={action} className={`schema-chip-count action-${action}`}><b>{summary[action]}</b> {actionLabel[action]}</span>)}</span>
}

/** The generated update script: what went into it, a destructive-change warning, and copy / download / format tools. */
export default function UpdateScriptPanel({ script, current, settingsCurrent = true, issues = [], building, summary, builtSummary, selectedCount, includeDrops, droppableCount, sourceLabel, destinationLabel, onOpenQuery }: Props) {
  const { preferences } = useSqlPreferences()
  const [applyFormatting, setApplyFormatting] = useState(false)
  const [line, setLine] = useState('')
  const [lineError, setLineError] = useState('')
  const listing = useRef<HTMLDivElement>(null)
  const lineInput = useId()
  useEffect(() => { setLine(''); setLineError('') }, [script])

  const { displayScript, formatError } = useMemo(() => {
    if (!applyFormatting || !script) return { displayScript: script, formatError: '' }
    try { return { displayScript: formatSql(script, preferences.format), formatError: '' } }
    catch (exception) { return { displayScript: script, formatError: errorLine(exception, 'Could not format this script.') } }
  }, [script, applyFormatting, preferences.format])
  const lineCount = useMemo(() => displayScript.replace(/\r\n/g, '\n').split('\n').length, [displayScript])

  function goToLine(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const target = Number(line)
    if (!Number.isInteger(target) || target < 1 || target > lineCount) { setLineError(`Enter a line from 1 to ${lineCount}.`); return }
    setLineError('')
    listing.current?.querySelector<HTMLElement>(`[data-line-number="${target}"]`)?.scrollIntoView({ block: 'center' })
  }

  if (!script) return <section className="schema-script-panel schema-script-empty" aria-label="Update script">
    <Icon name="script" size={28} />
    <div>
      <p className="schema-empty-title">{building ? 'Building the update script…' : selectedCount ? <>{plural(selectedCount, 'object')} selected · <SelectionSummary summary={summary} /></> : 'No objects selected'}</p>
      <p className="hint">Tick the objects to include, then choose <strong>Build update script</strong> in the toolbar. The script uses the source definitions. This page never runs it: review it, or use <strong>Save as migration…</strong> and deploy it from the Deploy page.</p>
      {!includeDrops && droppableCount > 0 && <p className="hint"><Icon name="info" size={14} /> {plural(droppableCount, 'object')} exist only on the destination and stay out of the script. Turn on <strong>Include destructive drops</strong> to script their removal.</p>}
    </div>
  </section>

  const hasDrops = builtSummary.Delete > 0
  const blocked = issues.filter(issue => issue.severity === 'Blocked')
  const warnings = issues.filter(issue => issue.severity === 'Warning')
  const handled = issues.filter(issue => issue.severity === 'Info')
  return <section className="schema-script-panel" aria-label="Update script">
    <div className="schema-panel-header">
      <div>
        <h3>Update script</h3>
        <p className="hint">{sourceLabel} → {destinationLabel} · <SelectionSummary summary={builtSummary} /> · {plural(lineCount, 'line')}</p>
      </div>
      <div className="schema-panel-actions">
        <label className="schema-toggle"><input type="checkbox" checked={applyFormatting} onChange={event => setApplyFormatting(event.target.checked)} /> Format with my preferences</label>
        <form className="schema-script-go-to-line" onSubmit={goToLine}>
          <label htmlFor={lineInput}>Go to line</label>
          <input id={lineInput} className="input" type="number" min="1" max={lineCount} value={line} onChange={event => setLine(event.target.value)} />
          <button className="schema-tool" type="submit">Go</button>
        </form>
        {onOpenQuery && <button type="button" className="schema-tool" disabled={!current || !settingsCurrent || building} onClick={() => onOpenQuery(displayScript)} title="Open this script in a new Query tab for review and execution"><Icon name="script" />Open in Query Tab</button>}
        <CopyButton text={displayScript} />
        <DownloadButton fileName={scriptFileName('schema-update', sourceLabel, 'to', destinationLabel)} text={displayScript} />
      </div>
    </div>
    {current && !settingsCurrent && <p className="schema-banner warn" role="status"><Icon name="warning" /> The script options changed after this script was built. Build the update script again to apply them.</p>}
    {hasDrops && current && <p className="schema-banner danger" role="note"><Icon name="warning" /> This script drops {plural(builtSummary.Delete, 'object')} from the destination. Review every DROP before you run it.</p>}
    {current && blocked.length > 0 && <div className="schema-banner danger" role="alert"><Icon name="warning" /><div>
      <strong>{plural(blocked.length, 'problem')} will stop this script when it runs.</strong>
      <ul className="schema-issue-list">{blocked.map((issue, index) => <li key={`${issue.code}-${index}`}>{issue.message}</li>)}</ul>
    </div></div>}
    {current && warnings.length > 0 && <div className="schema-banner warn" role="status"><Icon name="warning" /><div>
      <strong>{plural(warnings.length, 'thing')} to check before running it.</strong>
      <ul className="schema-issue-list">{warnings.map((issue, index) => <li key={`${issue.code}-${index}`}>{issue.message}</li>)}</ul>
    </div></div>}
    {current && handled.length > 0 && <details className="schema-issue-handled">
      <summary>{plural(handled.length, 'dependency', 'dependencies')} the script already takes care of</summary>
      <ul className="schema-issue-list">{handled.map((issue, index) => <li key={`${issue.code}-${index}`}>{issue.message}</li>)}</ul>
    </details>}
    {formatError && <p className="error-message">Could not format: {formatError}</p>}
    {lineError && <p className="error-message">{lineError}</p>}
    {current
      ? <ScriptView text={displayScript} label="Generated schema update script" highlight={preferences.highlightEnabled} containerRef={listing} />
      : <p className="schema-banner warn" role="status"><Icon name="warning" /> This script was built from an earlier comparison. Compare again, then build the script again.</p>}
  </section>
}
