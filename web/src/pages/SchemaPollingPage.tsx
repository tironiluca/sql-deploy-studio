import { useEffect, useRef, useState, type FormEvent } from 'react'
import * as api from '../api'
import SchemaCompareOptionsFields from '../components/SchemaCompareOptionsFields'
import SchemaPollingObjectTypesFields from '../components/SchemaPollingObjectTypesFields'
import SchemaPollingBulkEditor from '../components/SchemaPollingBulkEditor'
import SchemaPollingQueue from '../components/SchemaPollingQueue'
import SchemaPollingRunActions, { type RunControls } from '../components/SchemaPollingRunActions'
import { schemaObjectTypes, schemaTypesFor } from '../schemaObjectTypes'
import { engineNames } from '../connections'
import { DEFAULT_SQL_PREFERENCES, useSqlPreferences } from '../sql/preferences'
import '../styles/git-sync.css'
import { errorMessage } from '../errors'
import { useWorkspace, useWorkspacePermission } from '../workspace'

type SqlProfile = { id:string, name:string, purpose:string, ownerUserId?:string, isService:boolean, allowBackgroundUse:boolean, disabled:boolean, revision:string, expiresAtUtc?:string }
type RepositoryCredential = { id:string, repositoryUrl:string, disabled:boolean, allowBackgroundUse:boolean, isService:boolean, revision:string }

const defaultOptions: api.SchemaPollingOptions = { objectTypes: schemaObjectTypes.map(([value]) => value), comparison: { ...DEFAULT_SQL_PREFERENCES.schemaCompare.options, ignoreColumnCollation: true }, ignoreDefaultConstraintNames: true }
const emptyForm = { targetId: '', pollIntervalMinutes: 60, repositoryUrl: '', branch: 'main', personalAccessToken: '', alias: '', enabled: true, options: defaultOptions }
const dateTime = (value: string) => new Date(value).toLocaleString()
const runLabels: Record<string, string> = { Capturing: 'Capturing schema', CaptureRetry:'Waiting to retry capture', Publishing: 'Publishing to Git', Pushing:'Pushing to Git', Pending: 'Waiting to retry', Published: 'Published', NoChange: 'No changes', Failed: 'Failed', Cancelled:'Cancelled' }

export default function SchemaPollingPage() {
  const { preferences } = useSqlPreferences()
  const { session } = useWorkspace()
  const canDeploy = useWorkspacePermission('Deploy')
  const canManageConnections = useWorkspacePermission('ManageConnections')
  const canQuery = useWorkspacePermission('Query')
  const [targets, setTargets] = useState<api.Target[]>([])
  const [tasks, setTasks] = useState<api.SchemaPollingTask[]>([])
  const [loading, setLoading] = useState(true)
  const [targetsLoading, setTargetsLoading] = useState(true)
  const [targetsError, setTargetsError] = useState('')
  const [listError, setListError] = useState('')
  const [formOpen, setFormOpen] = useState(false)
  const [form, setForm] = useState(emptyForm)
  const engine = targets.find(t => t.id === form.targetId)?.engine ?? 'sqlserver'
  const scopedTypes = schemaTypesFor(engine).map(([type]) => type).filter(type => form.options.objectTypes.includes(type))
  const [editingId, setEditingId] = useState<string>()
  const [cloningTask, setCloningTask] = useState<api.SchemaPollingTask>()
  const [profiles, setProfiles] = useState<SqlProfile[]>([])
  const [profileId, setProfileId] = useState('')
  const [profilesLoading, setProfilesLoading] = useState(false)
  const [profilesError, setProfilesError] = useState('')
  const [confirmSqlGrant, setConfirmSqlGrant] = useState(false)
  const [confirmRepositoryGrant, setConfirmRepositoryGrant] = useState(false)
  const [updatingRepositoryGrant, setUpdatingRepositoryGrant] = useState(false)
  const [credentialSourceTaskId, setCredentialSourceTaskId] = useState('')
  const [repositoryCredentialId,setRepositoryCredentialId]=useState('')
  const [repositoryCredentials,setRepositoryCredentials]=useState<RepositoryCredential[]>([])
  const [repositoryCredentialsError, setRepositoryCredentialsError] = useState('')
  useEffect(()=>{api.apiFetch('/api/workspace/repository-credentials').then(setRepositoryCredentials).catch(e=>setRepositoryCredentialsError(errorMessage(e, 'Could not load repository credentials.')))},[])
  const [saving, setSaving] = useState(false)
  const [formError, setFormError] = useState('')
  const [actionError, setActionError] = useState('')
  const [message, setMessage] = useState('')
  const [runningId, setRunningId] = useState<string>()
  const [runningSelected, setRunningSelected] = useState(false)
  const [runFailures, setRunFailures] = useState<{ taskId:string, name:string, error:string }[]>([])
  const [queueRefresh, setQueueRefresh] = useState(0)
  const [changingRun, setChangingRun] = useState(false)
  const [deletingId, setDeletingId] = useState<string>()
  const [removing, setRemoving] = useState(false)
  const [filter, setFilter] = useState('')
  const [selectedIds, setSelectedIds] = useState<string[]>([])
  const [runsTaskId, setRunsTaskId] = useState<string>()
  const [runs, setRuns] = useState<api.SchemaPollingRun[]>([])
  const [runsLoading, setRunsLoading] = useState(false)
  const [runsError, setRunsError] = useState('')
  const [runsRefresh, setRunsRefresh] = useState(0)
  const [branchOptions, setBranchOptions] = useState<string[]>([])
  const [manualBranch, setManualBranch] = useState(false)
  const [discovering, setDiscovering] = useState(false)
  const [discoverError, setDiscoverError] = useState('')
  const branchRequest = useRef(0)
  const listRequest = useRef(0)
  const targetRequest = useRef(0)
  const formRef = useRef<HTMLFormElement>(null)
  const historyRef = useRef<HTMLElement>(null)

  useEffect(() => {
    refresh()
    loadTargets()
    return () => { listRequest.current++; targetRequest.current++; branchRequest.current++ }
  }, [])

  useEffect(() => {
    if (!formOpen) return
    formRef.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' })
    formRef.current?.querySelector<HTMLInputElement>('input[name="alias"]')?.focus({ preventScroll: true })
  }, [formOpen, editingId])

  useEffect(() => {
    let active = true
    setProfiles([]); setProfilesError(''); setConfirmSqlGrant(false)
    setProfileId(api.getProfileSelections()[form.targetId] || '')
    if (!formOpen || !form.targetId) { setProfilesLoading(false); return }
    setProfilesLoading(true)
    api.apiFetch(`/api/workspace/profiles/${form.targetId}`)
      .then(items => { if (active) setProfiles(items) })
      .catch(e => { if (active) setProfilesError(errorMessage(e, 'Could not load SQL credentials.')) })
      .finally(() => { if (active) setProfilesLoading(false) })
    return () => { active = false }
  }, [formOpen, form.targetId])

  // Keep the selected task's history live; ignore responses after switching tasks.
  useEffect(() => {
    if (!runsTaskId) return
    let active = true
    let timer: ReturnType<typeof setTimeout>
    const id = runsTaskId
    async function poll() {
      try {
        const result = await api.listSchemaPollingRuns(id)
        if (active) { setRuns(result); setRunsError('') }
      } catch (exception) {
        if (active) setRunsError(errorMessage(exception, 'Could not load run history.'))
      } finally {
        if (active) {
          setRunsLoading(false)
          timer = setTimeout(poll, 5000)
        }
      }
    }
    poll()
    return () => { active = false; clearTimeout(timer) }
  }, [runsTaskId, runsRefresh])

  async function refresh() {
    const request = ++listRequest.current
    setLoading(true); setListError('')
    try {
      const result = await api.listSchemaPollingTasks()
      if (request === listRequest.current) {
        setTasks(result)
        setSelectedIds(current => current.filter(id => result.some(task => task.id === id)))
      }
    } catch (exception) {
      if (request === listRequest.current) setListError(errorMessage(exception, 'Could not load Git Sync tasks.'))
    } finally {
      if (request === listRequest.current) setLoading(false)
    }
  }

  async function loadTargets() {
    const request = ++targetRequest.current
    setTargetsLoading(true); setTargetsError('')
    try {
      const result = await api.listTargets()
      if (request === targetRequest.current) setTargets(result)
    } catch (exception) {
      if (request === targetRequest.current) setTargetsError(errorMessage(exception, 'Could not load connections.'))
    } finally {
      if (request === targetRequest.current) setTargetsLoading(false)
    }
  }

  function targetName(id: string) { return targets.find(t => t.id === id)?.name || id }
  function taskName(task: api.SchemaPollingTask) { return task.alias || targetName(task.targetId) }
  function resetBranches() {
    branchRequest.current++; setBranchOptions([]); setManualBranch(false); setDiscoverError(''); setDiscovering(false)
  }
  function openForm(task?: api.SchemaPollingTask, clone = false) {
    setRepositoryCredentialId('')
    setConfirmRepositoryGrant(false)
    setEditingId(clone ? undefined : task?.id)
    setCloningTask(clone ? task : undefined)
    setCredentialSourceTaskId(clone && task ? task.id : '')
    setForm(task ? { targetId: clone ? '' : task.targetId, pollIntervalMinutes: task.pollIntervalMinutes, repositoryUrl: task.repositoryUrl, branch: task.branch, personalAccessToken: '', alias: clone ? '' : task.alias || '', enabled: task.enabled, options: task.options || defaultOptions } : emptyForm)
    resetBranches(); setFormError(''); setDeletingId(undefined); setFormOpen(true)
  }
  function closeForm() {
    setEditingId(undefined); setCloningTask(undefined); setCredentialSourceTaskId(''); setForm(emptyForm); setFormOpen(false); setFormError(''); resetBranches()
  }

  function selectSavedRepository(id: string) {
    setRepositoryCredentialId('')
    setConfirmRepositoryGrant(false)
    const task = tasks.find(t => t.id === id)
    setCredentialSourceTaskId(id)
    setForm(current => ({ ...current, repositoryUrl: task?.repositoryUrl || '', personalAccessToken: '' }))
    resetBranches()
  }

  async function discoverBranches() {
    if (repositoryNeedsGrant && !confirmRepositoryGrant) {
      setDiscoverError('Confirm the repository credential background-use update before discovering branches.'); return
    }
    const request = ++branchRequest.current
    const repositoryUrl = form.repositoryUrl.trim()
    const personalAccessToken = form.personalAccessToken.trim()
    setDiscoverError(''); setDiscovering(true)
    try {
      if (repositoryNeedsGrant) await enableRepositoryBackground()
      const branches = editingId && !personalAccessToken
        ? await api.discoverSchemaPollingBranchesForTask(editingId, repositoryUrl)
        : await api.discoverSchemaPollingBranches(repositoryUrl, personalAccessToken, credentialSourceTaskId || undefined,repositoryCredentialId || undefined)
      if (request !== branchRequest.current) return
      setBranchOptions(branches)
      setManualBranch(false)
      if (!branches.length) setDiscoverError('No branches found. Choose a repository with an existing branch.')
    } catch (exception) {
      if (request === branchRequest.current) setDiscoverError(errorMessage(exception, 'Could not discover branches.'))
    } finally {
      if (request === branchRequest.current) setDiscovering(false)
    }
  }

  async function save(event: FormEvent) {
    event.preventDefault()
    if (saving || removing || runningId || loading || targetsLoading || profilesLoading || discovering) return
    setFormError('')
    if (profilesError) { setFormError(profilesError); return }
    if (cloningTask && (form.targetId === cloningTask.targetId || form.alias.trim() === cloningTask.alias)) {
      setFormError('Choose a different connection and a new alias for the cloned task.'); return
    }
    if (profileId && (!selectedProfile || !compatibleProfile(selectedProfile))) {
      setFormError('Choose an available, authorized SQL credential.'); return
    }
    if (sqlNeedsGrant && !confirmSqlGrant || repositoryNeedsGrant && !confirmRepositoryGrant) {
      setFormError('Confirm the selected credential background-use update before saving.'); return
    }
    try {
      const url = new URL(form.repositoryUrl.trim())
      if (url.protocol !== 'https:' || url.password || /:\/\/[^/?#]*:[^/?#]*@/.test(form.repositoryUrl)) throw new Error()
    } catch {
      setFormError('Enter an HTTPS repository URL without an embedded password.'); return
    }
    if (!/^[A-Za-z0-9][A-Za-z0-9_-]{0,47}$/.test(form.alias.trim())) {
      setFormError('Enter an alias of 1–48 letters, digits, hyphens, or underscores, starting with a letter or digit.'); return
    }
    if (!Number.isInteger(form.pollIntervalMinutes) || form.pollIntervalMinutes < 15) {
      setFormError('The interval must be a whole number of at least 15 minutes.'); return
    }
    const branch = form.branch.trim()
    if (!branch || branch.startsWith('-') || branch.includes('..') || /\s/.test(branch)) {
      setFormError('Enter an existing branch name without spaces, a leading hyphen, or consecutive dots.'); return
    }
    if (!editingId && !canReuseSavedToken && !form.personalAccessToken.trim()) {
      setFormError('Enter a personal access token or choose a saved Git repository.'); return
    }
    if (!scopedTypes.length) { setFormError('Choose at least one schema object type.'); return }
    setSaving(true); setMessage(''); setActionError('')
    // Prevent an older list response from overwriting the saved task.
    listRequest.current++; setLoading(false)
    try {
      if (sqlNeedsGrant && selectedProfile) {
        const updated = await api.apiFetch(`/api/workspace/profiles/${form.targetId}`, { method:'PUT', headers:{'Content-Type':'application/json'}, body:JSON.stringify({ ...selectedProfile, allowBackgroundUse:true }) })
        setProfiles(current => current.map(profile => profile.id === selectedProfile.id ? { ...profile, allowBackgroundUse:true, revision:updated.revision } : profile))
      }
      if (repositoryNeedsGrant) await enableRepositoryBackground()
      const req = { pollIntervalMinutes: form.pollIntervalMinutes, repositoryUrl: form.repositoryUrl.trim(), branch: form.branch.trim(), personalAccessToken: form.personalAccessToken.trim(), enabled: form.enabled, alias: form.alias.trim(), options: { ...form.options, objectTypes: scopedTypes }, profileId:profileId || undefined }
      const task = editingId ? await api.updateSchemaPollingTask(editingId, req) : await api.createSchemaPollingTask({ ...req, targetId: form.targetId, credentialSourceTaskId: credentialSourceTaskId || undefined,repositoryCredentialId:repositoryCredentialId || undefined })
      setTasks(current => editingId ? current.map(t => t.id === task.id ? task : t) : [...current, task])
      setMessage(editingId ? 'Task updated.' : cloningTask ? 'Task cloned. Its first capture will record a new schema baseline.' : 'Task created. Its first capture will record a schema baseline.')
      setFilter(''); closeForm()
    } catch (exception) { setFormError(`${errorMessage(exception, 'Could not save the Git Sync task.')}${sqlNeedsGrant || repositoryNeedsGrant ? ' Any credential updates already saved remain in effect.' : ''}`) }
    finally { setSaving(false) }
  }

  function compatibleProfile(profile:SqlProfile) {
    return !profile.disabled && (!profile.expiresAtUtc || new Date(profile.expiresAtUtc) > new Date())
      && (profile.ownerUserId === session.userId || profile.isService)
      && (profile.purpose === 'ReadOnly' || profile.ownerUserId === session.userId || canDeploy)
  }

  async function enableRepositoryBackground() {
    if (!selectedRepositoryCredential) throw new Error('Choose a repository credential before updating its background grant.')
    setUpdatingRepositoryGrant(true)
    try {
      const updated = await api.apiFetch('/api/workspace/repository-credentials', { method:'PUT', headers:{'Content-Type':'application/json'}, body:JSON.stringify({ ...selectedRepositoryCredential, allowBackgroundUse:true }) })
      setRepositoryCredentials(current => current.map(profile => profile.id === selectedRepositoryCredential.id ? { ...profile, allowBackgroundUse:true, revision:updated.revision } : profile))
    } finally { setUpdatingRepositoryGrant(false) }
  }

  async function remove(task: api.SchemaPollingTask) {
    if (removing) return
    setRemoving(true); setActionError(''); setMessage('')
    listRequest.current++; setLoading(false)
    try {
      await api.deleteSchemaPollingTask(task.id)
      setTasks(current => current.filter(t => t.id !== task.id)); setDeletingId(undefined)
      setSelectedIds(current => current.filter(id => id !== task.id))
      if (runsTaskId === task.id) { setRunsTaskId(undefined); setRuns([]) }
      if (editingId === task.id) closeForm()
      setMessage(`Task “${taskName(task)}” deleted.`)
    } catch (exception) { setActionError(errorMessage(exception, 'Could not delete the task.')) }
    finally { setRemoving(false) }
  }

  function openRuns(id: string, scroll = true) {
    if (id !== runsTaskId) setRuns([])
    setRunsTaskId(id); setRunsError(''); setRunsLoading(true); setRunsRefresh(value => value + 1)
    if (scroll) requestAnimationFrame(() => historyRef.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' }))
  }

  async function runNow(task: api.SchemaPollingTask) {
    if (busy) return
    setRunningId(task.id); setActionError(''); setMessage(''); setRunFailures([])
    try {
      await api.runSchemaPollingTaskNow(task.id)
      setMessage(`Run queued for “${taskName(task)}”. Follow its progress in run history.`)
      openRuns(task.id)
    } catch (exception) { setActionError(errorMessage(exception, 'Could not start a run.')) }
    finally { setRunningId(undefined); setQueueRefresh(value => value + 1) }
  }

  async function runSelected() {
    if (busy || loading || listError || formOpen || !selectedTasks.length) return
    const selection = new Map(selectedTasks.map(task => [task.id, taskName(task)]))
    setRunningSelected(true); setActionError(''); setMessage(''); setRunFailures([])
    try {
      const result = await api.runSchemaPollingTasksNow([...selection.keys()])
      const queued = new Set(result.filter(item => item.runId).map(item => item.taskId))
      setSelectedIds(current => current.filter(id => !queued.has(id)))
      setRunFailures(result.filter(item => !item.runId).map(item => ({ taskId:item.taskId,
        name:selection.get(item.taskId) || item.taskId, error:item.error || 'Could not start a run.' })))
      if (queued.size) setMessage(`${queued.size} ${queued.size === 1 ? 'run' : 'runs'} queued. Follow progress in the job queue.`)
    } catch (exception) { setActionError(errorMessage(exception, 'Could not start the selected runs.')) }
    finally { setRunningSelected(false); setQueueRefresh(value => value + 1) }
  }

  async function saveBulk(settings:api.SchemaPollingBulkSettings) {
    if (busy || loading || listError || formOpen || !selectedTasks.length) return false
    setSaving(true); setActionError(''); setMessage(''); setDeletingId(undefined)
    listRequest.current++
    try {
      const updated = await api.bulkUpdateSchemaPollingTasks(selectedTasks.map(task => task.id), settings)
      const byId = new Map(updated.map(task => [task.id, task]))
      setTasks(current => current.map(task => byId.get(task.id) || task))
      setMessage(`Settings updated for ${updated.length} ${updated.length === 1 ? 'task' : 'tasks'}.`)
      return true
    } catch (exception) {
      setActionError(errorMessage(exception, 'Could not update the selected tasks.'))
      return false
    } finally { setSaving(false) }
  }

  const search = filter.trim().toLowerCase()
  const sortedTasks = [...tasks].sort((a, b) => taskName(a).localeCompare(taskName(b), undefined, { sensitivity:'base', numeric:true }) || a.id.localeCompare(b.id))
  const visibleTasks = sortedTasks.filter(t => [targetName(t.targetId), t.alias, t.repositoryUrl, t.branch].some(value => value?.toLowerCase().includes(search)))
  const selectedTasks = sortedTasks.filter(task => selectedIds.includes(task.id))
  const hiddenSelectedCount = selectedTasks.filter(task => !visibleTasks.some(visible => visible.id === task.id)).length
  const allVisibleSelected = visibleTasks.length > 0 && visibleTasks.every(task => selectedIds.includes(task.id))
  const selectedTask = tasks.find(t => t.id === runsTaskId)
  const busy = saving || removing || !!runningId || runningSelected || updatingRepositoryGrant || changingRun
  const runControls:RunControls | undefined = canManageConnections && canQuery ? {
    busy,
    async onAction(run, action) {
      if (busy) return
      setChangingRun(true); setMessage(''); setActionError(''); setRunFailures([])
      const task = tasks.find(t => t.id === run.taskId)
      const name = task ? taskName(task) : run.taskId
      try {
        if (action === 'cancel') {
          await api.cancelSchemaPollingRun(run.taskId, run.id)
          setMessage(`Run cancelled for “${name}”.`)
        } else {
          const result = await api.retrySchemaPollingRun(run.taskId, run.id)
          setMessage(result.runId === run.id ? `Retry queued for “${name}”.` : `New capture queued for “${name}” using current task settings.`)
        }
      } catch (exception) {
        setActionError(errorMessage(exception, `Could not ${action} this run.`))
      } finally {
        setChangingRun(false)
        setQueueRefresh(value => value + 1)
        setRunsRefresh(value => value + 1)
      }
    },
  } : undefined
  const scheduledCount = tasks.filter(t => t.enabled).length
  const savedRepository = tasks.find(task => task.id === credentialSourceTaskId)
  const canReuseSavedToken = (!!savedRepository && savedRepository.repositoryUrl === form.repositoryUrl.trim()) || repositoryCredentials.some(p=>p.id===repositoryCredentialId && p.repositoryUrl===form.repositoryUrl.trim())
  const selectedProfile = profiles.find(profile => profile.id === profileId)
  const sqlNeedsGrant = !!selectedProfile && !selectedProfile.allowBackgroundUse
  const hasAutomaticSqlProfile = profiles.some(profile => profile.allowBackgroundUse && compatibleProfile(profile))
  const compatibleProfiles = profiles.filter(compatibleProfile)
  const soleProfile = compatibleProfiles.length === 1 ? compatibleProfiles[0] : undefined
  const automaticGrantProfile = cloningTask && !profileId && !profilesLoading && !profilesError && !hasAutomaticSqlProfile
    && soleProfile && (!soleProfile.isService || canManageConnections) ? soleProfile : undefined
  const selectedRepositoryCredential = repositoryCredentials.find(profile => profile.id === repositoryCredentialId)
  const repositoryNeedsGrant = !!selectedRepositoryCredential && !selectedRepositoryCredential.allowBackgroundUse && !form.personalAccessToken.trim()

  return <div className="card schema-polling">
    <div className="git-sync-heading">
      <div><h2>Git Sync</h2><p className="hint">Keep database schema changes in Git with scheduled captures and a history of every run.</p></div>
      <button className="btn" disabled={busy || formOpen} onClick={() => openForm()}>New task</button>
    </div>
    <div className="git-sync-overview">
      <span><strong>{tasks.length}</strong> tasks</span>
      <span><strong>{scheduledCount}</strong> scheduled</span>
      <span><strong>{tasks.length - scheduledCount}</strong> paused</span>
      <span className="hint">First capture records a baseline. Unchanged schemas produce no commit.</span>
    </div>
    {actionError && <p className="error-message" role="alert">{actionError}</p>}
    {message && <p className="git-sync-notice" role="status">{message}</p>}
    {runFailures.length > 0 && <div className="error-message" role="alert">
      <strong>{runFailures.length} {runFailures.length === 1 ? 'task' : 'tasks'} could not start</strong>
      <ul>{runFailures.map(item => <li key={item.taskId}><strong>{item.name}</strong> · {item.error}</li>)}</ul>
    </div>}
    {targetsError && <div className="git-sync-error"><p className="error-message" role="alert">{targetsError}</p><button className="btn nav-button" onClick={loadTargets} disabled={targetsLoading}>Retry connections</button></div>}

    {formOpen && <form ref={formRef} className="schema-polling-form" onSubmit={save} aria-label={editingId ? 'Edit Git Sync task' : cloningTask ? 'Clone Git Sync task' : 'New Git Sync task'}>
      <h3>{editingId ? 'Edit task' : cloningTask ? `Clone task: ${taskName(cloningTask)}` : 'New task'}</h3>
      <p className="hint">Choose a connection, an existing Git branch, and a capture schedule.</p>
      {cloningTask && <p className="hint">Settings and the repository credential are reused. Choose a different connection and alias; run history and pending captures are not copied.</p>}
      <fieldset disabled={busy} className="git-sync-fields">
        <div className="git-sync-form-grid">
          {!editingId && tasks.length > 0 && <>
            <label htmlFor="sync-saved-repository">Saved Git repository</label>
            <div><select id="sync-saved-repository" className="select" value={credentialSourceTaskId} onChange={event => selectSavedRepository(event.target.value)}>
              <option value="">Enter repository and PAT</option>
              {tasks.map(task => <option key={task.id} value={task.id}>{taskName(task)} — {task.repositoryUrl}</option>)}
            </select><p className="hint">Reuse the repository URL and PAT from an existing Git Sync task.</p></div>
          </>}
          {repositoryCredentialsError && <p className="error-message git-sync-full" role="alert">{repositoryCredentialsError}</p>}
          {!editingId && repositoryCredentials.length>0 && <><label htmlFor="sync-credential-profile">Repository credential profile</label><select id="sync-credential-profile" className="select" value={repositoryCredentialId} onChange={e=>{setRepositoryCredentialId(e.target.value);setConfirmRepositoryGrant(false);setCredentialSourceTaskId('');const profile=repositoryCredentials.find(p=>p.id===e.target.value);if(profile)setForm(f=>({...f,repositoryUrl:profile.repositoryUrl,personalAccessToken:''}));resetBranches()}}><option value="">Use token or saved task selection</option>{repositoryCredentials.filter(p=>!p.disabled).map(p=><option key={p.id} value={p.id}>{p.repositoryUrl}{!p.allowBackgroundUse ? ' (background use not enabled)' : ''}</option>)}</select></>}
          {repositoryNeedsGrant && <label className="schema-toggle git-sync-full"><input type="checkbox" checked={confirmRepositoryGrant} onChange={event=>setConfirmRepositoryGrant(event.target.checked)} /> Update the selected repository credential to allow background use for Git Sync (also saved when discovering branches).</label>}
          <label htmlFor="sync-connection">Connection</label>
          <select id="sync-connection" className="select" required value={form.targetId} disabled={!!editingId || targetsLoading} onChange={event => setForm(f => ({ ...f, targetId: event.target.value }))}>
            <option value="">{targetsLoading ? 'Loading connections…' : 'Choose a connection…'}</option>
            {editingId && !targets.some(t => t.id === form.targetId) && <option value={form.targetId}>{targetName(form.targetId)}</option>}
            {targets.map(target => <option key={target.id} value={target.id}>{target.name}{target.engine && target.engine !== 'sqlserver' && ' · ' + engineNames[target.engine]}</option>)}
          </select>
          {!targetsLoading && !targetsError && !targets.length && <p className="hint git-sync-full">Register a connection in Available Connections before creating a task.</p>}
          {form.targetId && <>
            <label htmlFor="sync-sql-profile">SQL credential profile</label>
            <select id="sync-sql-profile" className="select" value={profileId} disabled={profilesLoading} onChange={event=>{setProfileId(event.target.value);setConfirmSqlGrant(false)}}>
              <option value="">{profilesLoading ? 'Loading credentials...' : 'Automatic compatible background profile'}</option>
              {profiles.map(profile=><option key={profile.id} value={profile.id} disabled={!compatibleProfile(profile)}>{profile.name}{!profile.allowBackgroundUse ? ' (background use not enabled)' : ''}{profile.disabled ? ' (disabled)' : ''}</option>)}
            </select>
            {!profilesLoading && !profilesError && !hasAutomaticSqlProfile && <p className="hint git-sync-full" role="status">No authorized SQL credential is available for automatic background use on this connection. {automaticGrantProfile ? 'Check the box below to use the named profile.' : 'Select an available profile to enable background use, or create one in connection settings.'}</p>}
            {profilesError && <p className="error-message git-sync-full" role="alert">{profilesError}</p>}
            {(sqlNeedsGrant || (cloningTask && !selectedProfile)) && <label className="schema-toggle git-sync-full"><input type="checkbox" checked={confirmSqlGrant} disabled={profilesLoading || !(selectedProfile && compatibleProfile(selectedProfile) || automaticGrantProfile)} onChange={event=>{if (event.target.checked && automaticGrantProfile) setProfileId(automaticGrantProfile.id); setConfirmSqlGrant(event.target.checked)}} /> Force update the selected SQL credential to allow background use for Git Sync.{automaticGrantProfile && ` (${automaticGrantProfile.name})`}</label>}
            {cloningTask && !selectedProfile && !profilesLoading && !automaticGrantProfile && <p className="hint git-sync-full">{profiles.length ? 'Select an available SQL credential profile above to enable this option.' : 'No SQL credential profiles are available. In Available Connections, open Credentials and sharing for this connection and create a profile.'}</p>}
            {(sqlNeedsGrant || automaticGrantProfile || repositoryNeedsGrant) && <p className="hint git-sync-full">This updates the saved credential, not just this task. Other background operations may use it. Disabled, expired and unauthorized credentials cannot be forced.</p>}
          </>}
          <label htmlFor="sync-alias">Task alias</label>
          <div><input id="sync-alias" name="alias" className="input" required maxLength={48} pattern="[A-Za-z0-9][A-Za-z0-9_\-]{0,47}" aria-describedby="sync-alias-help" value={form.alias} onChange={event => setForm(f => ({ ...f, alias: event.target.value }))} placeholder="e.g. prod-orders" />
            <p id="sync-alias-help" className="hint">Required for commit messages. Use 1–48 letters, digits, hyphens, or underscores; start with a letter or digit.</p></div>
          <label htmlFor="sync-repository">Repository URL</label>
          <input id="sync-repository" className="input" type="url" required value={form.repositoryUrl} onChange={event => { setForm(f => ({ ...f, repositoryUrl: event.target.value })); resetBranches() }} placeholder="https://dev.azure.com/org/project/_git/repo" />
          <label htmlFor="sync-token">Personal access token</label>
          <div><input id="sync-token" className="input" type="password" autoComplete="new-password" required={!editingId && !canReuseSavedToken} aria-describedby="sync-token-help" value={form.personalAccessToken} onChange={event => { setForm(f => ({ ...f, personalAccessToken: event.target.value })); resetBranches() }} placeholder={editingId || canReuseSavedToken ? 'Leave blank to reuse the saved token' : 'Enter a token with Code (Read & Write) permission'} />
            <p id="sync-token-help" className="hint">{editingId || canReuseSavedToken ? 'Leave blank to reuse the saved token, including for branch discovery. Enter a replacement to use a different PAT.' : 'Use an Azure DevOps token with Code (Read & Write) permission for this repository.'}</p></div>
          <label htmlFor="sync-branch">Branch</label>
          <div><div className="git-sync-branch">
            {branchOptions.length > 0 && !manualBranch
              ? <select id="sync-branch" className="select" required value={form.branch} onChange={event => setForm(f => ({ ...f, branch: event.target.value }))} aria-describedby="sync-branch-help">
                  {!branchOptions.includes(form.branch) && <option value={form.branch}>{form.branch ? `${form.branch} (current branch)` : 'Choose a branch…'}</option>}
                  {branchOptions.map(branch => <option key={branch} value={branch}>{branch}</option>)}
                </select>
              : <input id="sync-branch" className="input" required value={form.branch} onChange={event => setForm(f => ({ ...f, branch: event.target.value }))} placeholder="main" aria-describedby="sync-branch-help" />}
            <button type="button" className="btn nav-button" onClick={discoverBranches} disabled={discovering || !form.repositoryUrl.trim() || (!editingId && !canReuseSavedToken && !form.personalAccessToken.trim())}>{discovering ? 'Discovering…' : 'Discover branches'}</button>
          </div>
            <p id="sync-branch-help" className="hint">{branchOptions.length ? `${branchOptions.length} branches found. Choose a branch from the dropdown or enter one manually.` : 'Enter an existing branch, or supply the repository URL and token to discover branches.'}</p>
            {branchOptions.length > 0 && <button type="button" className="btn nav-button git-sync-branch-mode" onClick={() => setManualBranch(value => !value)}>{manualBranch ? 'Choose discovered branch' : 'Enter branch manually'}</button>}
            {discoverError && <p className="error-message" role="alert">{discoverError}</p>}
          </div>
          <label htmlFor="sync-interval">Capture interval (minutes)</label>
          <div><input id="sync-interval" className="input" type="number" required min={15} step={1} aria-describedby="sync-interval-help" value={form.pollIntervalMinutes || ''} onChange={event => setForm(f => ({ ...f, pollIntervalMinutes: Number(event.target.value) }))} />
            <p id="sync-interval-help" className="hint">At least 15 minutes. Scheduled tasks are checked once per minute.</p></div>
        </div>
        <details className="git-sync-options">
          <summary>SQL export and comparison options</summary>
          <p className="hint">{engine === 'sqlserver' ? 'Saved with this task for scheduled and manual captures. Ignoring COLLATE omits column collations from exported SQL. Other comparison rules suppress commits for ignored-only changes.' : 'Native SQL exports compare exact definitions without SQL Server normalization.'}</p>
          <button type="button" className="btn nav-button" onClick={() => setForm(f => ({ ...f, options: { ...f.options, objectTypes: [...preferences.schemaCompare.includedObjectTypes], comparison: { ...preferences.schemaCompare.options } } }))}>Use Schema Compare settings</button>
          <section className="schema-options" aria-label="Git Sync SQL options">
            <div><h3>Object scope</h3><SchemaPollingObjectTypesFields engine={engine} objectTypes={scopedTypes} onChange={objectTypes => setForm(f => ({ ...f, options:{ ...f.options, objectTypes } }))} /><p className="hint">Excluded object types are removed from this task's Git folder on the next capture.</p></div>
            {engine === 'sqlserver' && <div><h3>Comparison rules</h3><SchemaCompareOptionsFields options={form.options.comparison} setOptions={update => setForm(f => ({ ...f, options: { ...f.options, comparison: update(f.options.comparison) } }))} />
              <label className="schema-toggle"><input type="checkbox" checked={form.options.ignoreDefaultConstraintNames} onChange={event => setForm(f => ({ ...f, options: { ...f.options, ignoreDefaultConstraintNames: event.target.checked } }))} /> Omit DEFAULT constraint names</label>
            </div>}
          </section>
        </details>
        <label className="schema-toggle"><input type="checkbox" checked={form.enabled} onChange={event => setForm(f => ({ ...f, enabled: event.target.checked }))} /> Schedule automatic captures</label>
        {!form.enabled && <p className="hint">The schedule is paused. You can still run a capture manually; pending publications continue to retry.</p>}
        {formError && <p className="error-message" role="alert">{formError}</p>}
        <div className="button-row git-sync-form-actions">
          <button className="btn" type="submit" disabled={saving || discovering || loading || targetsLoading || profilesLoading || !!profilesError || (!editingId && !targets.length)}>{saving ? 'Saving…' : editingId ? 'Save changes' : cloningTask ? 'Clone task' : 'Create task'}</button>
          <button className="btn nav-button" type="button" onClick={closeForm}>Cancel</button>
        </div>
      </fieldset>
    </form>}

    <SchemaPollingQueue refreshKey={queueRefresh} onHistory={openRuns} controls={runControls} />

    <section className="schema-snapshot-list" aria-label="Git Sync tasks">
      <div className="git-sync-toolbar">
        <label>Search tasks<input className="input" value={filter} onChange={event => setFilter(event.target.value)} placeholder="Connection, alias, repository, or branch…" /></label>
        <button className="btn nav-button" disabled={loading || busy || formOpen || !!listError || !visibleTasks.length} onClick={() => setSelectedIds(current => allVisibleSelected ? current.filter(id => !visibleTasks.some(task => task.id === id)) : [...new Set([...current, ...visibleTasks.map(task => task.id)])])}>{allVisibleSelected ? 'Deselect visible tasks' : 'Select visible tasks'}</button>
        <button className="btn nav-button" onClick={refresh} disabled={loading || busy}>{loading ? 'Refreshing…' : 'Refresh tasks'}</button>
      </div>
      <SchemaPollingBulkEditor tasks={selectedTasks} hiddenCount={hiddenSelectedCount} busy={busy} running={runningSelected} unavailable={loading || !!listError || formOpen} defaultOptions={defaultOptions} onClear={() => setSelectedIds([])} onRun={runSelected} onSave={saveBulk} />
      {listError && <p className="error-message" role="alert">{listError}</p>}
      {!tasks.length ? <div className="git-sync-empty">
        <h3>{loading ? 'Loading tasks…' : listError ? 'Tasks unavailable' : 'Start tracking schema changes'}</h3>
        {!loading && !listError && <p className="hint">Create your first task to capture a connection’s schema and publish changes to Git.</p>}
      </div> : !visibleTasks.length ? <p className="hint">No tasks match your search.</p> : <div className="git-sync-tasks">
        {visibleTasks.map(task => <article key={task.id} className={`git-sync-task ${runsTaskId === task.id ? 'selected' : ''}`} aria-label={`Task ${taskName(task)}`}>
          <div className="git-sync-task-title">
            <input className="git-sync-task-select" type="checkbox" aria-label={`Select ${taskName(task)}`} checked={selectedIds.includes(task.id)} disabled={loading || busy || formOpen || !!listError} onChange={event => setSelectedIds(current => event.target.checked ? [...current, task.id] : current.filter(id => id !== task.id))} />
            <div><h3>{taskName(task)}</h3>{task.alias && task.alias !== targetName(task.targetId) && <p className="hint">{targetName(task.targetId)}</p>}</div>
            <span className={`git-sync-badge ${task.enabled ? 'scheduled' : 'paused'}`}>{task.enabled ? 'Scheduled' : 'Paused'}</span>
          </div>
          <dl className="git-sync-task-details">
            <div className="git-sync-full"><dt>Repository</dt><dd className="git-sync-task-repository" title={task.repositoryUrl}>{task.repositoryUrl}</dd></div>
            <div><dt>Branch</dt><dd><code>{task.branch}</code></dd></div>
            <div><dt>Capture interval</dt><dd>Every {task.pollIntervalMinutes} minutes</dd></div>
            <div><dt>Next capture</dt><dd>{task.enabled ? dateTime(task.nextDueAtUtc) : 'Schedule paused'}</dd></div>
            <div><dt>Created by</dt><dd>{task.createdBy}</dd></div>
          </dl>
          <div className="button-row git-sync-task-actions">
            <button className="btn" onClick={() => runNow(task)} disabled={busy}>{runningId === task.id ? 'Queuing…' : 'Run now'}</button>
            <button className={`btn nav-button ${runsTaskId === task.id ? 'active' : ''}`} onClick={() => openRuns(task.id)} aria-pressed={runsTaskId === task.id}>Run history</button>
            <button className="btn nav-button" onClick={() => openForm(task)} disabled={busy}>Edit</button>
            <button className="btn nav-button" onClick={() => openForm(task, true)} disabled={busy || formOpen}>Clone</button>
            <button className="btn nav-button" onClick={() => { setDeletingId(task.id); setActionError(''); setMessage('') }} disabled={busy}>Delete</button>
          </div>
          {deletingId === task.id && <div className="git-sync-delete">
            <p>Delete task “{taskName(task)}”? Its schedule will be removed and its run history will no longer be available here. Published Git commits remain.</p>
            <div className="button-row"><button className="btn btn-danger" disabled={busy} onClick={() => remove(task)}>{removing ? 'Deleting…' : 'Confirm delete'}</button><button className="btn nav-button" disabled={busy} onClick={() => setDeletingId(undefined)}>Cancel delete</button></div>
          </div>}
        </article>)}
      </div>}
    </section>

    {selectedTask && <section ref={historyRef} className="schema-snapshot-list git-sync-history" aria-label={`Run history for ${taskName(selectedTask)}`}>
      <div className="git-sync-heading"><div><h3>Run history — {taskName(selectedTask)}</h3><p className="hint">{targetName(selectedTask.targetId)} · {selectedTask.branch} · Latest 100 runs · Updates every 5 seconds</p></div>
        <div className="button-row"><button className="btn nav-button" onClick={() => openRuns(selectedTask.id, false)} disabled={runsLoading}>Refresh history</button><button className="btn nav-button" onClick={() => setRunsTaskId(undefined)}>Close history</button></div>
      </div>
      {runsError && <p className="error-message" role="alert">{runsError} History will retry automatically.</p>}
      {!runs.length ? <p className="hint">{runsLoading ? 'Loading run history…' : runsError ? 'Run history unavailable.' : 'No runs yet. Choose Run now to capture the first baseline.'}</p> : <div className="schema-polling-table-wrap" role="region" aria-label="Recent runs" tabIndex={0}><table className="table git-sync-runs">
        <thead><tr><th scope="col">Started</th><th scope="col">Status</th><th scope="col">Objects</th><th scope="col">Changes</th><th scope="col">Commit</th><th scope="col">Details</th></tr></thead>
        <tbody>{runs.map(run => <tr key={run.id}>
          <td>{dateTime(run.startedAtUtc)}</td>
          <td><span className={`git-sync-badge ${run.status}`}>{runLabels[run.status] || run.status}</span>{run.baselineRevision && <span className="badge">{run.baselineRevision} baseline revision</span>}{run.outOfBand && <span className="oob-badge" title="No SQL Deploy Apply or Rollback on this connection explains these changes. Someone may have changed the database directly.">Out of band</span>}</td>
          <td>{run.status === 'Capturing' ? '—' : run.objectCount}</td>
          <td>{!['Published', 'NoChange'].includes(run.status) ? <span className="hint">{['Failed', 'Cancelled'].includes(run.status) ? 'Unavailable' : 'Awaiting publication'}</span> : <div className="git-sync-changes"><span>{run.addedCount} added</span><span>{run.changedCount} changed</span><span>{run.removedCount} removed</span></div>}</td>
          <td>{run.commitHash ? <code title={run.commitHash}>{run.commitHash.slice(0, 10)}</code> : <span className="hint">—</span>}</td>
          <td>
            {run.status === 'CaptureRetry' && <p className="git-sync-run-detail">Capture retry: {run.retryAtUtc ? dateTime(run.retryAtUtc):'Queued'} · {run.captureAttemptCount ?? 0} capture attempts</p>}
            {run.status === 'Pending' && <p className="git-sync-run-detail">{run.retryAtUtc ? `Next retry: ${dateTime(run.retryAtUtc)}` : 'Queued for publication'} · {run.attemptCount} attempts</p>}
            {run.finishedAtUtc && <p className="hint git-sync-run-detail">Finished: {dateTime(run.finishedAtUtc)}</p>}
            {run.error && <details className="git-sync-run-error"><summary>{run.status === 'Pending' ? 'Retry reason' : 'Error details'}</summary><p>{run.error}</p></details>}
            {run.status === 'NoChange' && <span className="hint">Schema matches the last published capture.</span>}
            {runControls && <SchemaPollingRunActions run={run} controls={runControls} />}
            {run.baselineRevision && <span className="badge">{run.baselineRevision} baseline revision</span>}{run.outOfBand && <p className="git-sync-run-detail">Changed outside SQL Deploy: no Apply or Rollback on this connection overlaps this poll.</p>}
          </td>
        </tr>)}</tbody>
      </table></div>}
    </section>}
  </div>
}
