-- The PostgreSQL tables of number 1 and the server account's rights on them, as 0.4.0 to 0.5.4 had them.
-- Frozen: updates are tested from here. The account freehold_server is already there.
CREATE TABLE users (
    id                     BIGINT                   GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    public_id              VARCHAR(36)              NOT NULL UNIQUE,
    issuer                 VARCHAR(512)             NOT NULL,
    subject                VARCHAR(255)             NOT NULL,
    display_name           NATIONAL CHARACTER VARYING(255),
    email                  VARCHAR(320),
    status                 VARCHAR(10)              NOT NULL CHECK (status IN ('pending', 'approved', 'declined', 'removed')),
    status_changed_at      TIMESTAMP WITH TIME ZONE,
    storage_limit_bytes    BIGINT                   CHECK (storage_limit_bytes >= -1),
    file_limit_bytes       BIGINT                   CHECK (file_limit_bytes >= -1),
    deleted_retention_days INTEGER                  CHECK (deleted_retention_days > 0),
    public_key             VARCHAR(62),
    previous_key           VARCHAR(62),
    encryption_state       VARCHAR(10)              DEFAULT 'off' NOT NULL
        CHECK (encryption_state IN ('off', 'converting', 'signing', 'on', 'replacing', 'cancelling')),
    created_at             TIMESTAMP WITH TIME ZONE NOT NULL,
    list_id                VARCHAR(36)              NOT NULL,
    UNIQUE (issuer, subject)
);

CREATE TABLE files (
    id           BIGINT                           GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id      BIGINT                           NOT NULL REFERENCES users (id),
    public_id    VARCHAR(36)                      NOT NULL,
    storage_key  VARCHAR(36)                      NOT NULL UNIQUE,
    name         NATIONAL CHARACTER VARYING(1024) NOT NULL,
    content_type VARCHAR(255)                     NOT NULL,
    size_bytes   BIGINT                           NOT NULL CHECK (size_bytes >= 0),
    sha256       VARCHAR(64)                      NOT NULL,
    created_at   TIMESTAMP WITH TIME ZONE         NOT NULL,
    taken_at     VARCHAR(25),
    path         NATIONAL CHARACTER VARYING(1024),
    group_id     VARCHAR(36),
    deleted_at   TIMESTAMP WITH TIME ZONE,
    erased_at    TIMESTAMP WITH TIME ZONE,
    content_tag  VARCHAR(64),
    content_tag_key          VARCHAR(62),
    encryption_key           VARCHAR(62),
    edit_of                  VARCHAR(36),
    thumbnail_id             VARCHAR(36),
    thumbnail_key            VARCHAR(62),
    thumbnail_code           VARCHAR(64),
    thumbnail_payload_sha256 VARCHAR(64),
    replaced_path            NATIONAL CHARACTER VARYING(1024),
    replaced_thumbnail_id    VARCHAR(36),
    version                  BIGINT              NOT NULL,
    UNIQUE (user_id, public_id)
);


CREATE INDEX files_user_id_id ON files (user_id, id);


CREATE INDEX files_user_id_version ON files (user_id, version);


CREATE TABLE server_limits (
    id                  INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
    storage_limit_bytes BIGINT  CHECK (storage_limit_bytes >= -1),
    file_limit_bytes    BIGINT  CHECK (file_limit_bytes >= -1)
);


CREATE TABLE records (
    id                  BIGINT                   GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id             BIGINT                   NOT NULL REFERENCES users (id),
    kind                VARCHAR(10)              NOT NULL CHECK (kind IN ('contacts', 'events')),
    public_id           VARCHAR(36)              NOT NULL,
    version             BIGINT                   NOT NULL,
    edited_at           TIMESTAMP WITH TIME ZONE NOT NULL,
    content_edited_at   TIMESTAMP WITH TIME ZONE NOT NULL,
    content_id          VARCHAR(36)              NOT NULL,
    size_bytes          BIGINT                   NOT NULL CHECK (size_bytes >= 0),
    encryption_key      VARCHAR(62),
    code                VARCHAR(64),
    delete_code         VARCHAR(64),
    payload_sha256      VARCHAR(64),
    deleted_at          TIMESTAMP WITH TIME ZONE,
    erased_at           TIMESTAMP WITH TIME ZONE,
    replaced_content_id VARCHAR(36),
    UNIQUE (user_id, kind, public_id)
);


CREATE INDEX records_user_id_version ON records (user_id, version);


CREATE TABLE record_versions (
    id                  BIGINT                   GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id             BIGINT                   NOT NULL REFERENCES users (id),
    public_id           VARCHAR(36)              NOT NULL,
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
GRANT SELECT, INSERT ON users TO freehold_server;
GRANT SELECT, INSERT ON files TO freehold_server;

-- Deleting a file only marks it, so that it can be restored or erased later.
GRANT UPDATE (name, content_type, size_bytes, sha256, taken_at, path, deleted_at, erased_at, content_tag,
    content_tag_key, encryption_key, edit_of, thumbnail_id, thumbnail_key, thumbnail_code, thumbnail_payload_sha256,
    replaced_path, replaced_thumbnail_id, version) ON files TO freehold_server;

-- What an admin or the user changes about an account. PostgreSQL also needs one of these to lock a user's row while
-- their limit is checked.
GRANT UPDATE (display_name, email, status, status_changed_at, storage_limit_bytes, file_limit_bytes,
    deleted_retention_days, public_key, previous_key, encryption_state) ON users TO freehold_server;

GRANT SELECT, INSERT, UPDATE ON server_limits TO freehold_server;

GRANT SELECT, INSERT ON records TO freehold_server;
GRANT UPDATE (version, edited_at, content_edited_at, content_id, size_bytes, encryption_key, code, delete_code, payload_sha256,
    deleted_at, erased_at, replaced_content_id) ON records TO freehold_server;

GRANT SELECT, INSERT ON record_versions TO freehold_server;
GRANT UPDATE (content_id, size_bytes, encryption_key, code, payload_sha256, erased_at, replaced_content_id)
    ON record_versions TO freehold_server;
