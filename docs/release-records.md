# Team review and release records

Open a deployment preview in Approvals or select a run in History, then open Team
review and release record. Add plain-text comments, advisory reviewer decisions,
HTTPS ticket links or release notes. Entries bind the run, immutable release and
plan hashes displayed when submitted. Changed bindings require refreshing the
record. Correct an entry by adding another; saved entries cannot be edited or
deleted through the application.

Comments are available to authorized query users, deployers and approvers who can
see every environment in the run. Ticket links and release notes require Deploy;
decisions require environment Approve permission and the Windows approver policy.
Current workspace and environment grants are checked again on every read/write.
Service tokens cannot post reviews. Offboarding retains historical authorship.
Use plain text and exclude secrets, SQL result data and credentials in ticket URLs.
Links are HTTPS without embedded credentials; they are opened by the reader and
are not fetched or sent to an external ticket service by the application.

Ready, ChangesRequested and Abstain are advisory decisions. They do not approve,
reject, queue or unblock execution and do not replace policy quorums, independent
approval, validation gates or approval expiry. Use the existing Approve/Reject
controls for execution authorization. Later notes and comments do not alter
already frozen SQL or plan content.

Download joined release evidence exports verified release/plan artifacts,
hashes, review records, approval records, execution attempts/step outcomes and
validation evidence in one JSON file. Query access to every target environment
is required because this export contains SQL and reviewed parameter values.
Collections are bounded and identify truncation explicitly. The review UI pages
100 records at a time and can load earlier entries. A legacy run without frozen
artifacts displays unavailable bindings instead of inventing hashes.

API: `GET /api/deployments/{id}/reviews` returns current hashes, `items` and
`nextBefore`; pass `before=<entry-id>` for earlier records. POST to that route
accepts a stable `clientMutationId`, `kind`, `body`, displayed `releaseSha256` and
`planSha256`, plus `decision` or `ticketUrl` for the corresponding kind. Retry
identical submissions with the same mutation ID; different text under that ID
returns 409. The author comes from the authenticated account. Joined export is
`GET /api/deployments/{id}/evidence` and includes `reviewRecords`.

Application append-only checks and audit rows provide traceability, not
independent tamper-proof storage. An administrator with direct metadata database
access can change it. Stronger assurance requires a separately controlled archive.
Local API/browser tests cover scope and environment revocation, role/group checks,
duplicate submission, stale bindings, plain-text rendering, unchanged approval
state and export joins.
