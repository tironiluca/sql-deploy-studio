import { engineNames, selectedEngine } from '../connections'
import ValidationEvidence from '../components/ValidationEvidence'
import ReleaseArtifact from '../components/ReleaseArtifact'
import DeploymentPlanView from '../components/DeploymentPlanView'
import PinnedReleasePicker,{type PinnedReleaseSelection} from '../components/PinnedReleasePicker'
import { useEffect, useRef, useState } from 'react'
import * as api from '../api'
import ConnectionGroups, { GroupingToggle, useConnectionGrouping } from '../components/ConnectionGroups'
import { ConnectionLabel } from '../components/ConnectionContext'
import UploadMigration from '../components/UploadMigration'
import MigrationPicker from '../components/MigrationPicker'
import SelectionActions from '../components/SelectionActions'
import { FindingsSummary, MigrationChecks, useMigrationChecks } from '../components/MigrationFindings'
import DeploymentControls from '../components/DeploymentControls'
import PrivateWorkspaceNotice from '../components/PrivateWorkspaceNotice'
import { earliestSchedule, isFutureSchedule, toUtcIso } from '../fleet'
import '../styles/deploy.css'
import { useWorkspace, useWorkspacePermission } from '../workspace'
import { errorMessage } from '../errors'

const modes = [
  { value: 'Apply', label: 'Apply migrations', description: 'Save changes to the selected databases.', badge: 'Approval required' },
  { value: 'DryRunCompile', label: 'Check SQL compilation', description: 'Check SQL without applying migrations.', badge: 'Dry run' },
  { value: 'DryRunTransaction', label: 'Test in a transaction', description: 'Execute migrations, then roll back the transaction.', badge: 'Dry run' },
  { value: 'Rollback', label: 'Roll back migrations', description: 'Run Down scripts above a specified version.', badge: 'Approval required' },
] as const
type Mode = typeof modes[number]['value']
type Step = 'operation' | 'migrations' | 'release' | 'checks' | 'connections'
type RequestSnapshot = { id: string, status: string, mode: Mode, targets: api.Target[], versions: string[], toVersion: string }
// Statuses after which the run no longer changes by itself. Partially applied and
// interrupted runs wait for a person to reconcile them from History.
const finishedStatuses = new Set(['Succeeded', 'Failed', 'RolledBack', 'Rejected', 'Cancelled', 'PartiallyApplied', 'NeedsReconciliation', 'RollbackFailed'])
const statusLabel = (status: string) => status === 'PendingApproval' ? 'Awaiting approval' : status === 'RolledBack' ? 'Rolled back' : status

// `preselect` is a one-shot request from elsewhere in the app (a saved Schema Compare draft, the
// Fleet page, migration library) to open this page with those migrations ticked; a new `nonce` re-applies it.
export type DeployPreselect = { versions: string[], nonce: number }

export default function DeployPage({ isActive = true, onOpenApprovals, onOpenHistory, onOpenConnections, preselect }: { isActive?: boolean, onOpenApprovals?: () => void, onOpenHistory?: (id: string) => void, onOpenConnections?: () => void, preselect?: DeployPreselect }) {
  const {session, select: selectWorkspace}=useWorkspace()
  const canDeploy=useWorkspacePermission('Deploy')
  useEffect(()=>{const changed=()=>setTargetsReload(v=>v+1);window.addEventListener('credential-selection-changed',changed);return ()=>window.removeEventListener('credential-selection-changed',changed)},[])
  const grouping=useConnectionGrouping()
  const [targets, setTargets] = useState<api.Target[]>([])
  const [targetsLoading, setTargetsLoading] = useState(true)
  const [targetsError, setTargetsError] = useState('')
  const [targetsReload, setTargetsReload] = useState(0)
  const [selected, setSelected] = useState<string[]>([])
  const [draftVersions, setVersions] = useState<string[]>([])
  const [source, setSource] = useState<'drafts' | 'release'>('drafts')
  const [pinnedRelease,setPinnedRelease]=useState<PinnedReleaseSelection>()
  const [migrationsReady, setMigrationsReady] = useState(false)
  const [migrationsReload, setMigrationsReload] = useState(0)
  const [mode, setMode] = useState<Mode>('Apply')
  const [step, setStep] = useState<Step>('operation')
  const [visitedSteps, setVisitedSteps] = useState<Step[]>(['operation'])
  const [reviewedChecks, setReviewedChecks] = useState('')
  const stepContentRef = useRef<HTMLDivElement>(null)
  const stepHeadingRef = useRef<HTMLHeadingElement>(null)
  const previousStep = useRef(step)
  const [toVersion, setToVersion] = useState('')
  const [scheduledAt, setScheduledAt] = useState('')
  const [preselectNotice, setPreselectNotice] = useState('')
  const [filter, setFilter] = useState('')
  const [submitting, setSubmitting] = useState(false)
  const submittingRef = useRef(false)
  const [submitError, setSubmitError] = useState('')
  const [request, setRequest] = useState<RequestSnapshot>()
  const [detail, setDetail] = useState<api.DeploymentDetail>()
  const [monitorError, setMonitorError] = useState('')
  const [followLogs, setFollowLogs] = useState(true)
  const logRef = useRef<HTMLPreElement>(null)

  useEffect(() => {
    if (!isActive) return
    let active = true
    setTargetsLoading(true); setTargetsError('')
    api.listTargets().then(list => {
      if (!active) return
      setTargets(list)
      setSelected(ids => ids.filter(id => list.some(t => t.id === id)))
    }).catch(error => { if (active) setTargetsError(errorMessage(error)) })
      .finally(() => { if (active) setTargetsLoading(false) })
    return () => { active = false }
  }, [targetsReload, isActive])

  useEffect(() => {
    if (!isActive) return
    setMigrationsReady(false)
    setMigrationsReload(value => value + 1)
  }, [isActive])

  // Open on the migration step with exactly the requested migrations ticked,
  // replacing any selection from a previous deployment.
  useEffect(() => {
    if (!preselect?.versions.length) return
    setPinnedRelease(undefined)
    setSource('drafts')
    setMode(current => current === 'Rollback' ? 'DryRunTransaction' : current)
    setVersions([...new Set(preselect.versions)])
    setMigrationsReady(false)
    setMigrationsReload(value => value + 1)
    setStep('migrations'); setVisitedSteps(current => [...new Set<Step>([...current, 'migrations'])])
    setPreselectNotice(`Selected ${preselect.versions.join(', ')} for this deployment. Consider a compile check or transaction simulation (where supported) before requesting approval.`)
  }, [preselect?.nonce])

  // Read persisted logs, including output produced before the create response.
  // Keep monitoring pending requests so approval elsewhere is reflected here.
  useEffect(() => {
    if (!request) return
    let active = true
    let timer: ReturnType<typeof setTimeout>
    async function refresh() {
      let finished = false
      // A scheduled deployment can wait days, so poll it lazily instead of every 2 seconds.
      let delay = 2000
      try {
        const next = await api.getDeployment(request!.id)
        if (!active) return
        setDetail(next); setMonitorError('')
        finished = finishedStatuses.has(next.status)
        if (next.status === 'Scheduled') delay = 15000
      } catch (error) {
        if (active) setMonitorError('Could not refresh deployment: ' + errorMessage(error) + ' Retrying automatically.')
      }
      if (active && !finished) timer = setTimeout(refresh, delay)
    }
    void refresh()
    return () => { active = false; clearTimeout(timer) }
  }, [request])

  useEffect(() => {
    if (followLogs && logRef.current) logRef.current.scrollTop = logRef.current.scrollHeight
  }, [detail?.logs.length, followLogs])

  const needle = filter.trim().toLowerCase()
  const filtered = targets.filter(t => !needle || [t.name, ...(t.tags || [])].some(value => value.toLowerCase().includes(needle)))
  const selectedTargets = targets.filter(t => selected.includes(t.id))
  const engine = selectedEngine(selectedTargets)
  const engineIssue = engine === 'mixed' ? 'Choose connections for a single database engine.'
    : engine === 'mysql' && mode === 'DryRunTransaction' ? 'Use a compile check or a scratch database for MySQL. Some statements commit implicitly.' : ''
  const hiddenSelected = selectedTargets.filter(t => !filtered.includes(t)).length
  const needsMigrations = mode !== 'Rollback'
  const usingRelease = needsMigrations && source === 'release'
  const versions = usingRelease ? pinnedRelease?.versions ?? [] : draftVersions
  const needsApproval = mode === 'Apply' || mode === 'Rollback'
  const modeInfo = modes.find(item => item.value === mode)!
  const migrationsValid = needsMigrations ? (usingRelease ? !!pinnedRelease?.ready : migrationsReady) && versions.length > 0 : !!toVersion.trim()
  const draftChecks = useMigrationChecks(needsMigrations && !usingRelease && migrationsReady ? draftVersions : [], migrationsReload, engine === 'postgresql' || engine === 'mysql' ? engine : 'sqlserver')
  const checkItems = usingRelease ? pinnedRelease?.checks ?? [] : draftChecks.items
  const checksLoading = needsMigrations && !usingRelease && draftChecks.loading
  const checksKey = usingRelease ? 'release:' + pinnedRelease?.releaseId : draftChecks.key
  const findings = checkItems.flatMap(item => item.findings)
  const hasWarnings = needsMigrations && findings.some(finding => finding.severity === 'High' || finding.severity === 'Warning')
  const checksComplete = !checksLoading && (!hasWarnings || reviewedChecks === checksKey)
  const steps = [
    { id: 'operation' as const, label: 'Operation', summary: modeInfo.label, valid: true, panel: 'deploy-operation-step' },
    { id: 'migrations' as const, label: needsMigrations ? 'Migrations' : 'Rollback version', summary: usingRelease ? 'Immutable release' : needsMigrations ? versions.length + ' selected' : toVersion.trim() || 'Choose a version', valid: usingRelease || migrationsValid, panel: 'deploy-migration-step' },
    ...(usingRelease ? [{ id: 'release' as const, label: 'Release', summary: pinnedRelease?.name || 'Choose a release', valid: migrationsValid, panel: 'deploy-release-step' }] : []),
    ...(hasWarnings ? [{ id: 'checks' as const, label: 'Checks', summary: findings.filter(finding => finding.severity !== 'Info').length + ' to review', valid: checksComplete, panel: 'deploy-checks-step' }] : []),
    { id: 'connections' as const, label: 'Connections', summary: selectedTargets.length + ' selected', valid: !!selectedTargets.length && !engineIssue && !targetsLoading && !targetsError, panel: 'deploy-connection-step' },
  ]
  const stepIndex = steps.findIndex(item => item.id === step)
  const nextStep = steps[stepIndex + 1]
  const stepValidation = step === 'migrations' && !usingRelease && !migrationsValid
    ? needsMigrations ? (migrationsReady ? 'Select at least one migration to continue.' : 'Load the migration list before continuing.') : 'Enter the version to roll back to before continuing.'
    : step === 'release' && !migrationsValid ? 'Choose a release with migrations to continue.'
    : checksLoading && (step === 'migrations' || step === 'connections') ? 'Checking selected migrations…' : ''

  function canVisit(next: Step) {
    if (next === 'checks') return migrationsValid && !checksLoading
    if (next === 'connections') return migrationsValid && !checksLoading && (checksComplete || step === 'checks')
    return true
  }
  function goToStep(next: Step) {
    if (submitting || !canVisit(next)) return
    if (step === 'checks' && next === 'connections') setReviewedChecks(checksKey)
    setStep(next)
    setVisitedSteps(current => [...new Set([...current, next])])
  }

  useEffect(() => {
    if (previousStep.current !== step && isActive) {
      stepHeadingRef.current?.focus({ preventScroll: true })
      stepContentRef.current?.scrollTo(0, 0)
    }
    previousStep.current = step
  }, [step, isActive])
  useEffect(() => {
    if (step === 'checks' && !hasWarnings && !checksLoading) setStep(usingRelease ? 'release' : 'migrations')
  }, [step, hasWarnings, checksLoading, usingRelease])
  const missing = [
    ...(engineIssue ? [engineIssue] : []),
    ...(!selectedTargets.length ? ['Select at least one connection.'] : []),
    ...(needsMigrations && !versions.length ? ['Select at least one migration.'] : []),
    ...(!needsMigrations && !toVersion.trim() ? ['Enter the version to roll back to.'] : []),
  ]
  const scheduleInvalid = needsApproval && !!scheduledAt && !isFutureSchedule(scheduledAt)
  // Apply and Rollback need a second person to approve them, and a private workspace has none.
  const privateWorkspace=session.workspaceId.startsWith('user:')
  const privateApproval=needsApproval && privateWorkspace
  const workspaceName=session.workspaces.find(workspace=>workspace.id===session.workspaceId)?.name ?? 'this workspace'
  const deployProjects=session.workspaces.filter(workspace=>workspace.id!==session.workspaceId && !workspace.id.startsWith('user:')
    && (workspace.permissions==='All' || workspace.permissions.split(',').map(permission=>permission.trim()).includes('Deploy')))
  const canStart = canDeploy && migrationsValid && checksComplete && !privateApproval && !targetsLoading && !targetsError && !missing.length && !scheduleInvalid
  const status = detail?.status || request?.status
  // An approved deployment waiting for its scheduled time is not "in progress", so it does not
  // stop you requesting another one.
  const busy = submitting || (!!status && !finishedStatuses.has(status) && status !== 'Scheduled')
  const actionLabel = needsApproval ? 'Request approval' : 'Start dry run'

  async function start() {
    if (step !== 'connections' || !canStart || busy || submittingRef.current) return
    submittingRef.current = true
    setSubmitting(true); setSubmitError('')
    const snapshot = { mode, targets: selectedTargets, versions: needsMigrations ? [...versions] : [], toVersion: needsMigrations ? '' : toVersion.trim() }
    try {
      const result = await api.startDeployment({ mode: snapshot.mode, targetIds: snapshot.targets.map(t => t.id), versions: snapshot.versions, toVersion: snapshot.toVersion,
        scheduledForUtc: needsApproval ? toUtcIso(scheduledAt) : undefined,...(usingRelease && pinnedRelease?{releaseId:pinnedRelease.releaseId,parameters:pinnedRelease.parameters}:{}) })
      setDetail(undefined); setMonitorError(''); setFollowLogs(true)
      setRequest({ ...snapshot, id: result.deploymentId, status: result.status })
    } catch (error) {
      setSubmitError(errorMessage(error))
    } finally {
      submittingRef.current = false
      setSubmitting(false)
    }
  }

  return (
    <div className="card deploy-page">
      <header className="deploy-heading">
        <h2>New deployment</h2>
        <p className="hint">Choose how to run your migrations, select connections, and review your request.</p>
      </header>
      <div className="deploy-layout">
        <fieldset className="deploy-setup" disabled={submitting}>
          <legend className="deploy-sr-only">Deployment setup</legend>
          <nav className="deploy-stepper" aria-label="Deployment steps">
            <ol style={{ gridTemplateColumns: `repeat(${steps.length}, minmax(0, 1fr))` }}>
              {steps.map((item, index) => {
                const number = index + 1
                const complete = visitedSteps.includes(item.id) && item.valid && item.id !== step
                return <li key={item.panel} className={item.id === step ? 'is-current' : complete ? 'is-complete' : ''}>
                  <button type="button" className="deploy-step-button" aria-label={'Step ' + number + ': ' + item.label} aria-current={item.id === step ? 'step' : undefined} aria-controls={item.panel} disabled={!canVisit(item.id)} onClick={() => goToStep(item.id)}>
                    <span className="deploy-step" aria-hidden="true">{complete ? '✓' : number}</span>
                    <span className="deploy-step-label">{item.label}<small>{item.summary}</small></span>
                    {complete && <span className="deploy-sr-only">Completed</span>}
                  </button>
                </li>
              })}
            </ol>
          </nav>
          <div className="deploy-step-content" ref={stepContentRef}>
          <p className="hint deploy-step-progress" aria-live="polite">Step {stepIndex + 1} of {steps.length}</p>
          <section id="deploy-operation-step" className="deploy-section" hidden={step !== 'operation'} aria-labelledby="deploy-mode-heading">
            <h3 id="deploy-mode-heading" ref={step === 'operation' ? stepHeadingRef : undefined} tabIndex={-1}>Choose an operation</h3>
            <div className="deploy-modes" role="radiogroup" aria-label="Deployment mode">
              {modes.map(item => (
                <label key={item.value} className={'deploy-mode ' + (mode === item.value ? 'is-selected' : '')}>
                  <input type="radio" name="deploy-mode" value={item.value} checked={mode === item.value} onChange={() => { setMode(item.value); setSubmitError('') }} />
                  <span><strong>{item.label}</strong><span className="hint">{item.description}</span><span className="badge">{privateWorkspace && item.badge === 'Approval required' ? 'Needs a project workspace' : item.badge}</span></span>
                </label>
              ))}
            </div>
          </section>

          <section id="deploy-migration-step" className="deploy-section" hidden={step !== 'migrations'} aria-labelledby="deploy-migrations-heading">
            <h3 id="deploy-migrations-heading" ref={step === 'migrations' ? stepHeadingRef : undefined} tabIndex={-1}>{needsMigrations ? 'Choose migrations' : 'Choose a rollback version'}</h3>
            {needsMigrations ? <>
              <div className="deploy-source" role="radiogroup" aria-label="Migration source">
                <label className={source === 'drafts' ? 'is-selected' : ''}><input type="radio" name="deploy-source" checked={source === 'drafts'} onChange={() => { setSource('drafts'); setPinnedRelease(undefined) }} />Migration drafts</label>
                <label className={source === 'release' ? 'is-selected' : ''}><input type="radio" name="deploy-source" checked={source === 'release'} onChange={() => setSource('release')} />Immutable release</label>
              </div>
              {usingRelease ? <p className="hint">Choose a saved release or pinned Git import in the next step, then supply its parameters.</p> : <>
              <p className="hint deploy-migration-hint">Already applied migrations are skipped. Scripts run in topic, version group and step order.</p>
              <MigrationPicker selected={draftVersions} onChange={setVersions} reloadKey={migrationsReload} onReadyChange={setMigrationsReady} />
              <details className="deploy-upload">
                <summary>Upload or paste a SQL migration</summary>
                <UploadMigration onUploaded={({ version }) => {
                  setMigrationsReady(false)
                  setVersions(current => current.includes(version) ? current : [...current, version])
                  setMigrationsReload(value => value + 1)
                }} />
              </details>
              {preselectNotice && <p className="hint" role="status">{preselectNotice}</p>}
              {draftChecks.error && <p className="hint">Migration checks are unavailable. You can continue and review the SQL before approval.</p>}
              </>}
            </> : <>
              <label className="deploy-field" htmlFor="deploy-version">Keep migrations up to version</label>
              <input id="deploy-version" className="input" placeholder="e.g. 0001" value={toVersion} onChange={event => setToVersion(event.target.value)} aria-describedby="deploy-rollback-hint" />
              <p id="deploy-rollback-hint" className="hint">Applied migration IDs above this value run their Down scripts in reverse application order. The ID you enter is kept.</p>
            </>}
          </section>

          {source === 'release' && <section id="deploy-release-step" className="deploy-section" hidden={step !== 'release'} aria-labelledby="deploy-release-heading">
            <h3 id="deploy-release-heading" ref={step === 'release' ? stepHeadingRef : undefined} tabIndex={-1}>Choose an immutable release</h3>
            <PinnedReleasePicker key={preselect?.nonce ?? 0} onChange={setPinnedRelease} />
          </section>}

          {hasWarnings && <section id="deploy-checks-step" className="deploy-section" hidden={step !== 'checks'} aria-labelledby="deploy-checks-heading">
            <h3 id="deploy-checks-heading" ref={step === 'checks' ? stepHeadingRef : undefined} tabIndex={-1}>Review migration checks</h3>
            <p className="hint">Review these findings. They are advisory and you can continue. {usingRelease ? 'Frozen release findings use SQL Server checks; native transaction checks are added when planning or previewing a native deployment.' : engine === 'postgresql' || engine === 'mysql' ? 'Native checks cover transaction policy only; review database-specific behavior before deploying.' : 'SQL Server checks are shown until you select a native connection.'}</p>
            <FindingsSummary findings={findings} />
            <MigrationChecks items={checkItems} />
          </section>}

          <section id="deploy-connection-step" className="deploy-section" hidden={step !== 'connections'} aria-labelledby="deploy-targets-heading">
            <h3 id="deploy-targets-heading" ref={step === 'connections' ? stepHeadingRef : undefined} tabIndex={-1}>Choose connections</h3>
            {engine === 'postgresql' && <p className="hint">Use PostgreSQL SQL without GO separators. Compile checks prepare statements on the current schema. Transaction simulation rolls back table changes but may advance sequences.</p>}
            {engine === 'mysql' && <p className="hint">Use InnoDB and MySQL SQL without GO or DELIMITER. For DDL, add <code>-- +migrate Transaction External</code> above the Up section. Review the recovery plan before applying.</p>}
            {usingRelease && (engine === 'postgresql' || engine === 'mysql') && <p className="hint">The release contains frozen SQL Server advisory findings. Native transaction checks run when the selected deployment is planned or previewed.</p>}
            <label className="deploy-field" htmlFor="deploy-target-filter">Search connections</label>
            <input id="deploy-target-filter" className="input" placeholder="Search by name or tag…" value={filter} onChange={event => setFilter(event.target.value)} />
            <SelectionActions total={targets.length} filtered={filtered.length} selected={selectedTargets.length} isFiltered={!!needle} disabled={targetsLoading || !!targetsError}
              onSelectAll={() => setSelected(targets.map(t => t.id))}
              onSelectFiltered={() => setSelected(ids => [...new Set([...ids, ...filtered.map(t => t.id)])])}
              onClear={() => setSelected([])} />
            {!!hiddenSelected && <p className="hint deploy-filter-note">{hiddenSelected} selected {hiddenSelected === 1 ? 'connection is' : 'connections are'} hidden by this search.</p>}
            <GroupingToggle value={grouping.value} onChange={grouping.setValue} ready={grouping.ready} error={grouping.error}/>
            <div className="connection-list deploy-connections" aria-busy={targetsLoading}>
              {targetsLoading ? <p className="hint deploy-empty">Loading connections…</p> : targetsError ? <div className="deploy-empty"><p className="error-message" role="alert">{targetsError}</p><button className="btn nav-button" onClick={() => setTargetsReload(value => value + 1)}>Retry connections</button></div> : !targets.length ? <p className="hint deploy-empty">No connections yet. Add one in Available Connections to get started.</p> : !filtered.length ? <p className="hint deploy-empty">No connections match your search.</p> : <ConnectionGroups targets={filtered} grouped={grouping.value}>{target => (
                <label key={target.id} className={'deploy-connection ' + (selected.includes(target.id) ? 'is-selected' : '')}>
                  <input type="checkbox" checked={selected.includes(target.id)} onChange={event => setSelected(ids => event.target.checked ? [...new Set([...ids, target.id])] : ids.filter(id => id !== target.id))} />
                  <span className="deploy-connection-name"><ConnectionLabel name={target.name} context={target.connectionContext}/></span>
                  <span className="deploy-tags">{target.engine && target.engine !== 'sqlserver' && <span className="badge">{engineNames[target.engine]}</span>}{(target.tags || []).map(tag => <span key={tag} className="badge">{tag}</span>)}</span>
                </label>
              )}</ConnectionGroups>}
            </div>
          </section>
          </div>
          <footer className="deploy-step-footer">
          <div className="deploy-step-actions">
            <button type="button" className="btn nav-button" disabled={stepIndex === 0} onClick={() => goToStep(steps[stepIndex - 1].id)}>Back</button>
            {nextStep ? <button type="button" className="btn" disabled={!canVisit(nextStep.id)} aria-describedby={stepValidation ? 'deploy-step-validation' : undefined} onClick={() => goToStep(nextStep.id)}>Next: {nextStep.label}</button> : hasWarnings && !checksComplete ? <button type="button" className="btn" disabled={checksLoading} onClick={() => goToStep('checks')}>Review checks</button> : <span className="hint">Review your deployment before submitting.</span>}
          </div>
          {stepValidation && <p id="deploy-step-validation" className="hint deploy-step-validation">{stepValidation}</p>}
          </footer>
        </fieldset>

        <aside className={'deploy-sidebar' + (step === 'connections' ? ' is-reviewing' : '') + (request ? ' has-request' : '')}>
          <section className="deploy-panel" aria-labelledby="deploy-review-heading">
            <h3 id="deploy-review-heading">Review deployment</h3>
            <dl className="deploy-summary">
              <div><dt>Operation</dt><dd>{modeInfo.label}</dd></div>
              <div><dt>Connections</dt><dd>{selectedTargets.length} selected</dd></div>
              <div><dt>{needsMigrations ? 'Migrations' : 'Keep version'}</dt><dd>{needsMigrations ? versions.length + ' selected' : toVersion.trim() || 'Not specified'}</dd></div>
              {needsApproval && !privateApproval && <div><dt>Start</dt><dd>{scheduledAt && !scheduleInvalid ? new Date(scheduledAt).toLocaleString() : 'When approved'}</dd></div>}
            </dl>
            {!!selectedTargets.length && <div className="deploy-review-list" aria-label="Selected connections">{selectedTargets.map(t => <span key={t.id} className="badge">{t.name}</span>)}</div>}
            {needsMigrations && !!versions.length && <p className="hint deploy-version-list">Versions: {[...versions].sort().join(', ')}</p>}
            {needsApproval && !privateApproval && <div className="deploy-schedule">
              <label htmlFor="deploy-schedule">Start at (optional)</label>
              <input id="deploy-schedule" className="input" type="datetime-local" min={earliestSchedule()} value={scheduledAt} onChange={event => setScheduledAt(event.target.value)} aria-describedby="deploy-schedule-hint" aria-invalid={scheduleInvalid} />
              <p id="deploy-schedule-hint" className="hint">Your local time. Leave empty to start as soon as it is approved. An approver must still approve it before then; it waits and starts at this time. It never runs more than 30 minutes late: approval after that is refused, and a service outage past it cancels the request.</p>
              {scheduleInvalid && <p className="error-message" role="alert">Choose a time in the future.</p>}
            </div>}
            {privateApproval
              ? <PrivateWorkspaceNotice id="deploy-private-workspace" workspaceName={workspaceName} operation={modeInfo.label} projects={deployProjects}
                  onSwitchWorkspace={selectWorkspace} onOpenConnections={onOpenConnections}
                  onUseDryRun={() => { setMode(engine === 'mysql' ? 'DryRunCompile' : 'DryRunTransaction'); setSubmitError('') }} />
              : <p className={'deploy-notice ' + (needsApproval ? 'requires-approval' : '')}>{needsApproval ? 'This request waits for approval before changing any database.' : 'This dry run starts immediately and does not save migration changes.'}</p>}
            {step === 'connections' && !!missing.length && <ul className="hint deploy-checklist" id="deploy-requirements">{missing.map(message => <li key={message}>{message}</li>)}</ul>}
            {step !== 'connections' && !privateApproval && <p className="hint">Complete the setup steps to submit your request.</p>}
            {submitError && <p className="error-message" role="alert">{submitError}</p>}
            {!canDeploy && <p className="hint">Your project role cannot submit deployments.</p>}
            <button className="btn deploy-submit" onClick={start} disabled={step !== 'connections' || !canStart || busy} aria-describedby={privateApproval ? 'deploy-private-workspace' : step === 'connections' && missing.length ? 'deploy-requirements' : undefined}>{submitting ? 'Submitting…' : actionLabel}</button>
            {busy && !submitting && <p className="hint">Your latest request is {statusLabel(status!).toLowerCase()}. Follow its progress below before starting another.</p>}
          </section>

          <section className="deploy-panel deploy-activity" aria-labelledby="deploy-activity-heading">
            <div className="deploy-panel-heading"><h3 id="deploy-activity-heading">Deployment activity</h3>{status && <span className="badge deploy-status" data-status={status} role="status">{statusLabel(status)}</span>}</div>
            {!request ? <div className="deploy-activity-empty"><strong>Ready when you are</strong><p className="hint">Status and logs will appear here after you submit a deployment.</p></div> : <>
              <p className="hint">{modes.find(item => item.value === request.mode)?.label} · {request.targets.length} {request.targets.length === 1 ? 'connection' : 'connections'}</p>
              <p className="deploy-request-id">Request <code>{request.id}</code></p>
              {status === 'PendingApproval' && <div className="deploy-notice requires-approval"><p>Your request has been submitted. An approver must approve it before it runs.</p>{onOpenApprovals && <button className="btn nav-button" onClick={onOpenApprovals}>Open Approvals</button>}</div>}
              {status === 'Scheduled' && <div className="deploy-notice requires-approval"><p>Approved. It will start automatically at <span className="scheduled-for">{detail?.scheduledForUtc ? new Date(detail.scheduledForUtc).toLocaleString() : 'the scheduled time'}</span>. You can start another request meanwhile; cancel this one from Approvals.</p>{onOpenApprovals && <button className="btn nav-button" onClick={onOpenApprovals}>Open Approvals</button>}</div>}
              {status === 'Cancelled' && detail?.cancelReason && <p className="hint">Cancelled by {detail.cancelledBy}: {detail.cancelReason}</p>}
              {detail?.rejectionReason && <p className="error-message">Reason: {detail.rejectionReason}</p>}
              <ReleaseArtifact key={request.id} deploymentId={request.id}/>
              <DeploymentPlanView key={'plan-'+request.id} deploymentId={request.id}/>
              <ValidationEvidence key={'validation-'+request.id} deploymentId={request.id}/>
              {detail && <DeploymentControls detail={detail} onChanged={setDetail} />}
              {monitorError && <p className="error-message" role="alert">{monitorError}</p>}
              {!!detail?.targets.length && <ul className="deploy-target-statuses" aria-label="Connection status">{detail.targets.map(target => <li key={target.targetId}><span><ConnectionLabel name={target.targetName} context={target.connectionContext}/>{target.message && <small className="hint">{target.message}</small>}</span><span className="badge deploy-status" data-status={target.status}>{statusLabel(target.status)}</span></li>)}</ul>}
              <div className="deploy-log-heading"><h4>Live logs</h4><label><input type="checkbox" checked={followLogs} onChange={event => setFollowLogs(event.target.checked)} /> Follow output</label></div>
              <pre ref={logRef} className="log deploy-log" aria-label="Deployment logs">{detail?.logs.length ? detail.logs.map((log,index) => <span key={index}>[{new Date(log.timestamp).toLocaleTimeString()}] [<ConnectionLabel name={log.targetName} context={detail.targets.find(target=>target.targetId===log.targetId)?.connectionContext}/>] [{log.level}] {log.message}{'\n'}</span>) : status === 'PendingApproval' ? 'Logs will appear after approval.' : finishedStatuses.has(status!) ? 'No log entries for this deployment.' : 'Waiting for deployment output…'}</pre>
              <div className="deploy-activity-footer"><span className="hint">{finishedStatuses.has(status!) ? 'Deployment finished.' : 'Status and logs refresh every 2 seconds.'}</span>{onOpenHistory && <button className="link-button" onClick={() => onOpenHistory(request.id)}>View in History</button>}</div>
            </>}
          </section>
        </aside>
      </div>
    </div>
  )
}
