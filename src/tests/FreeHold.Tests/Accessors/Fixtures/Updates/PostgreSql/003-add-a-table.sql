CREATE TABLE albums (
    id   INTEGER NOT NULL PRIMARY KEY,
    name VARCHAR(100) NOT NULL
);

GRANT SELECT, INSERT ON albums TO {server_account};
