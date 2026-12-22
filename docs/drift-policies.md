# Drift policies and reviewed remediation

In Fleet → Drift policies, declare an environment, explicit target IDs, a retained
baseline snapshot, supported object types and optional `Type|Schema|Name` keys.
Set comparison rules explicitly. Policy revisions hash the complete definition,
baseline content hash, name, environment and enabled state. ManageMembers and
Query capabilities plus environment management are required to change a policy.
Baseline and observation references prevent deleting/transferring snapshots that
still provide evidence; disable/update policies before removing their targets.

Select up to 20 policy targets and request a check using your selected authorized
Query profiles. This is a manual read of current catalog metadata, separate from
scheduled Git Sync. It does not change target SQL. Database VIEW DEFINITION is
required; unavailable definitions, failed capture and excessive scope cannot be
reported as Clean. Scope is bounded to 2000 objects and 10 MB per target. Stored
captures are encrypted and immutable; API views return findings and metadata,
not the captured DDL or native SQL errors.

The declared catalog scope is explicit partial coverage. Dynamic SQL, external
dependencies, server-level objects, data and unsupported SQL Server features are
not proven covered. The tool's own history, journal, backfill
and sandbox tables are excluded. Spacing left in a module header by `CREATE OR ALTER`
is not drift. Global mutable constraint
name overrides do not silently change a policy's comparison. Choose a new policy
revision when changing its baseline, target set or ignore rules.

## Acknowledgements and exceptions

Enter a reason and an expiry within 30 days, then acknowledge an exact finding.
Acknowledgement records awareness and does not waive drift. ManageMembers is
required to except a finding. Exceptions bind the policy revision, target ID and
revision, physical database identity, object key, comparison status and both
definition hashes. They do not hide changes to another object/database or later
SQL changes. Expired, revoked, disabled-policy and old-policy exceptions have no
current effect. Normal environment execution policies are never waived.

Decision history is append-only. Administrators can revoke exceptions; users can
revoke their own acknowledgements. Revocation appends another record. Historical
observations retain original hashes, and the view identifies whether the policy
revision is current. Native SQL errors and result data do not belong in reasons.

On SQL Server, changes to columnstore indexes, index compression, partitioning,
disabled triggers, extended properties, permissions, roles and lock escalation are
not observed and never count as drift
([comparison with SqlPackage](schema-polling.md#exporter-decision)).

## Remediation releases

Select observed findings and explicitly allow any requested object drops. Draft
reviewed drift remediation rechecks live schema and physical database identity
before using the existing Schema Compare Up/Down generator. Review all comments,
destructive changes and recovery limitations; Down restores structure, not lost
rows. Save the reviewed migration, then Freeze reviewed remediation release.

Freezing rechecks the observation, current policy, baseline hash, target revision,
live schema and saved file revision. The immutable release records observation
provenance, selected schema keys and the exact observed schema hashes/absence.
Choose that existing immutable release in Deploy. Planning rejects a changed
schema instead of adopting a newer state silently; execution rechecks the plan's
schema expectations again. Changed inputs require another observation and newly
reviewed release. Normal target/profile binding, policy quorums, approval and
validation remain mandatory. There is no automatic remediation execution.

Release `expectedSchema` declarations apply to Up planning, including dry runs.
Rollback plans capture their current schema separately. Optional absent
expectations preserve existing release/request serialization and CI retry hashes.

## API and evidence

* `GET/POST /api/drift-policies` and `PUT /{id}` list/save revisioned definitions.
* `POST /{id}/checks` requires the policy `revision`, explicit `targetIds` and
  optional `profileSelections`; `GET /{id}/observations` returns bounded evidence.
* `POST /observations/{id}/decisions` accepts a stable decision `id`, `objectKey`,
  exact finding `fingerprint`, `kind` (Acknowledge/Exception), reason and expiry.
* `POST /decisions/{id}/revoke` appends a revocation with a new ID and reason.
* `POST /observations/{id}/migration` accepts the observation fingerprint,
  selected object keys, explicit `includeDrops` and optional Query profile ID.
* `POST /observations/{id}/release` combines that `review` with saved migration
  `file` and `revision`, returning the immutable release ID/hash.

All reads and writes recheck workspace, observed environment and baseline
visibility. Service tokens cannot manage drift policies or decisions. Local
API/browser tests cover exact/expiring exceptions, binding changes, stale
generation/freezing, immutable evidence, preserved baseline references and schema
expectations that reject changed state before planning. Drift, exceptions and a
reviewed remediation were also [tested on SQL Server 2022](qualification/sql-server-2022.md).
