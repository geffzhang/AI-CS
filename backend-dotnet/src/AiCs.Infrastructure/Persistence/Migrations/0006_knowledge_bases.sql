CREATE SEQUENCE IF NOT EXISTS knowledge_base_id_seq;

CREATE TABLE IF NOT EXISTS knowledge_bases (
    id bigint PRIMARY KEY,
    name varchar(255) NOT NULL,
    description text NOT NULL DEFAULT '',
    document_count bigint NOT NULL DEFAULT 0,
    rag_enabled boolean NOT NULL DEFAULT true,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    aggregate_version bigint NOT NULL CHECK (aggregate_version > 0)
);
