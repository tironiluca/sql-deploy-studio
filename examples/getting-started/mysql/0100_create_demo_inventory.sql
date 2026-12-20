-- Example for a new, empty, disposable database only.
-- +migrate Transaction External
-- +migrate Up
CREATE TABLE studio_demo_inventory (
    id INT NOT NULL PRIMARY KEY,
    item_name VARCHAR(80) NOT NULL,
    quantity INT NOT NULL
) ENGINE=InnoDB;
INSERT INTO studio_demo_inventory (id, item_name, quantity) VALUES
    (1, 'Pencils', 12),
    (2, 'Notebooks', 8),
    (3, 'Folders', 5);

-- +migrate Down
DROP TABLE studio_demo_inventory;
