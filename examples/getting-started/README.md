# Your first reviewed migration

This exercise uses three rows of fictional inventory data to demonstrate the
native migration lifecycle: **connect → review → test → request approval →
apply → verify → rollback**. No production data is needed.

## 1. Prepare an isolated environment

Run a current SQL Deploy Studio build ([Windows standalone](../../docs/standalone.md)
or [hosted browser](../../docs/android.md)). Provision a **new disposable
database** on just one supported engine; do not use an existing database or a
system database. Give a dedicated test login the permissions needed to create
and drop the example table, run DML and maintain the app's migration history.
Use TLS and keep the connection details private.

Open a project workspace where you have permission to request deployments,
register the new connection under **Available Connections**, select its engine,
test it, and verify the database name. Use project permissions and approvals;
personal workspaces support dry runs but not Apply/Rollback.

## 2. Import one SQL file

| Engine | Migration | Transaction policy |
| --- | --- | --- |
| SQL Server | [0100_create_demo_inventory.sql](sqlserver/0100_create_demo_inventory.sql) | Atomic |
| PostgreSQL | [0100_create_demo_inventory.sql](postgresql/0100_create_demo_inventory.sql) | Atomic |
| MySQL | [0100_create_demo_inventory.sql](mysql/0100_create_demo_inventory.sql) | External (DDL implicitly commits) |

The scripts intentionally share a version ID because they are alternatives.
Import **only your engine's file** into a new project migration library.
The shared library is not dialect-tagged. Do not mix the files or apply them
to multiple engines in one request.

In **Migration Scripts**, choose **New migration → Import SQL file**.
Review the Up and Down blocks and create the migration. The Up block creates a
new table and inserts rows; Down drops that table. There is intentionally no
conditional drop: this example assumes the table does not already exist. Stop
if the table is present or the database is not disposable.

## 3. Test and review

Open the saved migration in **Deploy** and select only the disposable
connection:

- SQL Server and PostgreSQL: choose **Test in a transaction** and start the
  dry run. The example creates the table and inserts the rows inside a
  simulated transaction which is rolled back.
- MySQL: use **Check SQL compilation** only where supported. This is a
  prepare check, not a transaction simulation or assurance the statements
  will succeed. Review the External mode and independently inspect the
  statements; evaluate actual execution only in the disposable database.

Review the output, plan, target and SQL. See the [migration guide](../../docs/migrations.md)
and [engine compatibility](../../docs/multi-engine.md) for limitations.

## 4. Apply and verify

Choose **Apply migrations**, confirm that exactly the intended migration and
test target are selected, and **Request approval**. An authorized approver
reviews and approves the request according to the project's policies. Follow
the run in History; do not move on unless execution succeeds.

In **Query**, use the matching statement:

```sql
-- SQL Server
SELECT id, item_name, quantity FROM dbo.StudioDemoInventory ORDER BY id;
```

```sql
-- PostgreSQL
SELECT id, item_name, quantity FROM public.studio_demo_inventory ORDER BY id;
```

```sql
-- MySQL
SELECT id, item_name, quantity FROM studio_demo_inventory ORDER BY id;
```

Expected results:

| id | item_name | quantity |
| ---: | --- | ---: |
| 1 | Pencils | 12 |
| 2 | Notebooks | 8 |
| 3 | Folders | 5 |

You can also capture a schema snapshot or open Fleet to inspect migration history.

## 5. Roll back

The Down script **drops the sample table and all its rows**. Only proceed on the
disposable database with no other data to retain. In Deploy, select Rollback
to a version before `0100` (for example `0000` in this empty migration history),
confirm the exact target and reviewed Down SQL, and request approval. Verify
the resulting history and that the table has been removed. Reconcile any
uncertain result before retrying; do not retry an interrupted External
migration blindly.

Remove the demo connection when finished, then dispose of the test database
using the normal database administration procedure.

## Extend the exercise

Create two disposable databases on the **same engine**, apply the migration
to both, capture schemas and compare the results. Change one synthetic
inventory quantity on a test target and use query comparison or reference
data comparison to investigate the difference. Review any generated SQL
rather than executing it automatically.
