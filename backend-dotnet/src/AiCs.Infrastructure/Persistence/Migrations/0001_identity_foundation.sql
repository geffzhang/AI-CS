CREATE SEQUENCE IF NOT EXISTS user_id_seq;

CREATE COLLATION IF NOT EXISTS app_username_ci (
    provider = icu,
    locale = 'und-u-ks-level1',
    deterministic = false
);

CREATE TABLE IF NOT EXISTS users (
    id bigint PRIMARY KEY,
    username text COLLATE app_username_ci NOT NULL UNIQUE,
    password_hash text NOT NULL,
    role text NOT NULL,
    permissions jsonb NOT NULL DEFAULT '[]'::jsonb,
    avatar_url text NOT NULL DEFAULT '',
    nickname text NOT NULL DEFAULT '',
    email text NOT NULL DEFAULT '',
    receive_ai_conversations boolean NOT NULL DEFAULT true,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    aggregate_version bigint NOT NULL
);

CREATE TABLE IF NOT EXISTS aggregate_data_keys (
    aggregate_type text NOT NULL,
    aggregate_id text NOT NULL,
    wrapped_key bytea NOT NULL,
    wrap_nonce bytea NOT NULL,
    wrap_tag bytea NOT NULL,
    key_version smallint NOT NULL,
    created_at timestamptz NOT NULL,
    PRIMARY KEY (aggregate_type, aggregate_id)
);

CREATE TABLE IF NOT EXISTS projection_cursors (
    projection_name text NOT NULL,
    stream_id text NOT NULL,
    stream_version bigint NOT NULL DEFAULT 0 CHECK (stream_version >= 0),
    PRIMARY KEY (projection_name, stream_id)
);

CREATE TABLE IF NOT EXISTS projection_event_receipts (
    projection_name text NOT NULL,
    event_id uuid NOT NULL,
    stream_id text NOT NULL,
    stream_version bigint NOT NULL,
    UNIQUE (projection_name, stream_id, stream_version),
    PRIMARY KEY (projection_name, event_id)
);

CREATE TABLE IF NOT EXISTS app_schema_migrations (
    version text PRIMARY KEY,
    applied_at timestamptz NOT NULL
);
