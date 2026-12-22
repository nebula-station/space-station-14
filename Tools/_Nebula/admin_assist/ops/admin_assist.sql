\set ON_ERROR_STOP on

\if :{?game_role}
\else
DO $$ BEGIN RAISE EXCEPTION 'game_role is not set'; END $$;
\endif

BEGIN;

SELECT 'CREATE ROLE admin_assist_ro' WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'admin_assist_ro') \gexec
SELECT 'CREATE ROLE admin_assist_rw' WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'admin_assist_rw') \gexec

ALTER ROLE admin_assist_ro WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS
    CONNECTION LIMIT 6;
\if :{?ro_password}
ALTER ROLE admin_assist_ro PASSWORD :'ro_password';
\endif
ALTER ROLE admin_assist_rw WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS
    CONNECTION LIMIT 6;
\if :{?rw_password}
ALTER ROLE admin_assist_rw PASSWORD :'rw_password';
\endif

ALTER ROLE admin_assist_ro SET statement_timeout = '5s';
ALTER ROLE admin_assist_ro SET lock_timeout = '2s';
ALTER ROLE admin_assist_ro SET idle_in_transaction_session_timeout = '30s';
ALTER ROLE admin_assist_ro SET default_transaction_read_only = on;

ALTER ROLE admin_assist_rw SET statement_timeout = '30s';
ALTER ROLE admin_assist_rw SET lock_timeout = '5s';
ALTER ROLE admin_assist_rw SET idle_in_transaction_session_timeout = '60s';
ALTER ROLE admin_assist_rw SET search_path = admin_assist;

SELECT format('GRANT CONNECT ON DATABASE %I TO admin_assist_ro, admin_assist_rw', current_database()) \gexec

GRANT USAGE ON SCHEMA public TO admin_assist_ro;
REVOKE ALL ON ALL TABLES IN SCHEMA public FROM admin_assist_ro;
GRANT SELECT ON
    public.admin_log,
    public.admin_log_player,
    public.round,
    public.server,
    public.play_time,
    public.ahelp_message,
    public.ahelp_briefing_vote,
    public.ahelp_ticket_request,
    public.admin_notes,
    public.admin_watchlists,
    public.ban,
    public.ban_player,
    public.ban_role,
    public.unban,
    public.admin,
    public.admin_flag,
    public.admin_rank,
    public.admin_rank_flag
    TO admin_assist_ro;
GRANT SELECT (user_id, first_seen_time, last_seen_user_name, last_seen_time,
              last_seen_address, last_seen_hwid, last_seen_hwid_type)
    ON public.player TO admin_assist_ro;
GRANT SELECT (ban_id, hwid, hwid_type) ON public.ban_hwid TO admin_assist_ro;
GRANT SELECT (ban_id, address) ON public.ban_address TO admin_assist_ro;

CREATE SCHEMA IF NOT EXISTS admin_assist AUTHORIZATION admin_assist_rw;
REVOKE ALL ON SCHEMA admin_assist FROM PUBLIC;

SET ROLE admin_assist_rw;

CREATE TABLE IF NOT EXISTS admin_assist.llm_ledger (
    id                bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    at                timestamptz NOT NULL DEFAULT now(),
    feature           text NOT NULL,
    model             text NOT NULL,
    prompt_tokens     integer NOT NULL,
    cached_tokens     integer NOT NULL,
    completion_tokens integer NOT NULL,
    cost_rub          numeric(12, 6) NOT NULL,
    fell_back         boolean NOT NULL DEFAULT false
);
CREATE INDEX IF NOT EXISTS llm_ledger_at_idx ON admin_assist.llm_ledger (at);

CREATE TABLE IF NOT EXISTS admin_assist.budget_alert (
    month date NOT NULL,
    level integer NOT NULL,
    at    timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (month, level)
);

CREATE TABLE IF NOT EXISTS admin_assist.ingest_cursor (
    name       text PRIMARY KEY,
    position   bigint NOT NULL,
    round_id   integer,
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS admin_assist.ahelp_ticket (
    ticket_id              bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    owner_user_id          uuid NOT NULL,
    round_id               integer,
    server_id              integer,
    first_message_id       bigint NOT NULL UNIQUE,
    last_message_id        bigint NOT NULL,
    opened_at              timestamptz NOT NULL,
    last_message_at        timestamptz NOT NULL,
    opened_by_staff        boolean NOT NULL DEFAULT false,
    last_player_message_id bigint,
    last_player_message_at timestamptz,
    first_staff_reply_at   timestamptz,
    handled_through_id     bigint,
    summaries              integer NOT NULL DEFAULT 0,
    priority               text,
    stuck_alert_at         timestamptz
);
ALTER TABLE admin_assist.ahelp_ticket ADD COLUMN IF NOT EXISTS briefing_started_at timestamptz;
ALTER TABLE admin_assist.ahelp_ticket ADD COLUMN IF NOT EXISTS briefing_trigger text;
CREATE INDEX IF NOT EXISTS ahelp_ticket_last_message_idx ON admin_assist.ahelp_ticket (last_message_at);
CREATE INDEX IF NOT EXISTS ahelp_ticket_owner_idx ON admin_assist.ahelp_ticket (owner_user_id, opened_at);

CREATE TABLE IF NOT EXISTS admin_assist.ahelp_summary (
    summary_id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    ticket_id          bigint NOT NULL REFERENCES admin_assist.ahelp_ticket ON DELETE CASCADE,
    created_at         timestamptz NOT NULL DEFAULT now(),
    through_message_id bigint NOT NULL,
    trigger            text NOT NULL,
    model              text NOT NULL,
    prompt_version     integer NOT NULL,
    text               text NOT NULL,
    priority           text,
    kind               text,
    unreliable         boolean NOT NULL,
    problems           text[] NOT NULL DEFAULT '{}',
    round_id           integer,
    citations          jsonb NOT NULL DEFAULT '{}',
    attempts           integer NOT NULL,
    cost_rub           numeric(12, 6) NOT NULL,
    delivered_at       timestamptz,
    delivery_ref       text
);
ALTER TABLE admin_assist.ahelp_summary ADD COLUMN IF NOT EXISTS participants uuid[] NOT NULL DEFAULT '{}';
CREATE INDEX IF NOT EXISTS ahelp_summary_ticket_idx ON admin_assist.ahelp_summary (ticket_id);
CREATE INDEX IF NOT EXISTS ahelp_summary_delivered_idx ON admin_assist.ahelp_summary (delivered_at);

ALTER TABLE admin_assist.ahelp_summary ALTER COLUMN ticket_id DROP NOT NULL;
ALTER TABLE admin_assist.ahelp_summary ADD COLUMN IF NOT EXISTS owner_user_id uuid;
ALTER TABLE admin_assist.ahelp_summary ADD COLUMN IF NOT EXISTS server_id integer;
ALTER TABLE admin_assist.ahelp_summary ADD COLUMN IF NOT EXISTS logs_round_id integer;
ALTER TABLE admin_assist.ahelp_summary ADD COLUMN IF NOT EXISTS window_from timestamptz;
ALTER TABLE admin_assist.ahelp_summary ADD COLUMN IF NOT EXISTS window_to timestamptz;
ALTER TABLE admin_assist.ahelp_summary ADD COLUMN IF NOT EXISTS input_until timestamptz;
ALTER TABLE admin_assist.ahelp_summary ADD COLUMN IF NOT EXISTS fields jsonb NOT NULL DEFAULT '{}';
CREATE INDEX IF NOT EXISTS ahelp_summary_owner_idx ON admin_assist.ahelp_summary (owner_user_id, round_id);

CREATE TABLE IF NOT EXISTS admin_assist.ahelp_briefing_job (
    job_id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    request_id    integer UNIQUE,
    owner_user_id uuid NOT NULL,
    round_id      integer,
    server_id     integer,
    trigger       text NOT NULL,
    state         text NOT NULL,
    detail        text NOT NULL DEFAULT '',
    kind          text,
    summary_id    bigint REFERENCES admin_assist.ahelp_summary ON DELETE SET NULL,
    created_at    timestamptz NOT NULL DEFAULT now(),
    updated_at    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ahelp_briefing_job_updated_idx ON admin_assist.ahelp_briefing_job (updated_at);

CREATE TABLE IF NOT EXISTS admin_assist.ahelp_run (
    run_id     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    job_id     bigint REFERENCES admin_assist.ahelp_briefing_job ON DELETE CASCADE,
    summary_id bigint REFERENCES admin_assist.ahelp_summary ON DELETE CASCADE,
    at         timestamptz NOT NULL DEFAULT now(),
    route      jsonb NOT NULL DEFAULT '{}',
    prompts    jsonb NOT NULL DEFAULT '[]',
    roster     jsonb,
    audit      jsonb NOT NULL DEFAULT '[]'
);
CREATE INDEX IF NOT EXISTS ahelp_run_summary_idx ON admin_assist.ahelp_run (summary_id);

CREATE TABLE IF NOT EXISTS admin_assist.draft_use (
    request_id    integer PRIMARY KEY,
    summary_id    bigint NOT NULL REFERENCES admin_assist.ahelp_summary ON DELETE CASCADE,
    admin_user_id uuid NOT NULL,
    inserted_at   timestamptz NOT NULL,
    draft         text NOT NULL,
    message_id    bigint,
    sent_text     text,
    distance      integer
);

CREATE TABLE IF NOT EXISTS admin_assist.knowledge_entry (
    entry_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    kind       text NOT NULL CHECK (kind IN ('faq', 'issue')),
    question   text NOT NULL,
    answer     text NOT NULL DEFAULT '',
    tags       text[] NOT NULL DEFAULT '{}',
    checked    boolean NOT NULL DEFAULT false,
    unsure     boolean NOT NULL DEFAULT false,
    deleted    boolean NOT NULL DEFAULT false,
    saved_by   uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS admin_assist.proposal (
    proposal_id     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    server_id       integer,
    round_id        integer,
    owner_user_id   uuid NOT NULL,
    admin_user_id   uuid,
    last_message_id bigint NOT NULL,
    kind            text NOT NULL CHECK (kind IN ('none', 'faq', 'issue', 'testcase')),
    question        text NOT NULL DEFAULT '',
    answer          text NOT NULL DEFAULT '',
    tags            text[] NOT NULL DEFAULT '{}',
    unsure          boolean NOT NULL DEFAULT false,
    updates         bigint REFERENCES admin_assist.knowledge_entry ON DELETE SET NULL,
    report          jsonb,
    state           text NOT NULL DEFAULT 'new',
    decided_by      uuid,
    created_at      timestamptz NOT NULL DEFAULT now(),
    updated_at      timestamptz NOT NULL DEFAULT now(),
    UNIQUE (owner_user_id, last_message_id, kind)
);
CREATE INDEX IF NOT EXISTS proposal_updated_idx ON admin_assist.proposal (updated_at);

CREATE TABLE IF NOT EXISTS admin_assist.bug_report (
    report_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    proposal_id bigint REFERENCES admin_assist.proposal ON DELETE SET NULL,
    server_id   integer,
    round_id    integer,
    build       text NOT NULL DEFAULT '',
    title       text NOT NULL,
    body        text NOT NULL,
    log_ids     integer[] NOT NULL DEFAULT '{}',
    sent_by     uuid,
    state       text NOT NULL DEFAULT 'new',
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS admin_assist.replay_case (
    case_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    owner_user_id uuid NOT NULL,
    round_id      integer,
    message_id    bigint NOT NULL,
    expected      text NOT NULL DEFAULT '',
    reason        text NOT NULL,
    created_at    timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS admin_assist.ahelp_ask (
    ask_id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    request_id    integer UNIQUE,
    server_id     integer,
    round_id      integer,
    owner_user_id uuid,
    summary_id    bigint REFERENCES admin_assist.ahelp_summary ON DELETE CASCADE,
    admin_user_id uuid NOT NULL,
    question      text NOT NULL,
    state         text NOT NULL,
    detail        text NOT NULL DEFAULT '',
    answer        text NOT NULL DEFAULT '',
    sources       jsonb NOT NULL DEFAULT '[]',
    steps         jsonb NOT NULL DEFAULT '[]',
    audit         jsonb NOT NULL DEFAULT '[]',
    cost_rub      numeric(12, 6) NOT NULL DEFAULT 0,
    created_at    timestamptz NOT NULL DEFAULT now(),
    updated_at    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ahelp_ask_updated_idx ON admin_assist.ahelp_ask (updated_at);
CREATE INDEX IF NOT EXISTS ahelp_ask_summary_idx ON admin_assist.ahelp_ask (summary_id);

CREATE TABLE IF NOT EXISTS admin_assist.mcp_token (
    token_id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    token_hash    bytea NOT NULL UNIQUE,
    admin_user_id uuid NOT NULL,
    label         text NOT NULL DEFAULT '',
    revoked       boolean NOT NULL DEFAULT false,
    created_at    timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS admin_assist.mcp_call (
    call_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    at            timestamptz NOT NULL DEFAULT now(),
    token_id      bigint NOT NULL REFERENCES admin_assist.mcp_token,
    admin_user_id uuid NOT NULL,
    tool          text NOT NULL,
    args          jsonb NOT NULL,
    ok            boolean NOT NULL,
    size          integer NOT NULL
);
CREATE INDEX IF NOT EXISTS mcp_call_at_idx ON admin_assist.mcp_call (at);

CREATE TABLE IF NOT EXISTS admin_assist.summary_feedback (
    summary_id bigint NOT NULL REFERENCES admin_assist.ahelp_summary ON DELETE CASCADE,
    voter      text NOT NULL,
    vote       smallint NOT NULL CHECK (vote IN (-1, 1)),
    at         timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (summary_id, voter)
);

SELECT format('GRANT USAGE ON SCHEMA admin_assist TO %I', :'game_role') \gexec
SELECT format('GRANT SELECT ON admin_assist.ahelp_summary, admin_assist.ahelp_ticket, admin_assist.ahelp_briefing_job, admin_assist.ahelp_ask, admin_assist.proposal, admin_assist.knowledge_entry, admin_assist.bug_report TO %I', :'game_role') \gexec

RESET ROLE;

COMMIT;
