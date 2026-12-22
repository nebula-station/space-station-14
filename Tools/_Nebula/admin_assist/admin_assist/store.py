from __future__ import annotations

from collections.abc import Iterable, Sequence
from datetime import datetime
from uuid import UUID

import asyncpg

from .conversation import PreviousBriefing
from .proposals import NEW, TESTCASE, Proposal, edited, report_body
from .render import PROMPT_VERSION
from .result import Briefing
from .tracker import Ticket

GAME_VOTER_PREFIX = "ss14:"

_TICKET_COLUMNS = (
    "owner_user_id",
    "round_id",
    "server_id",
    "first_message_id",
    "last_message_id",
    "opened_at",
    "last_message_at",
    "opened_by_staff",
    "last_player_message_id",
    "last_player_message_at",
    "first_staff_reply_at",
    "handled_through_id",
    "summaries",
    "priority",
    "stuck_alert_at",
)


def _ticket_values(t: Ticket) -> tuple:
    return (
        t.owner, t.round_id, t.server_id, t.first_message_id, t.last_message_id, t.opened_at, t.last_message_at,
        t.opened_by_staff, t.last_player_message_id, t.last_player_message_at, t.first_staff_reply_at,
        t.handled_through_id, t.summaries, t.priority, t.stuck_alert_at,
    )  # fmt: skip


class Store:
    def __init__(self, pool: asyncpg.Pool) -> None:
        self._pool = pool


    async def cursor(self, name: str) -> tuple[int, int | None] | None:
        row = await self._pool.fetchrow("SELECT position, round_id FROM admin_assist.ingest_cursor WHERE name = $1", name)
        return (row["position"], row["round_id"]) if row else None

    async def set_cursor(self, name: str, position: int, round_id: int | None = None, *, conn=None) -> None:
        await (conn or self._pool).execute(
            """
            INSERT INTO admin_assist.ingest_cursor (name, position, round_id) VALUES ($1, $2, $3)
            ON CONFLICT (name) DO UPDATE SET position = $2, round_id = $3, updated_at = now()
            """,
            name,
            position,
            round_id,
        )


    async def save_tickets(self, tickets: Iterable[Ticket], *, cursor: tuple[str, int] | None = None) -> None:
        columns = ", ".join(_TICKET_COLUMNS)
        params = ", ".join(f"${n}" for n in range(1, len(_TICKET_COLUMNS) + 1))
        updates = ", ".join(f"{c} = EXCLUDED.{c}" for c in _TICKET_COLUMNS if c != "first_message_id")
        async with self._pool.acquire() as conn, conn.transaction():
            for ticket in tickets:
                ticket.ticket_id = await conn.fetchval(
                    f"""
                    INSERT INTO admin_assist.ahelp_ticket ({columns}) VALUES ({params})
                    ON CONFLICT (first_message_id) DO UPDATE SET {updates}
                    RETURNING ticket_id
                    """,
                    *_ticket_values(ticket),
                )
            if cursor is not None:
                await self.set_cursor(cursor[0], cursor[1], conn=conn)

    async def open_tickets(self, since: datetime, *, server_id: int | None = None) -> list[Ticket]:
        rows = await self._pool.fetch(
            f"SELECT ticket_id, {', '.join(_TICKET_COLUMNS)} FROM admin_assist.ahelp_ticket"
            " WHERE last_message_at >= $1 AND ($2::int IS NULL OR server_id = $2) ORDER BY first_message_id",
            since,
            server_id,
        )
        tickets = []
        for row in rows:
            data = dict(row)
            data["owner"] = data.pop("owner_user_id")
            tickets.append(Ticket(**data))
        return tickets


    async def check_schema(self) -> str | None:
        wanted = {
            "ahelp_summary": "fields", "ahelp_briefing_job": "kind", "ahelp_run": "audit", "draft_use": "distance",
            "knowledge_entry": "unsure", "proposal": "report", "bug_report": "log_ids", "replay_case": "expected", "ahelp_ask": "audit",
            "mcp_token": "token_hash", "mcp_call": "args",
        }  # fmt: skip
        rows = await self._pool.fetch(
            "SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = 'admin_assist'"
        )
        have = {(r["table_name"], r["column_name"]) for r in rows}
        missing = [t for t, c in wanted.items() if (t, c) not in have]
        return f"the admin_assist schema is old (no {', '.join(missing)}): run ops/admin_assist.sql" if missing else None

    async def add_job(
        self, owner: UUID, round_id: int | None, server_id: int | None, trigger: str, state: str,
        *, request_id: int | None = None, detail: str = "", kind: str | None = None,
    ) -> int | None:  # fmt: skip
        return await self._pool.fetchval(
            """
            INSERT INTO admin_assist.ahelp_briefing_job
                (request_id, owner_user_id, round_id, server_id, trigger, state, detail, kind)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (request_id) DO NOTHING
            RETURNING job_id
            """,
            request_id, owner, round_id, server_id, trigger, state, detail, kind,
        )  # fmt: skip

    async def set_job(
        self, job_id: int, state: str, detail: str = "", *, kind: str | None = None, summary_id: int | None = None
    ) -> None:
        await self._pool.execute(
            """
            UPDATE admin_assist.ahelp_briefing_job
            SET state = $2, detail = $3, kind = coalesce($4, kind), summary_id = coalesce($5, summary_id), updated_at = clock_timestamp()
            WHERE job_id = $1
            """,
            job_id, state, detail, kind, summary_id,
        )  # fmt: skip

    async def unfinished_jobs(self, server_id: int | None) -> list[asyncpg.Record]:
        return await self._pool.fetch(
            """
            SELECT * FROM admin_assist.ahelp_briefing_job
            WHERE state IN ('queued', 'waiting_typing', 'generating') AND ($1::int IS NULL OR server_id = $1)
            ORDER BY job_id
            """,
            server_id,
        )

    async def last_request(self, server_id: int | None) -> int:
        return await self._pool.fetchval(
            "SELECT coalesce(max(request_id), 0) FROM admin_assist.ahelp_briefing_job WHERE $1::int IS NULL OR server_id = $1",
            server_id,
        )

    async def add_summary(
        self,
        briefing: Briefing,
        *,
        owner: UUID,
        round_id: int | None,
        server_id: int | None,
        trigger: str,
        through_message_id: int,
        logs_round_id: int | None = None,
        window: tuple[datetime, datetime] | None = None,
        input_until: datetime | None = None,
        participants: Sequence[UUID] = (),
        ticket: Ticket | None = None,
    ) -> int:
        async with self._pool.acquire() as conn, conn.transaction():
            if ticket is not None and ticket.ticket_id is not None:
                await conn.execute(
                    "UPDATE admin_assist.ahelp_ticket SET handled_through_id = $2, summaries = $3, priority = $4 WHERE ticket_id = $1",
                    ticket.ticket_id, ticket.handled_through_id, ticket.summaries, ticket.priority,
                )  # fmt: skip
            return await conn.fetchval(
                """
                INSERT INTO admin_assist.ahelp_summary
                    (ticket_id, through_message_id, trigger, model, prompt_version, text, priority, kind,
                     unreliable, problems, round_id, citations, attempts, cost_rub, participants,
                     owner_user_id, server_id, logs_round_id, window_from, window_to, input_until, fields)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22)
                RETURNING summary_id
                """,
                ticket.ticket_id if ticket is not None else None,
                through_message_id,
                trigger,
                briefing.model,
                PROMPT_VERSION,
                briefing.text,
                briefing.priority,
                briefing.kind,
                briefing.unreliable,
                list(briefing.problems),
                round_id,
                {cite: list(ids) for cite, ids in briefing.citations.items()},
                briefing.attempts,
                briefing.cost_rub,
                list(participants),
                owner,
                server_id,
                logs_round_id,
                window[0] if window else None,
                window[1] if window else None,
                input_until,
                briefing.fields(),
            )

    async def add_run(self, job_id: int | None, summary_id: int | None, *, route: dict, prompts: list, roster: dict | None, audit: list) -> None:
        await self._pool.execute(
            "INSERT INTO admin_assist.ahelp_run (job_id, summary_id, route, prompts, roster, audit) VALUES ($1, $2, $3, $4, $5, $6)",
            job_id, summary_id, route, prompts, roster, audit,
        )  # fmt: skip

    async def last_briefing(self, owner: UUID, round_id: int | None, server_id: int | None) -> PreviousBriefing | None:
        row = await self._pool.fetchrow(
            """
            SELECT summary_id, through_message_id, text, fields FROM admin_assist.ahelp_summary
            WHERE owner_user_id = $1 AND round_id IS NOT DISTINCT FROM $2 AND ($3::int IS NULL OR server_id = $3)
            ORDER BY summary_id DESC LIMIT 1
            """,
            owner,
            round_id,
            server_id,
        )
        if row is None:
            return None
        trace = tuple(str(s.get("text", "")) for s in (row["fields"] or {}).get("steps", ()))
        return PreviousBriefing(row["summary_id"], row["through_message_id"], row["text"], trace)

    async def draft_inserted(self, request_id: int, summary_id: int, admin: UUID, at: datetime, draft: str) -> None:
        await self._pool.execute(
            """
            INSERT INTO admin_assist.draft_use (request_id, summary_id, admin_user_id, inserted_at, draft)
            SELECT $1, $2, $3, $4, $5 WHERE EXISTS (SELECT 1 FROM admin_assist.ahelp_summary WHERE summary_id = $2)
            ON CONFLICT DO NOTHING
            """,
            request_id, summary_id, admin, at, draft,
        )  # fmt: skip

    async def open_drafts(self, since: datetime) -> list[asyncpg.Record]:
        return await self._pool.fetch(
            """
            SELECT d.request_id, d.admin_user_id, d.inserted_at, d.draft, s.owner_user_id, s.through_message_id
            FROM admin_assist.draft_use d JOIN admin_assist.ahelp_summary s ON s.summary_id = d.summary_id
            WHERE d.message_id IS NULL AND d.inserted_at >= $1
            ORDER BY d.inserted_at DESC
            """,
            since,
        )

    async def draft_sent(self, request_id: int, message_id: int, text: str, distance: int) -> None:
        await self._pool.execute(
            "UPDATE admin_assist.draft_use SET message_id = $2, sent_text = $3, distance = $4 WHERE request_id = $1",
            request_id, message_id, text, distance,
        )  # fmt: skip

    async def knowledge(self) -> list[asyncpg.Record]:
        return await self._pool.fetch("SELECT * FROM admin_assist.knowledge_entry WHERE NOT deleted ORDER BY entry_id")

    async def proposal_seen(self, owner: UUID, first_message_id: int, last_message_id: int) -> bool:
        return await self._pool.fetchval(
            "SELECT EXISTS (SELECT 1 FROM admin_assist.proposal"
            " WHERE owner_user_id = $1 AND last_message_id BETWEEN $2 AND $3 AND kind <> 'testcase')",
            owner, first_message_id, last_message_id,
        )  # fmt: skip

    async def add_proposal(
        self, found: Proposal, *, owner: UUID, round_id: int | None, server_id: int | None, admin: UUID | None, last_message_id: int,
        state: str = NEW,
    ) -> int | None:  # fmt: skip
        return await self._pool.fetchval(
            """
            INSERT INTO admin_assist.proposal
                (server_id, round_id, owner_user_id, admin_user_id, last_message_id, kind, question, answer, tags, unsure, updates, report, state)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
            ON CONFLICT DO NOTHING
            RETURNING proposal_id
            """,
            server_id, round_id, owner, admin, last_message_id, found.kind, found.question, found.answer, list(found.tags), found.unsure,
            found.updates, found.report, state,
        )  # fmt: skip

    async def skip_proposal(self, proposal_id: int, admin: UUID) -> None:
        await self._pool.execute(
            "UPDATE admin_assist.proposal SET state = 'queued', decided_by = $2, updated_at = clock_timestamp()"
            " WHERE proposal_id = $1 AND state = 'new' AND kind IN ('faq', 'issue')",
            proposal_id, admin,
        )  # fmt: skip

    async def drop_proposal(self, proposal_id: int, admin: UUID, *, testcase: bool = False) -> None:
        await self._pool.execute(
            "UPDATE admin_assist.proposal SET state = 'dropped', decided_by = $2, updated_at = clock_timestamp()"
            " WHERE proposal_id = $1 AND state IN ('new', 'queued') AND (kind = 'testcase') = $3",
            proposal_id, admin, testcase,
        )  # fmt: skip

    async def save_proposal(
        self, proposal_id: int, admin: UUID, text: str | None, *, build: str, testcase: bool = False
    ) -> str | None:
        async with self._pool.acquire() as conn, conn.transaction():
            row = await conn.fetchrow(
                "SELECT * FROM admin_assist.proposal WHERE proposal_id = $1 AND state IN ('new', 'queued') FOR UPDATE", proposal_id
            )
            if row is None or row["kind"] == "none" or (row["kind"] == TESTCASE) != testcase:
                return None
            new = edited(row, text)
            if row["kind"] == TESTCASE:
                await conn.execute(
                    "INSERT INTO admin_assist.replay_case (owner_user_id, round_id, message_id, expected, reason) VALUES ($1, $2, $3, $4, $5)",
                    row["owner_user_id"], row["round_id"], row["last_message_id"], new["answer"], row["question"],
                )  # fmt: skip
            elif row["updates"] is not None:
                await conn.execute(
                    "UPDATE admin_assist.knowledge_entry SET question = $2, answer = $3, tags = $4, unsure = $5, checked = false,"
                    " saved_by = $6, updated_at = clock_timestamp() WHERE entry_id = $1",
                    row["updates"], new["question"], new["answer"], row["tags"], row["unsure"], admin,
                )  # fmt: skip
            else:
                await conn.execute(
                    "INSERT INTO admin_assist.knowledge_entry (kind, question, answer, tags, unsure, saved_by) VALUES ($1, $2, $3, $4, $5, $6)",
                    row["kind"], new["question"], new["answer"], row["tags"], row["unsure"], admin,
                )  # fmt: skip
            if row["report"]:
                citations = await conn.fetchval(
                    "SELECT citations FROM admin_assist.ahelp_summary WHERE owner_user_id = $1 AND round_id IS NOT DISTINCT FROM $2"
                    " AND server_id IS NOT DISTINCT FROM $3 AND through_message_id <= $4 ORDER BY summary_id DESC LIMIT 1",
                    row["owner_user_id"], row["round_id"], row["server_id"], row["last_message_id"],
                )  # fmt: skip
                logs = sorted({n for ids in (citations or {}).values() for n in ids})
                await conn.execute(
                    "INSERT INTO admin_assist.bug_report (proposal_id, server_id, round_id, build, title, body, log_ids, sent_by)"
                    " VALUES ($1, $2, $3, $4, $5, $6, $7, $8)",
                    proposal_id, row["server_id"], row["round_id"], build, row["report"]["title"], report_body(row["report"]), logs, admin,
                )  # fmt: skip
            await conn.execute(
                "UPDATE admin_assist.proposal SET state = 'saved', question = $2, answer = $3, decided_by = $4, updated_at = clock_timestamp()"
                " WHERE proposal_id = $1",
                proposal_id, new["question"], new["answer"], admin,
            )  # fmt: skip
            return row["kind"]

    async def check_entry(self, entry_id: int, admin: UUID, *, delete: bool = False) -> None:
        column = "deleted" if delete else "checked"
        await self._pool.execute(
            f"UPDATE admin_assist.knowledge_entry SET {column} = true, saved_by = $2, updated_at = clock_timestamp() WHERE entry_id = $1",
            entry_id, admin,
        )  # fmt: skip

    async def close_report(self, report_id: int) -> None:
        await self._pool.execute("UPDATE admin_assist.bug_report SET state = 'done' WHERE report_id = $1", report_id)

    async def summary(self, summary_id: int) -> asyncpg.Record | None:
        return await self._pool.fetchrow("SELECT * FROM admin_assist.ahelp_summary WHERE summary_id = $1", summary_id)

    async def downvoted(self, since: datetime) -> list[asyncpg.Record]:
        return await self._pool.fetch(
            """
            SELECT s.summary_id, s.owner_user_id, s.round_id, s.server_id, s.through_message_id
            FROM admin_assist.summary_feedback f JOIN admin_assist.ahelp_summary s ON s.summary_id = f.summary_id
            WHERE f.vote = -1 AND f.at >= $1 AND s.owner_user_id IS NOT NULL
            """,
            since,
        )

    async def add_ask(
        self, *, request_id: int, server_id: int | None, round_id: int | None, owner: UUID | None, summary_id: int | None, admin: UUID,
        question: str,
    ) -> int | None:  # fmt: skip
        return await self._pool.fetchval(
            """
            INSERT INTO admin_assist.ahelp_ask (request_id, server_id, round_id, owner_user_id, summary_id, admin_user_id, question, state)
            VALUES ($1, $2, $3, $4, $5, $6, $7, 'generating') ON CONFLICT (request_id) DO NOTHING RETURNING ask_id
            """,
            request_id, server_id, round_id, owner, summary_id, admin, question,
        )  # fmt: skip

    async def set_ask(self, ask_id: int, state: str, detail: str = "", **values) -> None:
        await self._pool.execute(
            """
            UPDATE admin_assist.ahelp_ask
            SET state = $2, detail = $3, answer = $4, sources = $5, steps = $6, audit = $7, cost_rub = $8, updated_at = clock_timestamp()
            WHERE ask_id = $1
            """,
            ask_id, state, detail, values.get("answer", ""), values.get("sources", []), values.get("steps", []), values.get("audit", []),
            values.get("cost_rub", 0.0),
        )  # fmt: skip

    async def asked(self, summary_id: int) -> list[tuple[str, str]]:
        rows = await self._pool.fetch(
            "SELECT question, answer FROM admin_assist.ahelp_ask WHERE summary_id = $1 AND state = 'done' ORDER BY ask_id", summary_id
        )
        return [(r["question"], r["answer"]) for r in rows]

    async def last_ask_request(self, server_id: int | None) -> int:
        return await self._pool.fetchval(
            "SELECT coalesce(max(request_id), 0) FROM admin_assist.ahelp_ask WHERE $1::int IS NULL OR server_id = $1", server_id
        )

    async def fail_open_asks(self, server_id: int | None, detail: str) -> None:
        await self._pool.execute(
            "UPDATE admin_assist.ahelp_ask SET state = 'failed', detail = $2, updated_at = clock_timestamp()"
            " WHERE state = 'generating' AND ($1::int IS NULL OR server_id = $1)",
            server_id, detail,
        )  # fmt: skip

    async def mark_delivered(self, summary_id: int, ref: str) -> None:
        await self._pool.execute(
            "UPDATE admin_assist.ahelp_summary SET delivered_at = now(), delivery_ref = $2 WHERE summary_id = $1",
            summary_id,
            ref,
        )

    async def add_game_votes(self, votes: Iterable[asyncpg.Record]) -> int:
        rows = [(v["summary_id"], f"{GAME_VOTER_PREFIX}{v['admin_user_id']}", v["vote"], v["voted_at"]) for v in votes]
        if not rows:
            return 0
        result = await self._pool.fetchval(
            """
            WITH v AS (SELECT * FROM unnest($1::bigint[], $2::text[], $3::smallint[], $4::timestamptz[])
                       AS v(summary_id, voter, vote, at)),
            ins AS (
                INSERT INTO admin_assist.summary_feedback (summary_id, voter, vote, at)
                SELECT v.summary_id, v.voter, v.vote, v.at FROM v
                JOIN admin_assist.ahelp_summary s ON s.summary_id = v.summary_id
                WHERE v.vote IN (-1, 1)
                ON CONFLICT (summary_id, voter) DO NOTHING
                RETURNING 1
            )
            SELECT count(*) FROM ins
            """,
            *map(list, zip(*rows)),
        )
        return int(result)

