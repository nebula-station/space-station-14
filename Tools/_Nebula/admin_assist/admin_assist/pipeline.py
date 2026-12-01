from __future__ import annotations

import asyncio
import logging
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path
from uuid import UUID

from . import agent, branches, conversation
from .agent import Answer, Limits, Progress, ReadInbox
from .branches import Task
from .config import Config
from .context import build_context
from .conversation import Conversation, PreviousBriefing
from .db import GameDb
from .knowledge import Card, Knowledge
from .knowledge.sources import ISSUE, RULE
from .live import LiveApi
from .names import names_of
from .notes import Playbook
from .recipes import recipe_for
from .render import safe
from .result import KIND_RU, Briefing
from .roster import RoundState
from .router import BUG, COMPLAINTS, IDLE, MECHANICS, QUESTIONS, REQUEST, RULES, Chat, Route, route
from .ticket import TicketContext
from .tools import ASK, Call, Toolbox, cap, describe

log = logging.getLogger(__name__)

SEED_CARDS = 6
KNOWN_ISSUE_COVERAGE = 0.4
PREVIOUS_CHARS = 900


@dataclass(frozen=True)
class Prepared:
    conversation: Conversation
    ctx: TicketContext
    roster: RoundState | None
    focus_round: int | None
    zero: datetime | None = None


@dataclass(frozen=True)
class Outcome:
    prepared: Prepared
    route: Route
    briefing: Briefing
    audit: tuple[dict, ...] = ()


class Pipeline:
    def __init__(
        self,
        config: Config,
        game: GameDb,
        llm: Chat,
        *,
        rules: str,
        kb: Knowledge | None = None,
        notes: str = "",
        playbooks: Mapping[str, Playbook] | None = None,
        scope_server_id: int | None = None,
        server_id: int | None = None,
        source_dir: Path | None = None,
        live: LiveApi | None = None,
    ) -> None:
        self.config = config
        self.game = game
        self.llm = llm
        self.rules = rules
        self.kb = kb
        self.notes = notes
        self.playbooks = dict(playbooks or {})
        self.scope_server_id = scope_server_id
        self.server_id = server_id
        self.source_dir = source_dir
        self.live = live if live is not None and live.enabled else None
        self.event_briefs: dict[int | None, str] = {}

    async def prepare(
        self,
        owner: UUID,
        round_id: int | None,
        rows: Sequence[Mapping],
        *,
        roster: RoundState | None = None,
        previous: PreviousBriefing | None = None,
    ) -> Prepared:
        names = [n for p in roster.players for n in (p.username, p.character) if n] if roster else []
        built = conversation.build(owner, round_id, rows, previous=previous, names=names)
        return await self.contextualise(built, rows, roster)

    async def contextualise(self, built: Conversation, rows: Sequence[Mapping], roster: RoundState | None) -> Prepared:
        focus_ids = {m.id for m in built.focus if built.current is None or m.round_id == built.current.messages[-1].round_id}
        focus_rows = [r for r in rows if r["ahelp_message_id"] in focus_ids] or list(rows)
        focus_round = focus_rows[-1]["round_id"]
        ctx = await build_context(
            self.game, self.config, owner=built.owner, round_id=focus_round, messages=focus_rows, roster=roster,
            scope_server_id=self.scope_server_id, live_round_id=built.round_id,
            ticket=lambda clock: conversation.render(built, clock, safe),
        )  # fmt: skip
        zero = await self.game.round_started_at(focus_round) if focus_round is not None else None
        return Prepared(built, ctx, roster, focus_round, zero)

    def _notes(self, round_id: int | None) -> str:
        brief = self.event_briefs.get(round_id, "")
        return "\n".join(t for t in (self.notes, f"В этом раунде: {brief}" if brief else "") if t)

    def _curated(self) -> str:
        if self.kb is None:
            return ""
        return "\n".join(f"- {c.title}" for c in self.kb.curated[:60])

    async def triage(self, prepared: Prepared) -> Route:
        previous = prepared.conversation.previous
        titles = "\n".join(f"- {p.title}" for p in self.playbooks.values())
        return await route(
            self.llm, prepared.ctx, notes=self._notes(prepared.conversation.round_id), playbooks=titles,
            previous=previous.text[:PREVIOUS_CHARS] if previous else "",
        )  # fmt: skip

    def task(self, prepared: Prepared, found: Route) -> Task:
        previous = prepared.conversation.previous
        playbook = self.playbooks.get((found.playbook or "").lower())
        known = []
        if prepared.roster is not None:
            known = [n for p in prepared.roster.players for n in (p.username, p.character) if n]
        return Task(
            ctx=prepared.ctx,
            conversation=prepared.conversation,
            route=found,
            rules=self.rules,
            notes=self._notes(prepared.conversation.round_id),
            playbook=f"{playbook.title}\n{playbook.text}" if playbook else "",
            previous="\n".join(filter(None, (previous.text[:PREVIOUS_CHARS], "Проверено: " + "; ".join(previous.trace) if previous.trace else "")))
            if previous else "",
            known_names=tuple(known),
            names=names_of(self.kb),
        )  # fmt: skip

    def _queries(self, task: Task) -> list[str]:
        return [q for q in (task.route.open_item, *task.route.queries, *task.route.names) if q]

    def known_issue(self, found: Route) -> Card | None:
        if self.kb is None:
            return None
        hits = self.kb.search(found.open_item, *found.queries, kinds=(ISSUE,), limit=1)
        return hits[0].card if hits and hits[0].coverage >= KNOWN_ISSUE_COVERAGE else None

    async def _search(self, task: Task):
        if self.kb is None:
            return []
        hits = await asyncio.to_thread(self.kb.search, *self._queries(task))
        if task.route.kind == RULES:
            return [h for h in hits if h.card.source != RULE]
        return hits

    async def run(
        self,
        prepared: Prepared,
        rows: Sequence[Mapping],
        *,
        found: Route | None = None,
        background: bool = False,
        progress: Progress = agent._no_progress,
        inbox: ReadInbox = agent._no_inbox,
        recorded: Mapping[str, str] | None = None,
    ) -> Outcome:
        if found is None:
            await progress("Читаю переписку и логи раунда")
            found = await self.triage(prepared)
            await progress(f"Понял: {KIND_RU.get(found.kind, found.kind)} · {found.open_item}")
        if found.related:
            linked = prepared.conversation.link(found.related)
            if linked != prepared.conversation:
                prepared = await self.contextualise(linked, rows, prepared.roster)
        task = self.task(prepared, found)
        if found.kind in IDLE:
            return Outcome(prepared, found, branches.idle(task))
        if found.kind in COMPLAINTS:
            if self.config.agent and self.config.agent_complaint and prepared.focus_round is not None:
                briefing, audit = await self._complaint_agent(prepared, task, background, progress, inbox, recorded)
                if briefing is not None:
                    return Outcome(prepared, found, briefing, audit)
            await progress("Логи раунда и история")
            return Outcome(prepared, found, await branches.complaint(self.llm, task, max_tokens=self.config.summary_max_tokens))
        if found.kind == REQUEST:
            return Outcome(prepared, found, await branches.request(self.llm, task, max_tokens=self.config.summary_max_tokens))

        if found.kind == MECHANICS and self.kb is not None and found.open_item:
            if card := self.kb.fast_answer(found.open_item, self.config.fast_path_score):
                return Outcome(prepared, found, branches.from_faq(card, task))

        hits = await self._search(task)
        if self.config.agent and self.kb is not None and (found.kind == BUG or found.kind in QUESTIONS):
            box = self.toolbox(prepared, found.kind, recorded=recorded)
            seed = cap(box.add_cards([h.card for h in hits[:SEED_CARDS]]), 3000) if hits else ""
            if titles := self._curated():
                seed = f"{seed}\n\nЗаписи FAQ и известных проблем (открываются через kb_search):\n{titles}".strip()
            try:
                briefing = await agent.run(
                    self.llm, task, box, self.limits(self.config.agent_calls_question, background), seed=seed,
                    progress=progress, inbox=inbox,
                )  # fmt: skip
                return Outcome(prepared, found, briefing, tuple(box.audit))
            except agent.AgentFailed as e:
                if (await inbox()).stopped:
                    raise
                log.info("agent gave up, using the fixed pipeline: %s", e)
        return Outcome(prepared, found, await self._fixed(task, hits))

    def limits(self, calls: int, background: bool) -> Limits:
        cfg = self.config
        seconds = cfg.agent_background_time_s if background else cfg.agent_time_s
        return Limits(calls, seconds, cfg.agent_run_tokens, cfg.agent_protocol, cfg.kidmesh_timeout_s)

    async def _complaint_agent(
        self, prepared: Prepared, task: Task, background: bool, progress: Progress, inbox: ReadInbox, recorded: Mapping[str, str] | None
    ) -> tuple[Briefing | None, tuple[dict, ...]]:
        box = self.toolbox(prepared, task.route.kind, recorded=recorded)
        seed = ""
        if task.author is not None:
            chain = await box.run(Call("death_chain", {"player": task.author.username}))
            if chain.ok:
                await progress(describe(chain.call))
                seed = f"death_chain {task.author.username}:\n{chain.text}"
        try:
            briefing = await agent.run(
                self.llm, task, box, self.limits(self.config.agent_calls_complaint, background), seed=seed, progress=progress, inbox=inbox
            )
            return briefing, tuple(box.audit)
        except agent.AgentFailed as e:
            if (await inbox()).stopped:
                raise
            log.info("complaint agent gave up, using the fixed pipeline: %s", e)
            return None, ()

    async def ask(
        self, question: str, flags: frozenset[str], *, prepared: Prepared | None = None, previous: str = "",
        history: Sequence[tuple[str, str]] = (), round_id: int | None = None, roster: RoundState | None = None,
        owner: UUID | None = None, progress: Progress = agent._no_progress,
    ) -> tuple[Answer, tuple[dict, ...]]:  # fmt: skip
        if prepared is not None:
            box = self.toolbox(prepared, ASK, flags=flags)
            head = self.task(prepared, Route(ASK, question)).user(logs=False)
            head = head.rsplit("\nОткрытый вопрос:", 1)[0]
        else:
            zero = await self.game.round_started_at(round_id) if round_id is not None else None
            empty = Conversation(owner or UUID(int=0), round_id, ())
            box = Toolbox(
                kind=ASK, owner=empty.owner, round_id=round_id, conversation=empty, game=self.game, kb=self.kb,
                roster=roster if roster and roster.round_id == round_id else None, source_dir=self.source_dir, zero=zero,
                scope_server_id=self.scope_server_id, server_id=self.server_id, erp_text=self.config.erp_text_to_model,
                flags=flags, live=self.live, llm=self.llm,
            )  # fmt: skip
            head = self._notes(round_id)
        parts = [head]
        if previous:
            parts.append(f"Прошлый разбор:\n{safe(previous, 2500, keep_newlines=True)}")
        for asked, answered in history[-5:]:
            parts.append(f"Админ спрашивал: {safe(asked, 300)}\nТы ответил: {safe(answered, 900)}")
        parts.append(f"Вопрос админа: {safe(question, 600)}")
        limits = self.limits(self.config.agent_calls_complaint, False)
        return await agent.ask(self.llm, "\n\n".join(p for p in parts if p), box, limits, progress=progress), tuple(box.audit)

    async def _fixed(self, task: Task, hits) -> Briefing:
        if task.route.kind != BUG:
            return await branches.answer(self.llm, task, hits, max_tokens=self.config.summary_max_tokens)
        extra = ""
        if self.kb is not None and task.route.queries:
            extra = cap(await asyncio.to_thread(recipe_for, self.kb, task.route.queries[0]), 1500)
        return await branches.bug(self.llm, task, hits, max_tokens=self.config.summary_max_tokens, extra=extra)

    def toolbox(
        self, prepared: Prepared, kind: str, *, flags: frozenset[str] | None = None, recorded: Mapping[str, str] | None = None
    ) -> Toolbox:
        return Toolbox(
            kind=kind,
            owner=prepared.conversation.owner,
            round_id=prepared.focus_round,
            conversation=prepared.conversation,
            game=self.game,
            kb=self.kb,
            roster=prepared.roster if prepared.roster and prepared.roster.round_id == prepared.conversation.round_id else None,
            source_dir=self.source_dir,
            zero=prepared.zero,
            scope_server_id=self.scope_server_id,
            server_id=self.server_id,
            erp_text=self.config.erp_text_to_model,
            flags=flags,
            live=self.live,
            llm=self.llm,
            recorded=recorded,
        )
