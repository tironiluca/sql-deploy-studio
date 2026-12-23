import { test } from 'node:test'
import assert from 'node:assert/strict'
import type { DatabaseEngine } from '../../src/connections'
import { columnsOf, createDatabase, runMigration, runScript } from '../demo/backend/database'

const engines:DatabaseEngine[] = ['sqlserver', 'postgresql', 'mysql']
const seed = `CREATE TABLE warehouses (id INT NOT NULL PRIMARY KEY, name VARCHAR(40) NOT NULL);
CREATE TABLE inventory (id INT NOT NULL PRIMARY KEY, item VARCHAR(20) NOT NULL, quantity INT NOT NULL, warehouse_id INT NULL, CONSTRAINT fk_place FOREIGN KEY (warehouse_id) REFERENCES warehouses (id));
INSERT INTO warehouses (id, name) VALUES (1, 'North'), (2, 'South');
INSERT INTO inventory (id, item, quantity, warehouse_id) VALUES (1, 'Pencils', 12, 1), (2, 'Notebooks', 8, 1), (3, 'Folders', 5, 2), (4, 'Labels', 20, NULL);`

function sample(engine:DatabaseEngine = 'sqlserver') {
  const database = createDatabase(engine, 'warehouse')
  assert.equal(runScript(database, seed).batches[0].error, undefined)
  return database
}
function rows(sql:string, engine:DatabaseEngine = 'sqlserver', database = sample(engine)) {
  const [batch] = runScript(database, sql).batches
  assert.equal(batch.error, undefined, sql)
  return batch.sets.at(-1)!.rows
}
function failure(sql:string, engine:DatabaseEngine = 'sqlserver', database = sample(engine)) {
  return runScript(database, sql).batches.at(-1)!.error ?? 'no error'
}

test('reads filtered, ordered and limited rows in each dialect', () => {
  assert.deepEqual(rows('SELECT TOP (2) [id], i.[item] FROM [dbo].[inventory] AS i WHERE quantity < 10 ORDER BY quantity DESC, id;'), [[2, 'Notebooks'], [3, 'Folders']])
  assert.deepEqual(rows('SELECT id, "item" FROM "public"."inventory" WHERE item ILIKE \'%s\' ORDER BY 1 LIMIT 2 OFFSET 1', 'postgresql'), [[2, 'Notebooks'], [3, 'Folders']])
  assert.deepEqual(rows('SELECT `id` FROM `warehouse`.`inventory` ORDER BY id DESC LIMIT 1, 2', 'mysql'), [[3], [2]])
  assert.deepEqual(rows('SELECT id FROM inventory ORDER BY id OFFSET 1 ROWS FETCH NEXT 1 ROWS ONLY'), [[2]])
})

test('joins, groups and aggregates', () => {
  for (const engine of engines) {
    assert.deepEqual(rows('SELECT w.name, COUNT(*) AS items, SUM(i.quantity) AS total FROM warehouses w JOIN inventory i ON i.warehouse_id = w.id GROUP BY w.name HAVING COUNT(*) > 0 ORDER BY total DESC', engine), [['North', 2, 20], ['South', 1, 5]])
    assert.deepEqual(rows('SELECT i.item, w.name FROM inventory i LEFT JOIN warehouses w ON w.id = i.warehouse_id WHERE w.id IS NULL', engine), [['Labels', null]])
  }
  assert.deepEqual(rows('SELECT COUNT(*) FROM inventory WHERE id > 100'), [[0]])
  assert.deepEqual(rows('SELECT DISTINCT warehouse_id FROM inventory ORDER BY warehouse_id'), [[null], [1], [2]])
  assert.deepEqual(rows('SELECT DISTINCT warehouse_id FROM inventory ORDER BY warehouse_id', 'postgresql'), [[1], [2], [null]])
  assert.match(failure('SELECT item, COUNT(*) FROM inventory GROUP BY quantity'), /'item' is invalid in the select list/)
  assert.match(failure('SELECT item, 1 + quantity + COUNT(*) FROM inventory GROUP BY item'), /'quantity' is invalid/)
})

test('follows NULL logic, integer division and text rules of the engine', () => {
  assert.deepEqual(rows('SELECT id FROM inventory WHERE warehouse_id NOT IN (2, NULL)'), [])
  assert.deepEqual(rows('SELECT id FROM inventory WHERE NOT (warehouse_id = 1) OR warehouse_id IS NULL ORDER BY id'), [[3], [4]])
  assert.deepEqual(rows("SELECT 7 / 2, 7 / 2.0, 'a' + 'b', COALESCE(NULL, 3), CASE WHEN 1 = 2 THEN 'x' ELSE 'y' END, CAST('5' AS int) + 1"), [[3, 3.5, 'ab', 3, 'y', 6]])
  assert.deepEqual(rows("SELECT 7 / 2, 'a' || 'b', '5'::int", 'postgresql'), [[3, 'ab', 5]])
  assert.deepEqual(rows('SELECT 7 / 2', 'mysql'), [[3.5]])
  assert.equal(rows("SELECT id FROM inventory WHERE item = 'pencils'").length, 1)
  assert.equal(rows("SELECT id FROM inventory WHERE item = 'pencils'", 'postgresql').length, 0)
  assert.match(failure("SELECT id FROM inventory WHERE quantity = 'many'"), /Conversion failed/)
})

test('changes rows, enforces constraints and undoes a transaction', () => {
  for (const engine of engines) {
    const database = sample(engine)
    const begin = engine === 'sqlserver' ? 'SET XACT_ABORT ON;\nBEGIN TRANSACTION;' : 'START TRANSACTION;'
    const [batch] = runScript(database, `${begin}\nDELETE FROM inventory WHERE id = 4;\nUPDATE inventory SET quantity = quantity + 1 WHERE id IN (1, 2);\nINSERT INTO inventory (id, item, quantity) VALUES (5, 'O''Hara', 1);\nCOMMIT;`).batches
    assert.equal(batch.error, undefined)
    assert.equal(batch.affected, 4)
    assert.deepEqual(rows('SELECT id, quantity FROM inventory ORDER BY id', engine, database), [[1, 13], [2, 9], [3, 5], [5, 1]])
    for (const sql of ["INSERT INTO inventory (id, item, quantity) VALUES (1, 'x', 1)", 'UPDATE inventory SET item = NULL', 'DELETE FROM warehouses', "INSERT INTO inventory (id, item, quantity) VALUES (9, 'A name that is far too long', 1)"])
      assert.notEqual(failure(`${begin}\nDELETE FROM inventory WHERE id = 5;\n${sql};\nCOMMIT;`, engine, database), 'no error')
    assert.equal(rows('SELECT id FROM inventory', engine, database).length, 4, 'the failed transactions left nothing behind')
    runScript(database, `${begin}\nDELETE FROM inventory;`)
    assert.equal(rows('SELECT id FROM inventory', engine, database).length, 4, 'an open transaction is rolled back')
  }
})

test('migrations change columns and views, and leave nothing behind when they fail', () => {
  for (const engine of engines) {
    const database = sample(engine)
    const add = engine === 'sqlserver' ? 'ADD' : 'ADD COLUMN'
    runMigration(database, `ALTER TABLE inventory ${add} reorder_point INT NOT NULL DEFAULT 10;`)
    runMigration(database, `CREATE VIEW low_stock AS SELECT id, item, quantity, COUNT(*) AS places FROM inventory WHERE quantity < reorder_point GROUP BY id, item, quantity;`)
    assert.deepEqual(rows('SELECT item FROM low_stock ORDER BY item', engine, database), [['Folders'], ['Notebooks']])
    assert.deepEqual(columnsOf(database, database.views[0]).map(column => column.name), ['id', 'item', 'quantity', 'places'])
    assert.throws(() => runMigration(database, `ALTER TABLE inventory ${add} reorder_point INT NULL;`), /reorder_point/)
    assert.throws(() => runMigration(database, `ALTER TABLE inventory ${add} note VARCHAR(10) NULL;\nALTER TABLE missing ${add} x INT NULL;`))
    assert.equal(database.tables[1].columns.some(column => column.name === 'note'), engine === 'mysql', 'only MySQL keeps the first change')
    runMigration(database, 'DROP VIEW low_stock;\nALTER TABLE inventory DROP COLUMN reorder_point;')
    assert.equal(database.views.length, 0)
  }
})

test('reports batches and failing lines like the server', () => {
  const { batches } = runScript(sample(), 'SELECT 1 AS a\nGO\nSELECT 2 AS b\nSELECT 3 AS c\ngo\n-- comment\nSELECT nope FROM inventory\nGO\nSELECT 4')
  assert.deepEqual(batches.map(batch => [batch.startLine, batch.endLine, batch.sets.length, batch.errorLine]), [[1, 1, 1, undefined], [3, 4, 2, undefined], [6, 7, 0, 7]])
  assert.equal(batches[2].error, "Invalid column name 'nope'.")
  assert.equal(failure('SELECT * FROM missing'), "Invalid object name 'missing'.")
  assert.equal(failure('SELECT * FROM missing', 'postgresql'), 'relation "missing" does not exist')
})

test('names what the demo cannot run instead of guessing', () => {
  for (const sql of ['WITH x AS (SELECT 1 AS a) SELECT * FROM x', 'EXEC sp_who', 'SELECT * FROM (SELECT 1 AS a) x', 'SELECT id FROM inventory UNION SELECT 1', 'SELECT ROW_NUMBER() OVER (ORDER BY id) FROM inventory', 'CREATE PROCEDURE p AS SELECT 1', 'CREATE INDEX i ON inventory (id)', 'ALTER TABLE inventory ALTER COLUMN item int'])
    assert.match(failure(sql), /not available in this browser demo/, sql)
  assert.match(failure('SELEC 1'), /Incorrect syntax near 'SELEC'/)
  assert.match(failure('SELECT item FROM'), /incomplete/)
})
