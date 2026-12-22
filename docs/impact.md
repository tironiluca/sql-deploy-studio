# Dependencies and impact

Fleet → Dependencies and impact reads a selected target/profile only on request.
Query permission and the target environment grant are required. Enter exact catalog
keys such as `Table|dbo|Orders`, one per line (1–100), select Depends on, Used by,
or Both, and depth 0–3. Used by identifies potential consumers of a changed object.
The bounded graph retains at most 500 nodes and 2,000 edges and flags truncation
and missing roots. Names are rendered as text.

The SQL Server reader requires database VIEW DEFINITION and SELECT on
`sys.sql_expression_dependencies`, which only `db_owner` has by default
(`GRANT SELECT ON sys.sql_expression_dependencies TO [reader]`). Without either,
no report is created. It reads static expression
dependencies, foreign keys and synonym base names. Unresolved references and external
names remain labelled; external databases are never queried. Dynamic SQL, encrypted
modules, server objects, caller-dependent resolution and other uncaptured features
are not proven covered. A missing edge never establishes that a change is safe.
Catalogs exceeding 5,000 objects or reference limits are explicitly partial.

PostgreSQL and MySQL captures use visible catalog tables, views and routines;
static edges are restricted to foreign keys and view references. Native routine
body dependencies, custom types, and unobservable metadata are outside coverage.
MySQL reads the selected database only, including its table size and optional
Performance Schema lock-wait information. PostgreSQL uses relation sizes,
planner row estimates and optional database-scoped activity/lock information.
Blocking counts require the appropriate metadata privileges; invisibility may
limit results to a partial sample, and errors are reported as unavailable.

Approximate row counts come from catalog partitions and allocated bytes include
indexes and LOB allocation. They are hints, not exact counts or capacity forecasts.
Optional blocking sampling reads database-scoped requests, without SQL text,
login names or query values. Without VIEW SERVER STATE (or VIEW SERVER PERFORMANCE STATE from SQL Server 2022;
the database-level equivalents on Azure SQL Database) SQL Server would silently
show only the reader's own session, so the sample is reported as PermissionUnavailable;
sampling errors and truncation remain distinct from an empty successful sample.
The catalog capture has a 90-second overall deadline and 30-second commands.

Reports retain a timestamp, target revision, physical database hash, encrypted
content and SHA-256. They are immutable and private to their requesting user and
workspace. Reads recheck both current and original environment access. The latest
100 private reports are listed; no background SQL probing is scheduled.
Target migration durations come from at most 100 stored execution steps with the
same physical database and visible original plan environment. They identify run,
attempt, version and state, and do not claim object-specific timing or causality.
Blocking samples are point-in-time evidence, not continuous wait monitoring.

API: POST `/api/impact` with targetId, rootKeys, depth, direction, includeBlocking
and optional profileId. GET `/api/impact?targetId=…` lists private reports and GET
`/api/impact/{id}` reads one. Credential selections in the workspace header apply.
Reports do not bypass release planning, preconditions or approval.

Local graph, authorization, encryption, immutability and browser tests cover the
workflow. Catalog coverage, sizes and DMV permissions were
[tested on SQL Server 2022](qualification/sql-server-2022.md). Native integration fixtures cover
PostgreSQL and MySQL foreign-key/view references and size hints.
