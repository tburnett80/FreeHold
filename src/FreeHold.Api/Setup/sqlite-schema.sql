-- Tables the FreeHold server expects on SQLite. The server runs this to create a database file that is missing, and
-- never changes one that exists, so a change here reaches only new databases.
--
-- The same tables as the shared script for the other databases, in FreeHoldHub's database/schema.sql. Change them
-- together. Ids that are GUIDs and checksums are stored as text:
--   GUIDs:     lower case with hyphens, 36 characters
--   checksums: lower case hexadecimal, 64 characters

CREATE TABLE users (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    issuer              VARCHAR(512)             NOT NULL,
    subject             VARCHAR(255)             NOT NULL,
    storage_limit_bytes BIGINT                   CHECK (storage_limit_bytes >= 0), -- null: the server's default applies
    created_at          TIMESTAMP WITH TIME ZONE NOT NULL,
    UNIQUE (issuer, subject)
);

CREATE TABLE files (
    id           INTEGER PRIMARY KEY AUTOINCREMENT, -- never leaves the server
    user_id      BIGINT                           NOT NULL REFERENCES users (id),
    public_id    VARCHAR(36)                      NOT NULL, -- chosen by the client, so only unique per user
    storage_key  VARCHAR(36)                      NOT NULL UNIQUE,
    name         NATIONAL CHARACTER VARYING(1024) NOT NULL,
    content_type VARCHAR(255)                     NOT NULL,
    size_bytes   BIGINT                           NOT NULL CHECK (size_bytes >= 0),
    sha256       VARCHAR(64)                      NOT NULL,
    created_at   TIMESTAMP WITH TIME ZONE         NOT NULL,
    taken_at     VARCHAR(25),                     -- when a photo was taken, with its offset from UTC
    path         NATIONAL CHARACTER VARYING(1024), -- in the library. null: stored before there was one
    group_id     VARCHAR(36),                     -- shared by files that make up one item
    deleted_at   TIMESTAMP WITH TIME ZONE,        -- the user moved it to the bin
    erased_at    TIMESTAMP WITH TIME ZONE,        -- its content is gone for good. The row stays
    UNIQUE (user_id, public_id)
);

-- Lists a user's files in the order they were added.
CREATE INDEX files_user_id_id ON files (user_id, id);
