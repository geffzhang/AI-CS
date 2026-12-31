CREATE SEQUENCE IF NOT EXISTS ai_configuration_id_seq;

CREATE TABLE IF NOT EXISTS ai_configurations (
    id bigint PRIMARY KEY,
    user_id bigint NOT NULL,
    provider varchar(50) NOT NULL DEFAULT '',
    api_url varchar(500) NOT NULL DEFAULT '',
    model varchar(100) NOT NULL DEFAULT '',
    model_type varchar(20) NOT NULL DEFAULT 'text',
    is_active boolean NOT NULL DEFAULT true,
    is_public boolean NOT NULL DEFAULT false,
    description varchar(500) NOT NULL DEFAULT '',
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    aggregate_version bigint NOT NULL CHECK (aggregate_version > 0)
);

CREATE INDEX IF NOT EXISTS idx_ai_configurations_user
    ON ai_configurations (user_id, id);
CREATE INDEX IF NOT EXISTS idx_ai_configurations_public
    ON ai_configurations (is_active, is_public, model_type, provider, model);

CREATE TABLE IF NOT EXISTS prompt_settings (
    key text PRIMARY KEY,
    content text NOT NULL,
    updated_at timestamptz NOT NULL,
    aggregate_version bigint NOT NULL CHECK (aggregate_version > 0)
);
