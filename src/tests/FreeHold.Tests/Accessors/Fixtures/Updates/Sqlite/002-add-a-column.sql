-- A column the server's account may change, as a real update would add.
ALTER TABLE files ADD COLUMN album VARCHAR(100);

GRANT UPDATE (album) ON files TO {server_account}; -- SQLite has no accounts, so this is left out.
