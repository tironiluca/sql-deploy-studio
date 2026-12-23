import type { DatabaseEngine } from '../../../src/connections'
import { quoteIdentifier } from '../../../src/sql/completion'

// Synthetic inventory data. Every name, host and quantity here is made up for the demo.

export const visitor = 'Demo visitor'
export const engineer = 'release.engineer'
export const reviewer = 'database.reviewer'

export const connections = [
  { name:'Development', tags:['DEV'], description:'Where changes start. It is ahead of the other sample databases.' },
  { name:'Testing', tags:['TEST'], description:'Receives a release before production.' },
  { name:'Production', tags:['PROD'], description:'Holds a table that no migration created.' },
  { name:'Scratch', tags:['SCRATCH'], description:'Disposable database for checking Down scripts.' },
] as const
export type ConnectionName = typeof connections[number]['name']

const warehouses = [[1, 'North depot', 'Riverton'], [2, 'Harbour store', 'Eastport'], [3, 'Overflow', 'Riverton']]
const shared = [[7, 'Tape', 30, 1], [8, 'Envelopes', 45, 2], [9, 'Clipboards', 6, 1], [10, 'Whiteboards', 3, 3]]
const inventory:Record<ConnectionName, (string | number)[][]> = {
  Development:[[1, 'Pencils', 12, 1], [2, 'Notebooks', 8, 1], [3, 'Folders', 5, 2], [4, 'Staplers', 2, 2], ...shared],
  Testing:[[1, 'Pencils', 12, 1], [2, 'Notebooks', 15, 1], [3, 'Folders', 5, 2], [5, 'Markers', 4, 3], ...shared],
  Production:[[1, 'Pencils', 10, 1], [2, 'Notebooks', 8, 1], [4, 'Staplers', 2, 2], [6, 'Labels', 20, 3], ...shared],
  Scratch:[],
}
const movements = [[1, 1, 24, '2026-11-02T08:15:00'], [2, 1, -12, '2026-11-09T14:40:00'], [3, 2, 8, '2026-11-10T09:05:00'], [4, 7, 30, '2026-11-12T11:20:00'], [5, 8, 50, '2026-11-16T10:00:00'], [6, 8, -5, '2026-11-20T16:30:00']]

export function sampleSql(engine:DatabaseEngine) {
  const named = (name:string) => engine === 'mysql' ? quoteIdentifier(name, engine) : `${engine === 'sqlserver' ? 'dbo' : 'public'}.${name}`
  const text = (size:number) => engine === 'sqlserver' ? `nvarchar(${size})` : `varchar(${size})`
  const time = engine === 'sqlserver' ? 'datetime2(0)' : engine === 'postgresql' ? 'timestamp' : 'datetime'
  const options = engine === 'mysql' ? ' ENGINE=InnoDB' : ''
  const file = (up:string, down:string) => `${engine === 'mysql' ? '-- +migrate Transaction External\n' : ''}-- +migrate Up\n${up}\n\n-- +migrate Down\n${down}\n`
  const insert = (table:string, columns:string, rows:(string | number)[][]) => rows.length ? `INSERT INTO ${named(table)} (${columns}) VALUES\n  ${rows.map(row => `(${row.map(value => typeof value === 'number' ? value : `'${value}'`).join(', ')})`).join(',\n  ')};\n` : ''
  return {
    migrations:[
      { file:'001_create_inventory.sql', topic:'Inventory', releaseVersion:'1.0', step:1, content:file(`CREATE TABLE ${named('warehouses')} (
  id int NOT NULL,
  name ${text(60)} NOT NULL,
  city ${text(60)} NOT NULL,
  CONSTRAINT pk_warehouses PRIMARY KEY (id)
)${options};
CREATE TABLE ${named('inventory')} (
  id int NOT NULL,
  item ${text(80)} NOT NULL,
  quantity int NOT NULL,
  warehouse_id int NOT NULL,
  CONSTRAINT pk_inventory PRIMARY KEY (id),
  CONSTRAINT fk_inventory_warehouse FOREIGN KEY (warehouse_id) REFERENCES ${named('warehouses')} (id)
)${options};
CREATE TABLE ${named('stock_movements')} (
  id int NOT NULL,
  inventory_id int NOT NULL,
  change int NOT NULL,
  moved_at ${time} NOT NULL,
  CONSTRAINT pk_stock_movements PRIMARY KEY (id),
  CONSTRAINT fk_movement_inventory FOREIGN KEY (inventory_id) REFERENCES ${named('inventory')} (id)
)${options};`, `DROP TABLE ${named('stock_movements')};\nDROP TABLE ${named('inventory')};\nDROP TABLE ${named('warehouses')};`) },
      { file:'002_create_low_stock_view.sql', topic:'Inventory', releaseVersion:'1.0', step:2,
        content:file(`CREATE VIEW ${named('low_stock')} AS\nSELECT id, item, quantity\nFROM ${named('inventory')}\nWHERE quantity < 10;`, `DROP VIEW ${named('low_stock')};`) },
      { file:'003_add_reorder_point.sql', topic:'Inventory', releaseVersion:'1.1', step:1,
        content:file(`ALTER TABLE ${named('inventory')} ${engine === 'sqlserver' ? 'ADD' : 'ADD COLUMN'} reorder_point int NULL;`, `ALTER TABLE ${named('inventory')} DROP COLUMN reorder_point;`) },
    ],
    rows:(connection:ConnectionName) => inventory[connection].length
      ? insert('warehouses', 'id, name, city', warehouses) + insert('inventory', 'id, item, quantity, warehouse_id', inventory[connection]) + insert('stock_movements', 'id, inventory_id, change, moved_at', movements) : '',
    /** Made by hand, so no migration knows about them. */
    unmanaged:{
      Development:`CREATE VIEW ${named('stock_by_warehouse')} AS\nSELECT w.name AS warehouse, COUNT(*) AS items, SUM(i.quantity) AS total_quantity\nFROM ${named('inventory')} AS i\nJOIN ${named('warehouses')} AS w ON w.id = i.warehouse_id\nGROUP BY w.name;`,
      Production:`CREATE TABLE ${named('inventory_backup')} (\n  id int NOT NULL,\n  item ${text(80)} NOT NULL,\n  quantity int NOT NULL\n)${options};\n${insert('inventory_backup', 'id, item, quantity', [[1, 'Pencils', 14], [2, 'Notebooks', 9]])}`,
    } as Partial<Record<ConnectionName, string>>,
    queries:[
      { name:'Inventory by id (compare two connections)', sql:`SELECT id, item, quantity\nFROM ${named('inventory')}\nORDER BY id;` },
      { name:'Low stock with its warehouse', sql:`SELECT i.item, i.quantity, w.name AS warehouse\nFROM ${named('inventory')} AS i\nJOIN ${named('warehouses')} AS w ON w.id = i.warehouse_id\nWHERE i.quantity < 10\nORDER BY i.quantity;` },
      { name:'Quantity per warehouse', sql:`SELECT w.name, COUNT(*) AS items, SUM(i.quantity) AS total\nFROM ${named('inventory')} AS i\nJOIN ${named('warehouses')} AS w ON w.id = i.warehouse_id\nGROUP BY w.name\nORDER BY total DESC;` },
    ],
  }
}
