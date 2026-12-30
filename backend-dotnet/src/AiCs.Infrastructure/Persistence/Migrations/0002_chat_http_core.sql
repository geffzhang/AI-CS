CREATE SEQUENCE IF NOT EXISTS conversation_id_seq;
CREATE SEQUENCE IF NOT EXISTS message_id_seq;
CREATE EXTENSION IF NOT EXISTS pg_trgm WITH SCHEMA public;

CREATE TABLE IF NOT EXISTS conversations (
    id bigint PRIMARY KEY,
    conversation_type varchar(20) NOT NULL DEFAULT 'visitor',
    visitor_id bigint NOT NULL DEFAULT 0,
    agent_id bigint NOT NULL DEFAULT 0,
    status varchar(20) NOT NULL DEFAULT 'open',
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    website varchar(500) NOT NULL DEFAULT '',
    referrer varchar(500) NOT NULL DEFAULT '',
    browser varchar(100) NOT NULL DEFAULT '',
    os varchar(100) NOT NULL DEFAULT '',
    language varchar(50) NOT NULL DEFAULT '',
    ip_address varchar(255) NOT NULL DEFAULT '',
    location varchar(200) NOT NULL DEFAULT '',
    email varchar(255) NOT NULL DEFAULT '',
    phone varchar(50) NOT NULL DEFAULT '',
    notes text NOT NULL DEFAULT '',
    last_seen_at timestamptz,
    chat_mode varchar(20) NOT NULL DEFAULT 'human',
    ai_config_id bigint,
    token_hash text NOT NULL DEFAULT '',
    unread_count bigint NOT NULL DEFAULT 0,
    agent_participated boolean NOT NULL DEFAULT false,
    aggregate_version bigint NOT NULL CHECK (aggregate_version > 0)
);

CREATE TABLE IF NOT EXISTS messages (
    id bigint PRIMARY KEY,
    conversation_id bigint NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
    sender_id bigint NOT NULL DEFAULT 0,
    sender_is_agent boolean NOT NULL DEFAULT false,
    content text NOT NULL DEFAULT '',
    message_type varchar(20) NOT NULL DEFAULT 'user_message',
    chat_mode varchar(20) NOT NULL DEFAULT 'human',
    is_read boolean NOT NULL DEFAULT false,
    read_at timestamptz,
    created_at timestamptz NOT NULL,
    file_url varchar(500),
    file_type varchar(50),
    file_name varchar(255),
    file_size bigint,
    mime_type varchar(100),
    sources_used varchar(100) NOT NULL DEFAULT '',
    is_ai_generation_failed boolean NOT NULL DEFAULT false,
    aggregate_version bigint NOT NULL CHECK (aggregate_version > 0)
);

CREATE INDEX IF NOT EXISTS idx_conversations_ordering
    ON conversations (conversation_type, status, chat_mode, updated_at DESC, id DESC);
CREATE INDEX IF NOT EXISTS idx_conversations_visitor_lookup
    ON conversations (visitor_id, conversation_type, updated_at DESC);
CREATE INDEX IF NOT EXISTS idx_messages_ordering
    ON messages (conversation_id, created_at, id);
CREATE INDEX IF NOT EXISTS idx_messages_unread_filter
    ON messages (conversation_id, sender_is_agent, is_read);
CREATE INDEX IF NOT EXISTS idx_messages_content_search
    ON messages USING gin (content public.gin_trgm_ops);
