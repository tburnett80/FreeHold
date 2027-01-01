-- Tables the FreeHold server expects on SQLite. The server runs this to create a database file that is missing. A
-- database that exists is changed only by the scripts in Updates/, so a change here needs one of those too.
--
-- The same tables as the shared script for the other databases, in FreeHoldHub's database/schema.sql. Change them
-- together. Ids that are GUIDs and checksums are stored as text:
--   GUIDs:     lower case with hyphens, 36 characters
--   checksums: lower case hexadecimal, 64 characters

CREATE TABLE users (
    id                     INTEGER PRIMARY KEY AUTOINCREMENT,
    public_id              VARCHAR(36)              NOT NULL UNIQUE, -- how the admin interface names a user
    issuer                 VARCHAR(512)             NOT NULL,
    subject                VARCHAR(255)             NOT NULL,
    display_name           NATIONAL CHARACTER VARYING(255), -- from the sign-in token, to tell users apart
    email                  VARCHAR(320),
    status                 VARCHAR(10)              NOT NULL CHECK (status IN ('pending', 'approved', 'declined', 'removed')),
    status_changed_at      TIMESTAMP WITH TIME ZONE,
    storage_limit_bytes    BIGINT                   CHECK (storage_limit_bytes >= -1), -- null: the server's, -1: none
    file_limit_bytes       BIGINT                   CHECK (file_limit_bytes >= -1),    -- null: the server's, -1: none
    deleted_retention_days INTEGER                  CHECK (deleted_retention_days > 0), -- null: the server's
    public_key             VARCHAR(62),             -- age recipient. Set: the user's files are encrypted
    previous_key           VARCHAR(62),             -- set only while the key is being replaced
    encryption_state       VARCHAR(10)              DEFAULT 'off' NOT NULL
        CHECK (encryption_state IN ('off', 'converting', 'signing', 'on', 'replacing', 'cancelling')),
    created_at             TIMESTAMP WITH TIME ZONE NOT NULL,
    list_id                VARCHAR(36)              NOT NULL, -- names this user's list of file changes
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
    content_tag  VARCHAR(64),                     -- chosen by the client, to recognise content it sent before
    content_tag_key          VARCHAR(62),         -- the key the content tag was made with
    encryption_key           VARCHAR(62),         -- age recipient of the stored bytes. null: not encrypted
    edit_of                  VARCHAR(36),         -- public id of the file this is the edited version of
    thumbnail_id             VARCHAR(36),         -- names the thumbnail on disk. null: there is none
    thumbnail_key            VARCHAR(62),         -- age recipient of the thumbnail
    thumbnail_code           VARCHAR(64),         -- made by the client. The server only gives it back
    thumbnail_payload_sha256 VARCHAR(64),         -- of the thumbnail without its age header
    replaced_path            NATIONAL CHARACTER VARYING(1024), -- an old copy that is still to be deleted
    replaced_thumbnail_id    VARCHAR(36),                      -- likewise
    version                  BIGINT              NOT NULL, -- rises with every change to the row
    UNIQUE (user_id, public_id)
);

-- Lists a user's files in the order they were added.
CREATE INDEX files_user_id_id ON files (user_id, id);

-- Lists a user's changes in order.
CREATE INDEX files_user_id_version ON files (user_id, version);

-- Limits an admin set for everyone. No row, or null: the server's settings apply. -1: no limit.
CREATE TABLE server_limits (
    id                  INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
    storage_limit_bytes BIGINT  CHECK (storage_limit_bytes >= -1),
    file_limit_bytes    BIGINT  CHECK (file_limit_bytes >= -1)
);

-- Contacts and calendar entries. Their content is in files; only what is needed to find and order them is here.
CREATE TABLE records (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    user_id             BIGINT                   NOT NULL REFERENCES users (id),
    kind                VARCHAR(10)              NOT NULL CHECK (kind IN ('contacts', 'events')),
    public_id           VARCHAR(36)              NOT NULL, -- chosen by the client
    version             BIGINT                   NOT NULL, -- rises with every change to any of the user's records
    edited_at           TIMESTAMP WITH TIME ZONE NOT NULL, -- when the user made the change, as the client sent it
    content_edited_at   TIMESTAMP WITH TIME ZONE NOT NULL, -- when the content was edited. A delete leaves it
    content_id          VARCHAR(36)              NOT NULL, -- names the file on disk
    size_bytes          BIGINT                   NOT NULL CHECK (size_bytes >= 0),
    encryption_key      VARCHAR(62),                       -- age recipient of the content. null: not encrypted
    code                VARCHAR(64),                       -- made by the client. The server only gives it back
    delete_code         VARCHAR(64),                       -- likewise, for a delete
    payload_sha256      VARCHAR(64),                       -- of the content, without its age header if encrypted
    deleted_at          TIMESTAMP WITH TIME ZONE,          -- recoverable until erased
    erased_at           TIMESTAMP WITH TIME ZONE,          -- its content is gone for good. The row stays
    replaced_content_id VARCHAR(36),                       -- an old copy that is still to be deleted
    UNIQUE (user_id, kind, public_id)
);

-- Lists a user's changes in order.
CREATE INDEX records_user_id_version ON records (user_id, version);

-- What a record was before another device's change replaced it. Kept as long as deleted items are.
CREATE TABLE record_versions (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    user_id             BIGINT                   NOT NULL REFERENCES users (id),
    public_id           VARCHAR(36)              NOT NULL, -- the entry's id
    kind                VARCHAR(10)              NOT NULL CHECK (kind IN ('contacts', 'events')),
    record_id           VARCHAR(36)              NOT NULL,
    edited_at           TIMESTAMP WITH TIME ZONE NOT NULL,
    replaced_at         TIMESTAMP WITH TIME ZONE NOT NULL,
    content_id          VARCHAR(36)              NOT NULL,
    size_bytes          BIGINT                   NOT NULL CHECK (size_bytes >= 0),
    encryption_key      VARCHAR(62),
    code                VARCHAR(64),
    payload_sha256      VARCHAR(64),
    erased_at           TIMESTAMP WITH TIME ZONE,
    replaced_content_id VARCHAR(36),
    UNIQUE (user_id, public_id)
);

-- The number of these tables. A database with a lower one is updated, see the server's Setup/Updates/.
CREATE TABLE schema_updates (
    version INTEGER NOT NULL PRIMARY KEY
);

INSERT INTO schema_updates (version) VALUES (1);
