# Decisions for conditional platform work

The roadmap lists five areas to build only when there is a concrete need. This page
records what is known, the options and the decision for each. The maintainer
accepted all five decisions on 22 December 2026. None of them changes how the
product behaves today. A deferred area is reopened when the condition in the last
column is met.

| Area | Decision | Reopen when |
|---|---|---|
| [Workers, metadata store, hosting](#workers-metadata-store-and-hosting) | Defer | Tuned settings on one host miss a measured target |
| [External secret providers](#external-secret-providers) | Defer | An installation must not keep credentials in the metadata store |
| [More sign-in providers](#more-sign-in-providers) | Defer | Named users cannot use Windows or OpenID Connect |
| [Server-level SQL Server objects](#server-level-sql-server-objects) | Defer; consider a read-only SQL Agent comparison first | Someone names a server object whose drift caused a problem |
| [AI explanations and drafts](#ai-explanations-and-drafts) | Defer | Reviewers report that existing diffs are too hard to judge |

No issue or document in the repository names an installation, user or incident
behind any of the five. That is the main reason for deferring them.

## Workers, metadata store and hosting

Issue: [#36](https://github.com/tironiluca/sql-deploy-studio/issues/36)

**Evidence.** Forty databases on one SQL Server finished in 7.6 seconds with
the default two workers and two slots per server, and in 4.2 seconds with eight of
each, in one process ([measurements](qualification/sql-server-2022.md#fleet-load)). A
retention batch over 5,000 runs held up other writers for at most half a second.
These are small synthetic loads on a 4-CPU container, not a real fleet.

| Option | Gain | Cost |
|---|---|---|
| Tune one process | Nearly half the time in the test above | More load on each SQL Server |
| [Several processes on one host](deployment.md#running-more-than-one-api-process) | Overlap during restarts | SQLite still has one writer; needs testing under IIS |
| Another metadata store | Several hosts, more writers | New migrations, backup, restore, retention and claim code; an upgrade path for existing stores |
| Multi-tenant hosting | Shared operation | A separate isolation design for keys, credentials, files, logs and backups |

**Decision.** Tune first, using queue wait from the
[operations report](operations.md). Do not add a store or topology now.

**Before building.** Record the missed target and the tuned settings. For another
store, repeat the claim, crash recovery, backup and restore tests on it, and prove
that the database write lock and receipts still prevent a second execution.

## External secret providers

Issue: [#37](https://github.com/tironiluca/sql-deploy-studio/issues/37)

**Evidence.** Credentials are encrypted with AES-256-GCM under one key from an
environment variable, and belong to profiles with explicit permissions and
background grants ([security.md](security.md#connection-string-encryption)). A
provider can already supply that key to the process without any product change.
SQL Server connections can avoid stored passwords through Windows authentication.

| Option | Main risk |
|---|---|
| Provider supplies only the encryption key | One key still opens every credential |
| Provider holds each credential | An outage stops deployments; the provider identity can read everything it is granted |
| Provider issues short-lived credentials | One can expire during a migration and leave an unknown outcome |

**Threats a design must answer.** A user pointing a profile at a secret they may
not read; a reference that reveals names or paths; secret values in logs, errors,
backups or evidence; a cached value that still works after revocation.

**Decision.** Defer. Document key injection for a specific host when someone
needs it.

**Before building.** Tests must show that a profile resolves only secrets allowed
for its workspace, unattended use still needs its grant, a revoked secret stops
working within the stated cache time, an unreachable provider stops work before any
SQL runs, and no output contains the value.

## More sign-in providers

Issue: [#38](https://github.com/tironiluca/sql-deploy-studio/issues/38)

**Evidence.** The product supports Windows authentication, OpenID Connect
([android.md](android.md)) and a private local session. OpenID Connect already
covers identity services that implement it. Windows and AD behavior still has to be
qualified on the intended host
([#13](https://github.com/tironiluca/sql-deploy-studio/issues/13)).

| Option | Main risk |
|---|---|
| Another OpenID Connect issuer in place of the current one | Existing accounts belong to the old issuer and subject, so they need a reviewed mapping |
| Several issuers at once | Two issuers can describe one person, or reuse a subject |
| SAML or local passwords | A second security-critical sign-in path to maintain |

**Threats a design must answer.** Linking accounts by email address, which can hand
one person's access to another; group membership that is stale after removal; a
session that outlives a revoked account.

**Decision.** Defer, and finish the Windows qualification first.

**Before building.** Tests must show that identities stay separate per issuer,
environment grants are unchanged after the migration, a removed user loses REST,
live-log and background access, and Windows and OpenID Connect behave as before.

## Server-level SQL Server objects

Issue: [#39](https://github.com/tironiluca/sql-deploy-studio/issues/39)

**Evidence.** The schema reader works inside one database. It does not see
permissions, roles and some table options
([exporter decision](schema-polling.md#exporter-decision)). Those belong to a
database and are a smaller step than server objects.

| Area | Extra access to read | Comparison | Deployment |
|---|---|---|---|
| Database roles and permissions | `VIEW DEFINITION` in the database | Possible: stable names, but SIDs differ between servers | No generated `GRANT`, `DENY` or `REVOKE` |
| SQL Agent jobs | Reader role in `msdb` | Possible: ignore job IDs, owners and dates. Step text can contain secrets | No |
| Logins, linked servers, credentials | Server-level view permissions | Names and settings only; never password hashes or stored secrets | No |
| Server configuration | Server-level view permissions | Possible, but many differences are intended | No |
| Columnstore, partitioning, compression, extended properties | None | Best added to the existing reader, one kind at a time | Through reviewed scripts |

**Decision.** Defer all five. If a need appears, start with read-only
comparison and a separate, explicitly granted profile. Never generate SQL that
changes server objects or permissions.

**Before building.** Tests must show that a login without the extra access gets an
explicit "not visible" result instead of an empty one, secrets in job steps and
linked servers are removed before storage, and no deployment path accepts the result.

## AI explanations and drafts

Issue: [#40](https://github.com/tironiluca/sql-deploy-studio/issues/40)

**Evidence.** Impact reports, static checks, schema comparison and generated Up/Down
scripts already explain a change with fixed rules that give the same answer every
time. No model was called and no prototype was built for this assessment.

| Option | Main risk |
|---|---|
| Hosted model | Schema names, SQL and literals leave the installation |
| Model on the installation's own hardware | Hardware and upkeep; quality has to be measured per model |
| No model, better fixed explanations | Less flexible wording |

**Threats a design must answer.** Private SQL sent without consent; comments in a
script that instruct the model; a confident explanation that hides a destructive
statement; a reviewer who approves the summary instead of the SQL.

**Decision.** Defer. Improve a fixed explanation first when reviewers name a
diff they could not judge.

**Before building.** Use synthetic SQL only. The feature must be off by default,
show exactly what would be sent, and label its output as advice. A draft must be an
ordinary migration file that goes through the same checks, release and approval,
and the feature must have no way to approve or run anything. Measure how often it
misses destructive or locking statements in a fixed set of examples, and agree on
the acceptable rate before starting.
