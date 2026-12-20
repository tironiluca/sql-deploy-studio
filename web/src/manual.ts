import type { AppPage } from './components/AppNavigation'

// Plain-language operating guide shown by the Manual button in the header. Keep each topic
// short: what the section is for, the steps in the order you do them, and what is easy to miss.
export type ManualTopic = { summary: string, steps: string[], notes?: string[] }

export type ManualTopicId = AppPage | 'start'

export const startTopic: ManualTopic = {
  summary: 'SQL Deploy applies versioned SQL migrations to many connections using the same database engine in one request, requires approval for changes, and keeps a record of every run.',
  steps: [
    'Choose a workspace in the header. My workspace is private to you. A project workspace is shared with a team and is where Apply and Rollback requests are approved.',
    'Add connections in Available Connections, or bring many at once with Import JSON.',
    'Save your SQL in Migration Scripts. Each script has an Up block and, ideally, a Down block.',
    'Open Deploy, choose the operation, the migrations and the connections, then submit.',
    'Apply and Rollback wait in Approvals until an authorized approver accepts them. Dry runs start immediately.',
    'Follow progress in Deploy and look back at any run in History.',
  ],
  notes: [
    'Project administrators can approve their own requests. Other members need a different authorized approver.',
    'My workspace supports queries, schema tools and dry runs. To Apply or Roll back, share the connections with a project (in Available Connections, tick them and choose Share selected) and work in that project workspace.',
    'Every page has its own manual. Open Manual in the header and it shows the section you are on; the Section list switches to any other one.',
  ],
}

export const manual: Record<AppPage, ManualTopic> = {
  dashboard: {
    summary:'Consolidate stored approvals, recent runs, failed checks, captures, drift, credential lifecycle and maintenance windows in your current or accessible workspaces.',
    steps:['Open Dashboard and optionally select All my workspaces. Refresh when you want current stored status.','Read the tiles first: each shows a count with a symbol, and zero is always All clear. Below them, the run outcome ring, bar and strip summarize recent runs (hover or focus a strip cell for its details), connection health and credential meters show state at a glance, and the maintenance timeline lays windows and freezes on one axis. Expand Run records or Window records for the underlying list.','Use the links to open the corresponding workspace and detailed page.','Expand Operational timings and worker queues for the current workspace’s recorded queue, approval, validation and execution timings, target failure rates and attempt correlations. Unknown historical timestamps and bounded samples are identified.','For a health check, expand Optional connection health probe, explicitly select a connection and authorized profile, then run the probe.'],
    notes:['Loading the dashboard never opens database connections. Health probes are optional.','Authentication and permission failures do not prove an outage. Results become stale after 15 minutes or a credential/target change.','Collections are bounded and preserve workspace, environment and personal credential visibility.','Colour is never the only signal: every state also has a symbol (✓ good, ⚠ needs attention, ✕ failed, … waiting, ▶ in progress, ○ not current) and a text label. The success rate counts only finished runs, not cancelled, rejected or still-open ones.'],
  },
  targets: {
    summary: 'Register, test and manage the database connections of the current workspace. Every other page works from this list.',
    steps: [
      'Enter a Name. Tags (comma separated, for example QA, PROD), Environment, Folder and Description are optional and make connections easier to find and filter.',
      'Paste the connection string, or build it from connection details. Save.',
      'Press Test connection to confirm the saved credentials can connect.',
      'Use the filter box to find a connection by name or tag.',
      'Edit changes the details. Leave the connection string blank to keep the saved one.',
      'Credentials and sharing lets you add or rotate your personal credentials, set up a shared project credential, allow background use, or share a private connection with a project.',
      'In My workspace, tick several connections, choose a project and press Share selected to move them all at once. Any that cannot move stay with you and are listed with the reason.',
      'Choose Duplicate to project on one connection, or tick several and use Duplicate selected to project. Copies get new IDs and keep your originals. Your copied credentials remain personal, with background use off.',
      'Delete asks for confirmation. Past history is kept.',
    ],
    notes: [
      'Connection strings are encrypted and never shown again after saving.',
      'Scheduled deployments and Git Sync run without you, so the credential needs "Allow background deployment and scheduled use" switched on.',
      'Sharing moves a private connection into a project. Your personal credentials stay personal.',
    ],
  },
  query: {
    summary: 'Run SQL queries, procedures, transactions and scripts against one or many connections and compare the results.',
    steps: [
      'In Connections, check where to run and confirm the Run on bar above the editor. Search by name, database, server, profile, or tag; Select shown adds only matching connections. Select one connection and choose Make default to start new Query sessions on it.',
      'Choose Objects → on a connection to open the Objects tab, or pick the Suggestions database there. This feeds autocomplete and the object explorer without changing where the query runs.',
      'Type your SQL. Ctrl+Space shows suggestions, Format SQL (Shift+Alt+F) tidies it, and the object explorer inserts names for you.',
      'Run with the Run button, Ctrl+Enter or F5. If you select some text, only the selection runs.',
      'Each connection gets its own result tab. Batch outcomes appear live with success or failure, SQL line ranges and error locations; open Messages to review them. Click a column heading to sort, filter across the values, drag the column edges to resize.',
      'For a result diff, turn on Compare mode, select at least two connections, and Run comparison. Choose the baseline and compared connection; Key columns pair changed records, and Expand comparison gives the diff more room. With key columns chosen, Export update script writes the DELETE, UPDATE and INSERT statements that make the baseline match the compared connection; copy it, download it, or open it in a new Query tab that runs on the baseline.',
      'Copy selection copies the selected cells. Export CSV and Export INSERT use every filtered row, not only the visible page.',
      'Declare Query parameters with a name and type: use @name for data or {{name}} for one unquoted identifier component, then enter the values for this tab.',
      'Saved query library saves SQL and parameter definitions in the current workspace. Save as Snippet to reuse a fragment with Insert snippet. Save SQL downloads a local SQL file.',
    ],
    notes: [
      'SQL document tabs and running queries stay open when you navigate away and return. Closing a document discards it; reloading, closing the browser page, or switching workspaces clears open documents.',
      'Single guarded SELECT queries use read access and are rolled back. Scripts require deployment permission and write-capable credentials; writes and COMMIT persist changes.',
      'GO separates batches on the same connection. Include COMMIT or ROLLBACK in the same run; unfinished transactions are rolled back when the run ends.',
      'Switch Result 1, Result 2 and so on for multiple result sets. Messages includes PRINT output, errors and affected-row counts.',
      'SELECT results have no row cap. The grid shows 200 rows per page; sorting, filtering and exports use all returned rows.',
      'Compare mode accepts one read-only SELECT with the same parameters on every connection. Row order is ignored and duplicate keys require a more specific key.',
      'Query history is off by default. If you opt in it is personal to you and never stores result rows or entered parameter values. Saved assets also exclude values; keep secrets out of SQL text.',
    ],
  },
  fleet: {
    summary: 'See applied migrations, compare schema, manage declared drift policies and verify that migrations can be undone on a scratch database.',
    steps: [
      'Migration status shows each connection against each migration: Applied, Pending or Drifted (the script was edited after it was applied). Orphaned scripts (applied, but the file is gone) are hidden by default; enable "Show orphaned scripts" to inspect their retained history. "Deploy N pending migrations…" replaces the Deploy script selection with those migrations.',
      'Schema drift compares every connection with a stored snapshot you pick as the baseline and lists missing, extra and different objects. Capture the baseline first in Schema Snapshots.',
      'Dependencies and impact captures a bounded static reference graph around exact Type|Schema|Name keys. Choose direction and depth, optionally sample database blocking, and retain a private report with approximate size and migration-duration evidence. Missing references and incomplete coverage remain explicit.',
        'Drift policies retain explicit environment baselines and scope. Check selected targets, record exact expiring acknowledgements/exceptions, or draft and freeze a reviewed remediation release with the observed schema expectations.',
      'Verify migration applies a migration and then its Down script on a scratch connection and checks that the schema came back exactly as it was.',
    ],
    notes: [
      'Status and drift reports only read. "Clear orphaned history…" on a connection previews its missing-file history records; select entries and confirm to delete them. This requires Query and Deploy permission. Application tables and deployment logs are retained, but restored scripts can run again.',
      'Verify really runs the scripts. It only accepts connections tagged SCRATCH, SANDBOX or VERIFY, so never tag a real database that way.',
      'Do not edit a migration that has already been applied. Add a new migration instead, or the next Apply on that connection stops with a drift error.',
    ],
  },
  deploy: {
    summary: 'A guided wizard that requests a deployment. Pick the operation, migrations and connections, then review and submit. Release and Checks steps appear only when needed.',
    steps: [
      'Operation. Apply migrations and Roll back migrations change databases and need approval. Check SQL compilation and Test in a transaction are dry runs that change nothing.',
      'Migrations. Tick the scripts to run; they run by topic, version group and numeric step, then migration ID. Already applied scripts are skipped. You can also copy scripts from My workspace. For a rollback, enter the migration ID to keep; applied IDs above it run their Down scripts in reverse application order. The checks are advisory.',
      'To adapt an existing SQL script, expand Upload or paste a SQL migration in the Migrations step. Choose Upload file and pick a .sql file, or choose Paste SQL and enter its file name and SQL script.',
      'Press Adapt for deployment. The result opens in the SQL script field, with the changes and warnings below. Review the SQL and transaction mode, resolve any "still cannot be deployed" message, then choose Save migration. The saved script is selected automatically.',
      'For an immutable release, choose Immutable release in Migrations, then continue to Release. Select a saved release or pinned Git import and enter its parameters. Its frozen SQL and selected versions are used instead of current drafts.',
      'Checks appears when selected migrations have warnings or high risk findings. Review the findings and continue; they are advisory. Immutable releases show the findings saved in the artifact.',
      'Connections. Search by name or tag, then tick connections. Select all, Select filtered and Clear speed this up.',
      'Review deployment (beside the setup on wider screens, below it on smaller screens). In the final step, Apply and Rollback may set Start at, in your local time, to run after approval at a chosen moment. Leave it empty to run as soon as it is approved.',
      'Press Request approval (Apply, Rollback) or Start dry run. Progress and logs appear under Deployment activity, where you can pause, resume or cancel while it runs.',
    ],
    notes: [
      'Adapt for deployment comments out a leading USE so the script runs in each selected connection’s database. It removes a simple outer BEGIN TRAN/COMMIT pair for Atomic mode; more complex transaction handling keeps its SQL and gets an External declaration.',
      'Test an adapted Atomic script with Test in a transaction before requesting Apply. External scripts cannot use that test; use Check SQL compilation and prove execution on a disposable database. External SQL and its history row cannot commit together, and a failed run needs reconciliation.',
      'Adaptation only happens when you press the button; saving or starting a deployment does not adapt SQL automatically. It checks the transaction rules, without proving SQL correctness or adding a Down script.',
      'Apply and Rollback cannot be requested from My workspace. Switch to a project workspace, or share the connections with a project first.',
      'If an Apply succeeds on some connections and fails on others, the ones that succeeded are rolled back automatically so the group stays consistent.',
      'A scheduled request never runs more than 30 minutes late. If approval comes after that, or the service was down, it is refused or cancelled.',
      'A run that was interrupted or only partly applied waits for someone to reconcile it from History.',
    ],
  },
  migrations: {
    summary: 'The library of saved SQL migration scripts for this workspace. Create, review, edit and delete them here, then send them to Deploy.',
    steps: [
      'Press New migration to open the popup and enter a file name such as 0003_add_orders.sql. The text before the first underscore is the version.',
      'Write the script with a "-- +migrate Up" block and, below it, a "-- +migrate Down" block that undoes it. Or pick a file with Import SQL file.',
      'If the script has its own transactions or a USE statement, press Adapt for deployment in the New migration or Edit migration popup. Review the rewritten SQL, Atomic or External mode, changes and warnings. Resolve any "still cannot be deployed" message before deploying.',
      'Set Topic, Version group and a numeric Step to group and order scripts. Choose Create migration for a new script or Save changes for an existing one. Adaptation only changes the draft until you save. Metadata can be edited without changing the stable migration ID or SQL hash.',
      'Tick scripts to change metadata in bulk. Check the fields to update, optionally assign consecutive steps, then Save selected metadata. Hidden selections are included; the limit is 100 scripts.',
      'In a project, Choose from My workspace opens your own personal scripts. Preview and copy a selection to the project; Deploy selects the copies automatically.',
      'The table shows each script, whether it has a Down script, and when it changed. Use the filter to find one by file name or version.',
      'View opens a script read-only. Edit opens the popup to change it; Cancel edit or Escape asks before discarding unsaved changes. Delete removes it after you confirm.',
      'In the read-only view, Open in Deploy sends the script to the Deploy wizard with it already ticked.',
    ],
    notes: [
      'Apply orders by topic, version group, numeric step, then stable migration ID. Text fields use alphabetical ordering; keep IDs the same width (0009, 0010).',
      'A script with neither marker is treated as an Up script only, so it cannot be rolled back.',
      'Test an adapted Atomic script with Test in a transaction from Deploy. External scripts cannot use that test; check compilation and test actual execution on a disposable database. Adaptation does not add a Down script or prove SQL correctness.',
      'Once a migration has been applied, leave it alone. Existing file names and versions cannot be changed, and editing the Up script causes drift.',
      'Deleting a script does not undo anything in a database. Connections that applied it show that version as Orphaned in Fleet.',
    ],
  },
  approvals: {
    summary: 'Decide on pending Apply and Rollback requests. Nothing changes a database until an authorized approver accepts it here.',
    steps: [
      'Press Preview on a request to see the connections, the exact SQL and the advisory checks before you decide.',
      'Press Approve & run, or Approve & schedule when the request has a start time, to accept it. Press Reject to decline it.',
      'Requests that were approved with a start time are listed under Approved and scheduled. Cancel one there before it starts if plans change.',
      'Requests you made yourself show "(your request)". Use Withdraw to take one back.',
    ],
    notes: [
      'Project administrators can approve their own requests. Other members need a different authorized approver and can use Withdraw to cancel their requests.',
      'Only members of the configured approver group can approve. If your account is not in it, the page says so.',
      'After approval the run continues in History.',
    ],
  },
  pipelines: {
    summary: 'A staged rollout, for example Dev, then QA, then Prod. The same migrations run through ordered stages, and each stage only starts when the previous one has succeeded.',
    steps: [
      'Give the pipeline an optional label and choose the operation. For Rollback, enter the version to keep.',
      'Tick the migrations to run (not needed for a rollback).',
      'Name the first stage and tick its connections. Press Add stage for each further stage.',
      'Press Create pipeline. The first stage starts like a normal deployment.',
      'Select a pipeline in the list to see the status of each stage.',
    ],
    notes: [
      'Later stages stay Blocked. If a stage fails or is rejected, the remaining stages are cancelled.',
      'Apply and Rollback stages need approval like any other request, and cannot be created from My workspace.',
    ],
  },
  history: {
    summary: 'The permanent record of every deployment: who asked, who approved, what ran on each connection, the logs and the SQL.',
    steps: [
      'Pick a deployment from the list. The Connections tab shows outcome counts, per-connection results, and a filter for connections needing attention.',
      'Open Logs to filter by connection, level, or message. Follow latest keeps new entries in view; scrolling back pauses following. Each connection also has a View logs shortcut.',
      'Open Review & evidence to inspect the frozen release, deployment plan, validation results, team review, and captured SQL.',
      'Use Review recovery or the Recovery tab to inspect migration steps and execution attempts. Switching tabs preserves review notes.',
      'Use the controls in the detail panel to cancel, pause or resume a run that is still active.',
    ],
    notes: [
      'Dry runs never commit changes, even though they appear here.',
      'A deployment marked Partially applied or Needs reconciliation needs a person to check the databases and resolve it.',
      'Approving and rejecting happens in Approvals. History is the audit record.',
    ],
  },
  referenceData: {
    summary: 'Select reference tables from one source, compare by database primary keys and generate inserts and updates in foreign-key order.',
    steps: ['Choose source and destination, then select up to 20 source tables. Matching primary keys are read from both databases; identity keys are preserved.', 'Compare, inspect each table’s row differences and select inserts and updates. Destination-only rows are retained. The preview lists execution order.', 'Generate and review the migration. Open update script in Query selects the destination connection and opens only the edited forward SQL in an atomic transaction. Run it explicitly in Query, or save the migration and open Deploy.'],
    notes: ['Use Manual single-table comparison to specify custom keys, ignore columns or explicitly select deletes. Exclude secrets before capturing data.', 'NULL and empty text are distinct. Keys must be unique under the chosen ordinal string rules. Cycles and self-referencing foreign keys require a dedicated migration.', 'Changed data, primary keys, relationships or profile bindings require a new preview. Generated SQL checks the destination under a table write lock.'],
  },
  schemaCompare: {
    summary: 'Compare two schemas, see each difference as a line diff, and build an update script that makes the destination match the source. The page never runs the script.',
    steps: [
      'Choose a Source and a Destination. Each can be a live connection or a stored snapshot, but they must differ.',
      'Set the Object scope and Comparison rules to say what counts as a difference.',
      'Options → Presets saves named rules and object types to your account. Apply a preset and compare again to refresh results.',
      'Press Compare schemas, then select an object to read its diff.',
      'Tick the changes to include and build the update script. Copy it.',
      'Save the script in Migration Scripts and send it through Deploy so it is approved and recorded.',
    ],
    notes: [
      'Destination-only objects are left out unless you explicitly enable drops.',
      'The comparison, your selection, filters and open panels stay in place when you open another page and come back. Switching workspaces or reloading the browser page clears them.',
      'If a table differs only by auto-generated constraint names, add it to Ignored constraint names, or use the rename scripts to give both sides the same names.',
      'The update script drops foreign keys that point at a table it drops, and lists above the script anything that would still stop a DROP (for example a view bound to the table) or be left broken.',
      'Options → Script options: Block the update if data loss might occur makes the script stop, before anything changes, when a table it drops holds rows. Options → Comparison rules → Match source column order counts column order as a difference and rebuilds the table through a temporary copy.',
      'Export saves a JSON file with both schemas, the comparison, the script and its problems, to diagnose a compare away from the databases. It holds object definitions but no connection strings and no table data.',
    ],
  },
  schemaSnapshots: {
    summary: 'Capture a connection\'s schema as a stored, versioned dump. Use it as a baseline for drift checks, as a side of a Schema Compare, or as the source for provisioning a new database.',
    steps: [
      'Choose the Connection and an Environment label. Add a Description if it helps.',
      'Press Capture snapshot.',
      'Snapshots appear under Stored snapshots with who captured them and when.',
      'Compare… opens the snapshot in Schema Compare. Delete removes it.',
    ],
    notes: [
      'Fleet uses a snapshot as the standard for drift: capture one from a connection you trust.',
      'Only schema is captured, never row data.',
    ],
  },
  schemaPolling: {
    summary: 'Git Sync keeps your database schema in a Git repository. A task captures a connection\'s schema on a schedule and commits whatever changed.',
    steps: [
      'Press New task. Give it an alias and pick the Connection.',
      'Enter the Repository URL and the Branch to publish to. The branch must already exist.',
      'Provide access with a Personal access token, a Repository credential profile, or by reusing a Saved Git repository from another task.',
      'Set the Capture interval (at least 15 minutes) and the object scope and comparison rules.',
      'Press Create task, then Run now to record the first baseline.',
      'To sync several connections, select their tasks and press Run selected now.',
      'Follow active captures, publication and retries in the Job queue. Select a task there to open its run history.',
      'Choose Cancel run to discard a run before the Git push starts. The schedule stays unchanged.',
      'Choose Retry now to skip a retry delay. Retrying a failed or cancelled run starts a new capture with current task settings.',
    ],
    notes: [
      'The first capture is the baseline. A schema that has not changed produces no commit.',
      'The connection credential and the Git credential both need their background-use grant switched on, or the scheduled run cannot start.',
      'A paused task still lets you capture manually.',
    ],
  },
  databaseClone: {
    summary: 'Queue a durable sandbox copy into an isolated disposable database, with explicit table subsets, typed row filters, column masks, expiry and cleanup.',
    steps: [
      'Choose the Source and the Empty destination. They must be two different connections.',
      'Press Preview changes to see the objects that will be created and the tables with their row counts.',
      'Tick Copy data for each table whose rows should be copied. Leave all unticked for a schema-only clone.',
      'Add row filters and compatible column masks, set expiry and review sensitive columns and relationships.',
      'Confirm destination isolation and disposability, then press Queue sandbox clone job. Monitor or cancel it under Sandbox jobs.',
    ],
    notes: [
      'The destination must be an empty database. The button stays disabled when it already contains objects.',
      'Register the destination as a connection first in Available Connections.',
        'The destination remains quarantined until masks and constraints pass. Interrupted work requires inspection and cleanup.',
        'Expiry queues cleanup of the marked disposable database. Cleanup may delete it and disconnect sessions; failed cleanup keeps it quarantined.',
        'Synonyms, external/dynamic references and unsupported schema definitions fail closed. Coordinate relationship subsets and source locking.',
    ],
  },
  import: {
    summary: 'Register many connections at once from a JSON block of connection strings.',
    steps: [
      'Paste either an object with a ConnectionStrings property, or a flat object of connection name to connection string.',
      'Press Import.',
      'The result shows how many connections were Created and how many were Updated.',
    ],
    notes: [
      'A name that already exists is updated instead of duplicated.',
      'Imported connections have background use switched off. Turn it on in Available Connections, under Credentials and sharing, before scheduling or Git Sync.',
      'Treat the JSON as a secret. It contains passwords.',
    ],
  },
  mcp: {
    summary: 'SQL Deploy hosts an MCP service so an MCP-capable internal tool can browse registered database schemas and request read-only data.',
    steps: [
      'Copy the Server endpoint URL.',
      'Add it to your MCP client as a streamable HTTP / JSON-RPC server.',
      'Review Available tools to see what the client can call.',
      'The client signs in with the same Windows account and access group as SQL Deploy.',
    ],
    notes: [
      'Access is read-only.',
      'To explore a database dump, restore it into an isolated SQL Server database and register it under Available Connections first.',
    ],
  },
  settings: {
    summary: 'Personal preferences and workspace administration. Preferences are saved to your account and follow you between browsers.',
    steps: [
      'General sets the page SQL Deploy opens on and the workspace you start in.',
      'Appearance sets the color theme and the Query font size.',
      'SQL editor sets how new Query sessions start (default connection for each workspace, word wrap, SQL history), plus syntax highlighting and formatting, with a live preview of how SQL will look.',
      'Projects and sharing creates projects, manages project members and their roles, and lists legacy resources.',
      'Repository credentials stores reusable Git credentials for Git Sync, each limited to one repository URL.',
      'Backup and retention lets platform administrators create, download and rehearse recovery of encrypted application backups, lets you set separate retention periods and apply a previewed cleanup batch, and records external SQL Server backup receipts. A rehearsal does not restore SQL Server; offline restore is a host command.',
      'Notifications manages your subscriptions and inbox in this workspace, including durable delivery attempts, mark read and failed-delivery retry. Choose Inbox, email, or an allowed HTTPS webhook. Legacy server channel status is shown separately.',
    ],
    notes: [
      'A colleague must sign in to SQL Deploy once before you can add them to a project.',
      'Roles: Viewer reads, QueryUser can also query, Deployer can also change migrations and submit deployments, Approver reviews other people\'s requests, Administrator can do all of it.',
      'Keep at least one administrator in every project.',
    ],
  },
}
