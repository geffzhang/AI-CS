CREATE TABLE IF NOT EXISTS pending_visitor_initializations (
    visitor_id bigint PRIMARY KEY CHECK (visitor_id > 0),
    conversation_id bigint NOT NULL UNIQUE CHECK (conversation_id > 0)
);
