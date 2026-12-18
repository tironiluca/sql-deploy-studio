import { useEffect, useId, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import type { DeploymentSummary } from '../api'
import { useWorkspacePermission } from '../workspace'
import DeploymentSteps from './DeploymentSteps'
import '../styles/reconciliation.css'

type Props = { deployment: DeploymentSummary, onReconciled: () => void }

export default function HistoryReconciliation({ deployment, onReconciled }: Props) {
  const canQuery = useWorkspacePermission('Query'), canDeploy = useWorkspacePermission('Deploy'), canApprove = useWorkspacePermission('Approve')
  const [open, setOpen] = useState(false)
  if (!canQuery || !canDeploy || !canApprove) return null
  const recoverable = ['NeedsReconciliation', 'PartiallyApplied', 'RollbackFailed'].includes(deployment.status)

  return <>
    {recoverable && <button className="btn nav-button history-reconcile" aria-haspopup="dialog" onClick={event => { event.stopPropagation(); setOpen(true) }}>Reconcile</button>}
    {open && createPortal(<ReconciliationDialog deployment={deployment} onReconciled={onReconciled} onClose={() => setOpen(false)} />, document.body)}
  </>
}

function ReconciliationDialog({ deployment, onReconciled, onClose }: Props & { onClose: () => void }) {
  const dialog = useRef<HTMLDialogElement>(null)
  const titleId = useId()
  useEffect(() => {
    const element = dialog.current!
    element.showModal()
    return () => element.close()
  }, [])
  function close() { dialog.current?.close(); onClose() }

  return <dialog ref={dialog} className="history-reconciliation-dialog" aria-labelledby={titleId} onCancel={event => { event.preventDefault(); close() }} onClose={onClose} onClick={event => event.stopPropagation()}>
    <header>
      <h3 id={titleId}>Reconcile deployment</h3>
      <button className="btn nav-button" onClick={close} aria-label="Close reconciliation">Close</button>
    </header>
    <p className="hint">{deployment.mode} requested {new Date(deployment.createdAt).toLocaleString()} by {deployment.requestedBy} · {deployment.targetCount} connection{deployment.targetCount === 1 ? '' : 's'}</p>
    <DeploymentSteps deploymentId={deployment.id} status={deployment.status} initiallyOpen onReconciled={onReconciled} />
  </dialog>
}
