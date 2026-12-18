import type { Workspace } from '../workspace'

interface Props {
  id: string
  workspaceName: string
  operation: string
  // Project workspaces where this person may deploy.
  projects: Workspace[]
  onSwitchWorkspace: (workspaceId: string) => void
  onUseDryRun: () => void
  onOpenConnections?: () => void
}

// Explains why Apply and Rollback cannot be requested from a private workspace, and offers the
// ways out. They need a second person to approve them, and nobody else can see a private workspace.
export default function PrivateWorkspaceNotice({ id, workspaceName, operation, projects, onSwitchWorkspace, onUseDryRun, onOpenConnections }: Props) {
  return <div className="deploy-notice is-blocked" id={id}>
    <strong>You can't submit this from {workspaceName}</strong>
    <p>“{operation}” has to be approved by someone other than you, and nobody else can see a private workspace. Nothing has been sent. Choose one of these to continue:</p>
    <ul className="deploy-blocked-options">
      <li>
        <strong>Work in a project workspace.</strong>
        {projects.length
          ? <><span className="hint"> Your current selections are cleared when you switch.</span>
            <div className="deploy-blocked-actions">{projects.map(project => <button key={project.id} type="button" className="btn nav-button" onClick={() => onSwitchWorkspace(project.id)}>Switch to {project.name}</button>)}</div></>
          : <span className="hint"> You are not a member of a project that can deploy. Ask a project administrator to add you, or create a project in Settings.</span>}
      </li>
      <li>
        <strong>Share these connections with a project.</strong>
        <span className="hint"> In Available Connections, tick the connections, choose a project and press Share selected.</span>
        {onOpenConnections && <div className="deploy-blocked-actions"><button type="button" className="btn nav-button" onClick={onOpenConnections}>Open Available Connections</button></div>}
      </li>
      <li>
        <strong>Run a dry run instead.</strong>
        <span className="hint"> Checking compilation or testing in a transaction changes nothing and needs no approval.</span>
        <div className="deploy-blocked-actions"><button type="button" className="btn nav-button" onClick={onUseDryRun}>Switch to a dry run</button></div>
      </li>
    </ul>
  </div>
}
