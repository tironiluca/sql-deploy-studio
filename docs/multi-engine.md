# Database engine compatibility

SQL Deploy Studio supports SQL Server (including Azure SQL), PostgreSQL and
MySQL as registered target engines. The app’s own local metadata store is
unchanged. This is native SQL execution, not a SQL dialect translation or
cross-engine migration tool.

| Workflow | SQL Server | PostgreSQL | MySQL |
| --- | --- | --- | --- |
| Connections, discovery, profiles, bulk import and probes | Yes | Yes | Yes |
| Native interactive queries, typed parameters and result scripts | Yes | Yes | Yes |
| Object explorer, guarded SELECT comparison and MCP reads | Yes | Yes | Yes |
| Plans, approvals, deployments, pipelines, release gates, recovery | Yes | Native | Native |
| Compile checks and transaction simulation | Both | Both, subject to script restrictions | Prepare-only checks; no general transaction simulation |
| Schema compare, snapshots, polling/Git sync and drift | Yes | Native catalog | Native catalog |
| Fleet status, history review/cleanup and migration verification | Yes | Native | Native |
| Migration templates | Yes | Native | Native |
| Reference-data comparison and migration drafts | Yes | Supported table/column/key types | Supported InnoDB table/column/key types |
| Impact/dependency analysis | Yes | Native metadata | Native metadata |
| Clone scripts and managed sandbox jobs | Yes | Ordinary table data copy | Ordinary InnoDB table data copy |
| Application backups, external backup receipts, approvals, audit and notifications | Engine-independent | Engine-independent | Engine-independent |

**Keep each execution or comparison on one engine.** Choose SQL Server,
PostgreSQL or MySQL when registering a connection. Existing SQL Server
registrations and snapshots keep their default engine.

## Operational considerations

- Use the engine’s native SQL syntax. `GO`, T-SQL transaction adaptation,
  SQL Server constraint renaming and column-order rewriting are SQL Server
  features, not portable SQL. The shared migration library is not dialect-tagged;
  select only migrations written for the target engine. Native lint checks the
  transaction policy, not all SQL syntax or semantics.
- Specify the database explicitly, grant least privilege, verify server TLS
  certificates and give unattended operations explicit profile permission.
- Bulk import accepts the original SQL Server form and structured entries:
  `{"Inventory":{"engine":"postgresql","connectionString":"Host=...;..."},"Billing":{"engine":"mysql","connectionString":"Server=...;..."}}`.
  Import does not grant background access to new profiles.
- Ordinary native interactive queries require Query and Deploy permissions
  and a ReadWrite profile. The guarded native comparison and explorer SELECT
  subset runs in a read-only transaction and excludes ambiguous syntax,
  custom functions, and locking clauses. Use trusted database objects and
  least-privilege read accounts. Native SQL value parameters are bound by
  the provider; identifier parameters must be single portable identifiers.
- PostgreSQL supports transactional migrations and transaction simulation
  for compatible scripts. MySQL DDL may implicitly commit: mark DDL migrations
  as External, test in a disposable database, and supply independently reviewed
  Down SQL. A prepare check does not prove a migration will apply successfully.
  Uncertain external outcomes require reconciliation, not blind retry.
- Native schema comparisons use exact catalog definitions and do not apply
  T-SQL normalization. Complex changes, unsupported metadata, and potentially
  destructive rewrites may require manual migration SQL. Review dependencies
  and test generated scripts before applying.
- MySQL database scope is the selected database. Reference-data comparison
  uses the logical schema `current` for that database. Compare same-engine
  tables with compatible primary keys and supported column types; review
  generated Up/Down statements and explicitly select deletes.
- Native clones copy ordinary table structures and selected data into a
  **distinct empty disposable database**. They are not database backup or
  restore utilities and do not recreate every source database feature,
  including source-defined code, defaults, checks, triggers, and additional
  indexes. Verify supported structures
  and mask sensitive data before use.
- External backup receipts record operator-reported results for any engine;
  the app does not execute or independently verify those native backups.

## Integration tests

The database integration workflow runs the API suite with disposable
PostgreSQL and MySQL service databases, the frontend checks and browser
regressions. Local runs can supply `SQLDEPLOY_TEST_POSTGRES_CONNECTION` and
`SQLDEPLOY_TEST_MYSQL_CONNECTION` as described in
[CONTRIBUTING.md](../CONTRIBUTING.md). Use isolated development databases,
never a production database. The test logins need permission to create
and remove disposable objects/databases.
