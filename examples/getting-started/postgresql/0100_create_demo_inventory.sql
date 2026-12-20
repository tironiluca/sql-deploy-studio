-- Example for a new, empty, disposable database only.
-- +migrate Up
CREATE TABLE public.studio_demo_inventory (
    id INT NOT NULL PRIMARY KEY,
    item_name VARCHAR(80) NOT NULL,
    quantity INT NOT NULL
);
INSERT INTO public.studio_demo_inventory (id, item_name, quantity) VALUES
    (1, 'Pencils', 12),
    (2, 'Notebooks', 8),
    (3, 'Folders', 5);

-- +migrate Down
DROP TABLE public.studio_demo_inventory;
