ALTER TABLE files ADD COLUMN album VARCHAR(100);

GRANT UPDATE (album) ON files TO {server_account};
