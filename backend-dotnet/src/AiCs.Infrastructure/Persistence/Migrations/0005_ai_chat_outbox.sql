ALTER TABLE messages
    ADD COLUMN IF NOT EXISTS reply_to_message_id bigint REFERENCES messages(id) ON DELETE CASCADE;

CREATE UNIQUE INDEX IF NOT EXISTS idx_messages_reply_to_message
    ON messages (reply_to_message_id)
    WHERE reply_to_message_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS ai_generation_jobs (
    source_message_id bigint PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
    conversation_id bigint NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
    ai_configuration_id bigint NOT NULL CHECK (ai_configuration_id > 0),
    status varchar(20) NOT NULL DEFAULT 'pending'
        CHECK (status IN ('pending', 'leased', 'completed')),
    attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
    lease_expires_at timestamptz,
    last_error_category varchar(100),
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_ai_generation_jobs_claim
    ON ai_generation_jobs (status, lease_expires_at, source_message_id)
    WHERE status <> 'completed';
