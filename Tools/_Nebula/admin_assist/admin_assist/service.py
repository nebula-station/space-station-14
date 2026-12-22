from __future__ import annotations

import asyncio
import logging
from collections.abc import Awaitable, Callable, Mapping
from dataclasses import asdict, replace
from datetime import datetime, timedelta, timezone
from uuid import UUID

import asyncpg
import httpx

from . import conversation as conversations
from . import jobs, proposals
from .agent import AgentFailed, Inbox
from .config import Config
from .context import record_scope
from .conversation import PLAYER, PREVIOUS_ROUND_TAIL, Conversation, Episode, message_of
from .db import GameDb
from .delivery import Delivery, SummaryPost
from .detector import finished_typing
from .ingest import AhelpIngest
from .jobs import Job
from .kidmesh import KidMeshError
from .knowledge import Knowledge
from .knowledge.sources import file_cards
from .modelwatch import ModelWatch
from .notes import read_notes, read_playbooks
from .pipeline import Outcome, Pipeline, Prepared
from .policy import edit_distance
from .proposals import NEW, QUEUED, TESTCASE, Proposal, entry_card
from .roster import RoundState, fetch_round_state
from .router import BUG, COMPLAINTS, IDLE, QUESTIONS, URGENT, Chat, Route
from .store import Store
from .ticket import TicketMessage
from .tracker import Action, Ticket, Tracker

log = logging.getLogger(__name__)

GAME_VOTE_LOOKBACK = timedelta(days=7)
UNAVAILABLE_ALERT_EVERY = timedelta(minutes=10)
DETECTOR_MAX_MESSAGES = 20
REQUEST_CLOSE = 1
REQUEST_BRIEFING = 2
REQUEST_CLAIM = 3
REQUEST_RELEASE = 4
REQUEST_DRAFT = 5
REQUEST_HINT = 6
REQUEST_STOP = 7
REQUEST_EVENT_BRIEF = 8
REQUEST_PROPOSAL_SAVE = 9
REQUEST_PROPOSAL_SKIP = 10
REQUEST_ENTRY_CHECK = 11
REQUEST_ENTRY_DELETE = 12
REQUEST_REPORT_DONE = 13
REQUEST_ASK = 14
REQUEST_ASSIST = 15
REQUEST_PROPOSAL_DROP = 16
REQUEST_TESTCASE_SAVE = 17
REQUEST_TESTCASE_DROP = 18
DECISIONS = (
    REQUEST_PROPOSAL_SAVE, REQUEST_PROPOSAL_SKIP, REQUEST_PROPOSAL_DROP, REQUEST_TESTCASE_SAVE, REQUEST_TESTCASE_DROP,
    REQUEST_ENTRY_CHECK, REQUEST_ENTRY_DELETE, REQUEST_REPORT_DONE,
)  # fmt: skip
URGENT_HOLD = timedelta(minutes=5)
KNOWN_BUG = "known_bug"
BRIEFING_REQUEST_MAX_AGE = timedelta(minutes=2)
EVENT_BRIEF_LOOKBACK = timedelta(hours=12)
DRAFT_WINDOW = timedelta(minutes=5)
STEP_CHARS = 160
MAX_STEPS_SHOWN = 6
STEPS_CHARS = 480
EARLIER_CHARS = 24
TYPING_POLL_S = 0.5
FOLLOWUP_NOTE = "Обновлено само: игрок дописал после разбора"
UNAVAILABLE_TEXT = "Разборы A-Help временно недоступны: модель не отвечает. Тикеты приходят как обычно, читайте их сами."


def utcnow() -> datetime:
    return datetime.now(timezone.utc)


def shown_steps(steps: list[str]) -> str:
    kept: list[str] = []
    for step in reversed(steps[-MAX_STEPS_SHOWN:]):
        if kept and sum(len(s) + 1 for s in kept) + len(step) > STEPS_CHARS - EARLIER_CHARS:
            break
        kept.append(step)
    earlier = len(steps) - len(kept)
    return "\n".join([*([f"… ранее шагов: {earlier}"] if earlier else []), *reversed(kept)])


class Service:
    def __init__(
        self,
        config: Config,
        game: GameDb,
        store: Store,
        llm: Chat,
        delivery: Delivery,
        http: httpx.AsyncClient,
        *,
        rules: str,
        watch: ModelWatch | None = None,
        now: Callable[[], datetime] = utcnow,
        sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
        pipeline: Pipeline | None = None,
    ) -> None:
        self._config = config
        self._game = game
        self._store = store
        self._llm = llm
        self._delivery = delivery
        self._http = http
        self._watch = watch
        self._now = now
        self._sleep = sleep
        self._pipeline = pipeline or Pipeline(
            config, game, llm, rules=rules, notes=read_notes(), playbooks=read_playbooks()
        )
        self._tracker = Tracker(config)
        self._ahelp: AhelpIngest | None = None
        self._scope: int | None = None
        self._server_id: int | None = None
        self._gate = asyncio.Semaphore(config.max_parallel_calls)
        self._tasks: set[asyncio.Task] = set()
        self._names: dict[UUID, str] = {}
        self._unavailable_alert_at: datetime | None = None
        self._request_cursor = 0
        self._requests_off = False
        self._jobs: dict[UUID, Job] = {}
        self._follow: dict[UUID, tuple[datetime, int, Job]] = {}
        self._urgent_until: datetime | None = None
        self._proposed: dict[UUID, int] = {}

    async def set_knowledge(self, kb: Knowledge) -> None:
        self._pipeline.kb = kb
        await self.reload_entries()

    async def reload_entries(self) -> None:
        if self._pipeline.kb is not None:
            self._pipeline.kb.set_extra([*file_cards(), *(entry_card(r) for r in await self._store.knowledge())])

    async def start(self) -> None:
        cfg = self._config
        server_id = None
        if cfg.server_name:
            server_id = await self._game.server_id(cfg.server_name)
            if server_id is None:
                log.warning("no server named %r in the database yet (adminlogs.server_name): reading every server", cfg.server_name)
        self._scope = await record_scope(self._game, cfg)
        self._server_id = server_id
        self._pipeline.scope_server_id = self._scope
        self._pipeline.server_id = server_id
        self._ahelp = AhelpIngest(self._game, self._store, server_id=server_id)
        await self._ahelp.start()
        self._tracker.restore(await self._store.open_tickets(self._now() - timedelta(seconds=cfg.ticket_gap_s), server_id=server_id))
        await self._restore_jobs()
        await self._store.fail_open_asks(server_id, jobs.RESTARTED)
        await self.requests_tick()
        log.info("started: %s open tickets restored, A-Help cursor at %s", len(self._tracker.tickets), self._ahelp.position)

    async def _restore_jobs(self) -> None:
        now = self._now()
        for row in await self._store.unfinished_jobs(self._server_id):
            if row["trigger"] == jobs.MANUAL and now - row["created_at"] <= BRIEFING_REQUEST_MAX_AGE and row["owner_user_id"] not in self._jobs:
                self._launch(
                    Job(row["job_id"], row["owner_user_id"], row["round_id"], row["server_id"], row["trigger"], row["created_at"], row["request_id"])
                )
            else:
                await self._store.set_job(row["job_id"], jobs.FAILED, jobs.RESTARTED)

    async def run(self) -> None:
        await self.start()
        cfg = self._config
        loops = [
            self._loop("ahelp", self.ahelp_tick, cfg.poll_s),
            self._loop("feedback", self.feedback_tick, cfg.feedback_poll_s),
        ]
        if cfg.proposals:
            loops.append(self._loop("proposals", self.proposals_tick, cfg.proposals_poll_s))
        if self._watch is not None:
            loops.append(self._loop("catalog", self._watch.check, cfg.catalog_poll_s))
        await asyncio.gather(*loops)

    @staticmethod
    async def _loop(name: str, tick: Callable[[], Awaitable[None]], interval: float) -> None:
        while True:
            try:
                await tick()
            except Exception:
                log.exception("%s loop: tick failed", name)
                await asyncio.sleep(max(interval, 5.0))
            else:
                await asyncio.sleep(interval)

    async def drain(self) -> None:
        while self._tasks:
            await asyncio.gather(*list(self._tasks), return_exceptions=True)

    def _spawn(self, coro: Awaitable[None]) -> asyncio.Task:
        task = asyncio.ensure_future(coro)
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)
        return task

    async def ahelp_tick(self) -> None:
        rows = await self._ahelp.poll()
        if rows:
            changed: dict[int, Ticket] = {}
            for row in rows:
                ticket = self._tracker.observe(row)
                changed[id(ticket)] = ticket
                if not row["sender_is_admin"] and row["sender_user_id"] == row["ticket_owner_user_id"]:
                    self._names[row["ticket_owner_user_id"]] = row["sender_name"]
            await self._store.save_tickets(changed.values(), cursor=(self._ahelp.cursor, self._ahelp.position))
        await self.requests_tick()
        for row in rows:
            await self._seen(row)

        for action in self._tracker.due(self._now()):
            if action.ticket.busy:
                continue
            action.ticket.busy = True
            self._spawn(self._act(action))

    async def _seen(self, row: Mapping) -> None:
        owner = row["ticket_owner_user_id"]
        if row["sender_is_admin"]:
            if not row["admin_only"]:
                await self._match_draft(row)
            return
        if row["sender_user_id"] != owner or owner not in self._follow or owner in self._jobs:
            return
        until, through, previous = self._follow[owner]
        if row["sent_at"] > until:
            del self._follow[owner]
        elif row["ahelp_message_id"] > through:
            del self._follow[owner]
            await self._start_job(owner, row["round_id"], jobs.FOLLOWUP, row["sent_at"], server_id=previous.server_id)

    async def _match_draft(self, row: Mapping) -> None:
        for draft in await self._store.open_drafts(row["sent_at"] - DRAFT_WINDOW):
            same = draft["admin_user_id"] == row["sender_user_id"] and draft["owner_user_id"] == row["ticket_owner_user_id"]
            if same and draft["inserted_at"] <= row["sent_at"]:
                distance = edit_distance(draft["draft"], row["text"])
                await self._store.draft_sent(draft["request_id"], row["ahelp_message_id"], row["text"], distance)
                if distance * 2 > max(len(draft["draft"]), len(row["text"])):
                    await self._test_case(
                        owner=row["ticket_owner_user_id"], round_id=row["round_id"], server_id=row["server_id"], cut=draft["through_message_id"],
                        reason="админ переписал черновик больше чем наполовину", expected=row["text"],
                    )  # fmt: skip
                return

    async def _test_case(
        self, *, owner: UUID, round_id: int | None, server_id: int | None, cut: int, reason: str, expected: str = ""
    ) -> None:
        found = Proposal(TESTCASE, reason, expected[:600])
        await self._store.add_proposal(
            found, owner=owner, round_id=round_id, server_id=server_id, admin=None, last_message_id=cut, state=QUEUED
        )

    async def requests_tick(self) -> None:
        if self._requests_off:
            return
        now = self._now()
        first = self._request_cursor == 0
        since = now - (EVENT_BRIEF_LOOKBACK if first else timedelta(seconds=self._config.ticket_gap_s))
        try:
            rows = await self._game.ticket_requests_after(self._request_cursor, since, server_id=self._server_id, limit=2000)
        except (asyncpg.UndefinedTableError, asyncpg.UndefinedColumnError):
            log.warning("the game's ahelp_ticket_request table is missing or old (an older game build): briefings on request do nothing")
            self._requests_off = True
            return
        handled = await self._store.last_request(self._server_id) if first and rows else 0
        asked = await self._store.last_ask_request(self._server_id) if first and rows else 0
        for row in rows:
            self._request_cursor = row["ahelp_ticket_request_id"]
            owner, round_id, at, kind = row["ticket_owner_user_id"], row["round_id"], row["requested_at"], row["kind"]
            if kind == REQUEST_EVENT_BRIEF:
                self._pipeline.event_briefs[round_id] = (row["text"] or "").strip()[:1000]
            elif kind == REQUEST_DRAFT and row["summary_id"] is not None:
                await self._store.draft_inserted(
                    row["ahelp_ticket_request_id"], row["summary_id"], row["admin_user_id"], at, row["text"] or ""
                )
            elif kind == REQUEST_BRIEFING and row["ahelp_ticket_request_id"] > handled:
                if now - at <= BRIEFING_REQUEST_MAX_AGE:
                    await self._request_job(row)
                elif now - at <= timedelta(seconds=self._config.ticket_gap_s):
                    await self._store.add_job(
                        owner, round_id, row["server_id"], jobs.MANUAL, jobs.FAILED,
                        request_id=row["ahelp_ticket_request_id"], detail=jobs.RESTARTED,
                    )  # fmt: skip
            elif kind in (REQUEST_ASK, REQUEST_ASSIST):
                if row["ahelp_ticket_request_id"] > asked and now - at <= BRIEFING_REQUEST_MAX_AGE and row["text"]:
                    await self._start_ask(row)
            elif kind in DECISIONS:
                await self._decide(row)
            elif kind in (REQUEST_HINT, REQUEST_STOP) and (job := self._jobs.get(owner)) is not None:
                if kind == REQUEST_STOP:
                    job.stopped = True
                elif row["text"]:
                    job.hints.append(row["text"][:300])

    async def _decide(self, row: Mapping) -> None:
        target, admin, kind = row["summary_id"], row["admin_user_id"], row["kind"]
        if target is None:
            return
        if kind in (REQUEST_PROPOSAL_SAVE, REQUEST_TESTCASE_SAVE):
            testcase = kind == REQUEST_TESTCASE_SAVE
            if await self._store.save_proposal(target, admin, row["text"], build=self._config.build, testcase=testcase) is None:
                return
        elif kind in (REQUEST_PROPOSAL_DROP, REQUEST_TESTCASE_DROP):
            await self._store.drop_proposal(target, admin, testcase=kind == REQUEST_TESTCASE_DROP)
            return
        elif kind == REQUEST_PROPOSAL_SKIP:
            await self._store.skip_proposal(target, admin)
            return
        elif kind == REQUEST_REPORT_DONE:
            await self._store.close_report(target)
            return
        else:
            await self._store.check_entry(target, admin, delete=kind == REQUEST_ENTRY_DELETE)
        await self.reload_entries()

    async def _start_ask(self, row: Mapping) -> None:
        ticket = row["kind"] == REQUEST_ASK and row["summary_id"] is not None
        ask_id = await self._store.add_ask(
            request_id=row["ahelp_ticket_request_id"], server_id=row["server_id"], round_id=row["round_id"],
            owner=row["ticket_owner_user_id"] if ticket else None, summary_id=row["summary_id"] if ticket else None,
            admin=row["admin_user_id"], question=row["text"][:600],
        )  # fmt: skip
        if ask_id is not None:
            self._spawn(self._ask(ask_id, row, ticket))

    async def _ask(self, ask_id: int, row: Mapping, ticket: bool) -> None:
        async def progress(text: str) -> None:
            await self._store.set_ask(ask_id, "generating", text)

        try:
            flags = await self._game.admin_flags(row["admin_user_id"])
            if "ADMINHELP" not in flags:
                await self._store.set_ask(ask_id, "failed", "Нет прав на A-Help")
                return
            async with self._gate:
                roster = await self._roster()
                question = row["text"][:600]
                summary = await self._store.summary(row["summary_id"]) if ticket else None
                if summary is not None:
                    owner, round_id = summary["owner_user_id"], summary["round_id"]
                    rows = await self._rows(owner, round_id) or await self._game.ahelp_messages(owner, round_id)
                    prepared = await self._pipeline.prepare(owner, round_id, rows, roster=roster)
                    steps = "; ".join(str(s.get("text", "")) for s in (summary["fields"] or {}).get("steps", ()))
                    answer, audit = await self._pipeline.ask(
                        question, flags, prepared=prepared, previous=f"{summary['text']}\nПроверено: {steps}" if steps else summary["text"],
                        history=await self._store.asked(summary["summary_id"]), progress=progress,
                    )  # fmt: skip
                else:
                    answer, audit = await self._pipeline.ask(
                        question, flags, round_id=row["round_id"], roster=roster, owner=row["admin_user_id"], progress=progress
                    )
            await self._store.set_ask(
                ask_id, "done", answer=answer.text, sources=[asdict(s) for s in answer.sources], steps=[asdict(s) for s in answer.steps],
                audit=list(audit), cost_rub=answer.cost_rub,
            )  # fmt: skip
        except (KidMeshError, AgentFailed) as e:
            log.warning("ask %s: %s", ask_id, e)
            await self._store.set_ask(ask_id, "failed", jobs.NO_MODEL)
        except Exception:
            log.exception("ask %s failed", ask_id)
            await self._store.set_ask(ask_id, "failed", jobs.BROKEN)

    async def proposals_tick(self) -> None:
        now = self._now()
        if self._urgent_until is not None and now < self._urgent_until:
            return
        quiet = timedelta(seconds=self._config.proposals_quiet_s)
        for ticket in self._tracker.tickets:
            if ticket.first_staff_reply_at is None or ticket.owner in self._jobs or self._proposed.get(ticket.owner) == ticket.last_message_id:
                continue
            rows = await self._game.ahelp_messages(ticket.owner, ticket.round_id, server_id=ticket.server_id)
            conversation = conversations.build(ticket.owner, ticket.round_id, rows)
            current = conversation.current
            failed = False
            for episode in proposals.finished(conversation, now, quiet):
                try:
                    await self._propose(episode, ticket.owner, ticket.round_id, ticket.server_id)
                except KidMeshError as e:
                    log.info("proposal drafter unavailable: %s", e)
                    failed = True
            if current is not None and now - current.messages[-1].at >= quiet and not failed:
                self._proposed[ticket.owner] = ticket.last_message_id

    async def propose(self, episode: Episode, owner: UUID, round_id: int | None, server_id: int | None, *, state: str = NEW) -> Proposal | None:
        try:
            return await self._propose(episode, owner, round_id, server_id, state=state)
        except KidMeshError as e:
            log.info("proposal drafter unavailable: %s", e)
            return None

    async def _propose(self, episode: Episode, owner: UUID, round_id: int | None, server_id: int | None, *, state: str = NEW) -> Proposal | None:
        last = episode.messages[-1].id
        if await self._store.proposal_seen(owner, episode.messages[0].id, last):
            return None
        found = await proposals.draft(self._llm, episode, self._pipeline.kb, lambda at: f"{at:%H:%M:%S}")
        await self._store.add_proposal(
            found, owner=owner, round_id=round_id, server_id=server_id, admin=proposals.answered_by(episode), last_message_id=last,
            state=state if found.kind != "none" else "dropped",
        )  # fmt: skip
        return found

    async def _request_job(self, row: Mapping) -> None:
        owner = row["ticket_owner_user_id"]
        running = self._jobs.get(owner)
        if running is not None and running.round_id == row["round_id"]:
            log.info("briefing asked for by hand while one is being made for %s", owner)
            return
        await self._start_job(
            owner, row["round_id"], jobs.MANUAL, row["requested_at"], server_id=row["server_id"],
            request_id=row["ahelp_ticket_request_id"], player_typing=row["player_typing"],
        )  # fmt: skip

    async def _start_job(
        self, owner: UUID, round_id: int | None, trigger: str, at: datetime, *,
        server_id: int | None, request_id: int | None = None, player_typing: bool = False,
    ) -> Job | None:  # fmt: skip
        job_id = await self._store.add_job(owner, round_id, server_id, trigger, jobs.QUEUED, request_id=request_id)
        if job_id is None:
            return None
        return self._launch(Job(job_id, owner, round_id, server_id, trigger, at, request_id, player_typing))

    def _launch(self, job: Job) -> Job:
        self._jobs[job.owner] = job
        self._follow.pop(job.owner, None)
        job.task = self._spawn(self._work(job))
        return job

    async def _state(self, job: Job, state: str, detail: str = "", *, kind: str | None = None, summary_id: int | None = None) -> None:
        job.state = state
        try:
            await self._store.set_job(job.job_id, state, detail, kind=kind, summary_id=summary_id)
        except asyncpg.PostgresError as e:
            log.warning("job %s: could not store state %s: %s", job.job_id, state, e)

    async def _work(self, job: Job) -> None:
        try:
            await self._wait_for_typing(job)
            async with self._gate:
                await self._state(job, jobs.GENERATING)
                await self._brief(job)
        except KidMeshError as e:
            log.warning("job %s: %s", job.job_id, e)
            await self._state(job, jobs.FAILED, jobs.NO_MODEL)
            await self._alert_unavailable()
        except AgentFailed:
            await self._state(job, jobs.FAILED, jobs.STOPPED)
        except Exception:
            log.exception("job %s failed", job.job_id)
            await self._state(job, jobs.FAILED, jobs.BROKEN)
        finally:
            if self._jobs.get(job.owner) is job:
                del self._jobs[job.owner]

    async def _rows(self, owner: UUID, round_id: int | None) -> list[Mapping]:
        return await self._game.conversation(
            owner, round_id, server_id=self._server_id, tail_since=self._now() - PREVIOUS_ROUND_TAIL
        )

    async def _wait_for_typing(self, job: Job) -> None:
        cfg = self._config
        rows = await self._rows(job.owner, job.round_id)
        last = next((r for r in reversed(rows) if not r["sender_is_admin"]), None)
        fresh = last is not None and (self._now() - last["sent_at"]).total_seconds() < cfg.typing_settle_s
        if not (job.player_typing or fresh):
            return
        await self._state(job, jobs.WAITING)
        deadline = self._now() + timedelta(seconds=cfg.typing_wait_s)
        first_id = last["ahelp_message_id"] if last is not None else 0
        while self._now() < deadline and not job.stopped:
            await self._sleep(TYPING_POLL_S)
            rows = await self._rows(job.owner, job.round_id)
            last = next((r for r in reversed(rows) if not r["sender_is_admin"]), None)
            if last is None:
                continue
            settled = (self._now() - last["sent_at"]).total_seconds() >= cfg.typing_settle_s
            if settled and (not job.player_typing or last["ahelp_message_id"] > first_id):
                return

    async def _brief(self, job: Job) -> int | None:
        rows = await self._rows(job.owner, job.round_id)
        if not any(not r["sender_is_admin"] for r in rows):
            await self._state(job, jobs.EMPTY, jobs.ONLY_STAFF if rows else jobs.NOTHING)
            return None
        outcome, rows = await self._run(job, rows)
        return await self._save(job, outcome, rows)

    async def _roster(self) -> RoundState | None:
        return await fetch_round_state(self._config, self._http)

    async def _run(
        self, job: Job, rows: list[Mapping], *, prepared: Prepared | None = None, found: Route | None = None
    ) -> tuple[Outcome, list[Mapping]]:
        if prepared is None:
            previous = await self._store.last_briefing(job.owner, job.round_id, job.server_id)
            prepared = await self._pipeline.prepare(job.owner, job.round_id, rows, roster=await self._roster(), previous=previous)
        job.seen_through = prepared.conversation.last_id
        arrived: list[Mapping] = []

        steps: list[str] = []

        async def progress(text: str) -> None:
            steps.append(text if len(text) <= STEP_CHARS else text[: STEP_CHARS - 1] + "…")
            await self._state(job, jobs.GENERATING, shown_steps(steps))

        async def inbox() -> Inbox:
            hints, job.hints = tuple(job.hints), []
            fresh = [r for r in await self._rows(job.owner, job.round_id) if r["ahelp_message_id"] > job.seen_through]
            arrived.extend(fresh)
            if fresh:
                job.seen_through = max(r["ahelp_message_id"] for r in fresh)
            messages = tuple(m for m in (message_of(r) for r in fresh) if m.source == PLAYER)
            return Inbox(messages, hints, job.stopped)

        outcome = await self._pipeline.run(
            prepared, rows, found=found, background=job.trigger == jobs.AUTO, progress=progress, inbox=inbox
        )
        return outcome, [*rows, *arrived]

    async def _save(self, job: Job, outcome: Outcome, rows: list[Mapping]) -> int:
        briefing = outcome.briefing
        if job.trigger == jobs.FOLLOWUP:
            briefing = replace(briefing, note=FOLLOWUP_NOTE)
        conversation: Conversation = outcome.prepared.conversation
        through = max(r["ahelp_message_id"] for r in rows)
        until = max(r["sent_at"] for r in rows)
        focus = conversation.focus or conversation.messages
        ticket = self._tracker.get(job.owner, job.round_id)
        if ticket is not None:
            ticket.summaries += 1
            ticket.priority = briefing.priority
            ticket.handled_through_id = through
            ticket.failures, ticket.retry_at, ticket.detector_calls = 0, None, 0
        summary_id = await self._store.add_summary(
            briefing, owner=job.owner, round_id=job.round_id, server_id=job.server_id, trigger=job.trigger,
            through_message_id=through, logs_round_id=outcome.prepared.focus_round,
            window=(focus[0].at, focus[-1].at), input_until=until,
            participants=[p.user_id for p in outcome.prepared.ctx.participants if p.user_id is not None], ticket=ticket,
        )  # fmt: skip
        if briefing.kind == URGENT:
            self._urgent_until = self._now() + URGENT_HOLD
        await self._state(job, jobs.DONE, kind=briefing.kind, summary_id=summary_id)
        await self._store_run(job, summary_id, outcome, briefing)
        if job.trigger == jobs.MANUAL:
            self._follow[job.owner] = (self._now() + timedelta(seconds=self._config.followup_s), through, job)
        log.info(
            "briefing %s for %s (%s, %s, %s attempt(s), %s, ~%.4f ₽)%s",
            summary_id, job.owner, job.trigger, briefing.kind, briefing.attempts, briefing.model, briefing.cost_rub + outcome.route.cost_rub,
            " UNRELIABLE: " + "; ".join(briefing.problems) if briefing.unreliable else "",
        )  # fmt: skip
        ctx = outcome.prepared.ctx
        post = SummaryPost(await self._owner_name(job.owner), ctx.round.number, briefing, ctx.messages, ticket.summaries if ticket else 1)
        ref = await self._delivery.summary(post)
        if ref is not None:
            await self._store.mark_delivered(summary_id, ref)
        return summary_id

    async def _store_run(self, job: Job, summary_id: int | None, outcome: Outcome, briefing) -> None:
        roster = outcome.prepared.roster
        snapshot = None
        if roster is not None:
            snapshot = {**asdict(roster), "players": [{**asdict(p), "user_id": str(p.user_id)} for p in roster.players]}
        try:
            await self._store.add_run(
                job.job_id, summary_id, route=asdict(outcome.route), prompts=list(briefing.prompts), roster=snapshot, audit=list(outcome.audit)
            )
        except asyncpg.PostgresError as e:
            log.warning("job %s: could not store the run: %s", job.job_id, e)

    async def _act(self, action: Action) -> None:
        ticket = action.ticket
        try:
            async with self._gate:
                if action.kind == "detect":
                    ticket.detector_calls += 1
                    await self._detect(ticket)
                elif action.kind == "summarise":
                    await self._auto(ticket)
                elif action.kind == "give_up":
                    await self._give_up(ticket, action.trigger or "")
        except Exception as e:
            if isinstance(e, KidMeshError):
                log.warning("ticket %s: %s failed: %s", ticket.ticket_id, action.kind, e)
            else:
                log.exception("ticket %s: %s failed", ticket.ticket_id, action.kind)
            if action.kind == "summarise":
                Tracker.failed(ticket, self._now())
                await self._alert_unavailable()
            elif action.kind == "detect":
                ticket.detector_verdict = (ticket.last_player_message_id, False)
        finally:
            ticket.busy = False

    async def _auto(self, ticket: Ticket) -> None:
        mode = self._config.auto_mode
        if ticket.owner in self._jobs:
            return
        roster = await self._roster()
        staff = await self._game.staff_among([ticket.owner])
        live = roster.by_user().get(ticket.owner) if roster else None
        through = ticket.last_player_message_id
        if ticket.owner in staff or (live is not None and live.is_admin):
            ticket.handled_through_id = through
            return
        rows = await self._rows(ticket.owner, ticket.round_id)
        if not any(not r["sender_is_admin"] for r in rows):
            ticket.handled_through_id = through
            return
        previous = await self._store.last_briefing(ticket.owner, ticket.round_id, ticket.server_id)
        prepared = await self._pipeline.prepare(ticket.owner, ticket.round_id, rows, roster=roster, previous=previous)
        found = await self._pipeline.triage(prepared)
        if found.kind == URGENT:
            self._urgent_until = self._now() + URGENT_HOLD
        kind, detail = found.kind, found.open_item[:200]
        if found.kind == BUG and (issue := self._pipeline.known_issue(found)) is not None:
            kind, detail = KNOWN_BUG, f"{issue.title}. {issue.text}"[:200]
        job_id = await self._store.add_job(
            ticket.owner, ticket.round_id, ticket.server_id, jobs.AUTO, jobs.TRIAGED, detail=detail, kind=kind
        )
        full = (
            mode == "all"
            or (mode in ("prepare", "urgent") and found.kind in COMPLAINTS)
            or (mode == "prepare" and (found.kind == BUG or found.kind in QUESTIONS))
        )
        if not full or found.kind in IDLE or found.answered:
            ticket.handled_through_id = through
            ticket.failures, ticket.retry_at, ticket.detector_calls = 0, None, 0
            await self._store.save_tickets([ticket])
            return
        if ticket.owner in self._jobs:
            return
        job = Job(job_id, ticket.owner, ticket.round_id, ticket.server_id, jobs.AUTO, self._now())
        self._jobs[ticket.owner] = job
        try:
            await self._state(job, jobs.GENERATING, kind=found.kind)
            outcome, rows = await self._run(job, rows, prepared=prepared, found=found)
            await self._save(job, outcome, rows)
        except AgentFailed:
            if not job.stopped:
                await self._state(job, jobs.FAILED, jobs.NO_MODEL)
                raise
            await self._state(job, jobs.FAILED, jobs.STOPPED)
            ticket.handled_through_id = through
            ticket.failures, ticket.retry_at, ticket.detector_calls = 0, None, 0
            await self._store.save_tickets([ticket])
        except Exception:
            await self._state(job, jobs.FAILED, jobs.NO_MODEL)
            raise
        finally:
            if self._jobs.get(ticket.owner) is job:
                del self._jobs[ticket.owner]

    async def _detect(self, ticket: Ticket) -> None:
        rows = await self._game.ahelp_messages(ticket.owner, ticket.round_id, since=ticket.opened_at, server_id=ticket.server_id)
        rows = [r for r in rows if not r["sender_is_admin"]]
        if not rows:
            return
        last = rows[-1]
        messages = [TicketMessage(f"{r['sent_at']:%H:%M:%S}", r["sender_name"], r["text"]) for r in rows[-DETECTOR_MAX_MESSAGES:]]
        quiet = (self._now() - last["sent_at"]).total_seconds()
        done = await finished_typing(self._llm, messages, quiet)
        ticket.detector_verdict = (last["ahelp_message_id"], done)

    async def _give_up(self, ticket: Ticket, reason: str) -> None:
        log.warning("ticket %s: no briefing (%s)", ticket.ticket_id, reason)
        ticket.handled_through_id = ticket.last_player_message_id
        ticket.failures, ticket.retry_at, ticket.detector_calls = 0, None, 0
        await self._store.save_tickets([ticket])

    async def _alert_unavailable(self) -> None:
        now = self._now()
        if self._unavailable_alert_at is None or now - self._unavailable_alert_at >= UNAVAILABLE_ALERT_EVERY:
            self._unavailable_alert_at = now
            await self._delivery.alert(UNAVAILABLE_TEXT)

    async def _owner_name(self, owner: UUID) -> str:
        if owner not in self._names:
            known = await self._game.players([owner])
            self._names[owner] = known[owner]["last_seen_user_name"] if owner in known else str(owner)
        return self._names[owner]

    async def feedback_tick(self) -> None:
        game_votes = await self._game.briefing_votes_since(self._now() - GAME_VOTE_LOOKBACK)
        if added := await self._store.add_game_votes(game_votes):
            log.info("feedback: %s new in-game vote(s)", added)
            for row in await self._store.downvoted(self._now() - GAME_VOTE_LOOKBACK):
                await self._test_case(
                    owner=row["owner_user_id"], round_id=row["round_id"], server_id=row["server_id"], cut=row["through_message_id"],
                    reason="👎 разбору",
                )  # fmt: skip
