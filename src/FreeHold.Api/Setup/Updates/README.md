# Database updates

Changes to the tables of databases that already exist. The server applies them when it starts, before it answers requests. There are none yet: the tables of 0.4.0 onwards are number 1.

## Adding one

For number 2, add a script for each database, with the same name:

```
Sqlite/002-add-albums.sql
PostgreSql/002-add-albums.sql
SqlServer/002-add-albums.sql
```

In the same change:

- Make the same change to `sqlite-schema.sql` and to `database/schema.sql` in FreeHoldHub, with the server account's rights and the Compose copy, and set the number at the end of both to the new one.
- Add the next numbers without gaps. The tests in `SqliteDatabaseUpdateTests` check the numbers, and that an updated database matches a new one.

Once a script is on `main` it is published: **never change it**. Put it right with the next number.

## Writing one

- End each statement with a semicolon at the end of a line. Each runs on its own, and all of a script in one transaction.
- Give the server's account its rights on new tables and columns, naming it `{server_account}`: `GRANT UPDATE (album) ON files TO {server_account};`. Such statements are left out where there is no separate account, and on SQLite.
- SQL Server adds a column with `ADD`, not `ADD COLUMN`.
- SQLite cannot change a column or its check. Build the table again under a new name, copy the rows, drop the old one and rename the new one. References between tables are checked before the change is kept.
