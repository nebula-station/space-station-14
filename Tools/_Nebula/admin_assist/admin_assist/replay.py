from __future__ import annotations

import argparse
import asyncio
import re
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from pathlib import Path
from uuid import UUID

import asyncpg
import yaml

from .__main__ import open_knowledge, read_rules, source_dir
from .config import Config, load_config, read_cvars
from .conversation import PREVIOUS_ROUND_TAIL
from .db import GameDb, own_pool
from .kidmesh import KidMesh, KidMeshError
from .ledger import MemoryLedger
from .notes import read_notes, read_playbooks
from .pipeline import Outcome, Pipeline
from .policy import please_wait
from .result import Briefing
from .roster import RosterPlayer, RoundState
from .tools import Call


MAX_STEPS = 14


@dataclass(frozen=True)
class Case:
    name: str
    round_id: int
    channel: UUID | None = None
    at: int | None = None
    text: str | None = None
    press_round: int | None = None
    kind: tuple[str, ...] = ()
    contains: tuple[str, ...] = ()
    not_contains: tuple[str, ...] = ()
    draft: bool | None = None
    draft_contains: tuple[str, ...] = ()


def _tuple(value: object) -> tuple[str, ...]:
    if value is None:
        return ()
    return tuple(str(v) for v in value) if isinstance(value, list) else (str(value),)


def load_cases(path: Path) -> list[Case]:
    cases = []
    for n, item in enumerate(yaml.safe_load(path.read_text(encoding="utf-8")) or (), 1):
        cases.append(
            Case(
                name=str(item.get("name") or f"case {n}"),
                round_id=int(item["round"]),
                channel=UUID(str(item["channel"])) if item.get("channel") else None,
                at=int(item["at"]) if item.get("at") else None,
                text=item.get("text"),
                press_round=int(item["press_round"]) if item.get("press_round") else None,
                kind=_tuple(item.get("kind")),
                contains=_tuple(item.get("contains")),
                not_contains=_tuple(item.get("not_contains")),
                draft=item.get("draft"),
                draft_contains=_tuple(item.get("draft_contains")),
            )
        )
    return cases


def score(case: Case, briefing: Briefing, outcome: Outcome) -> list[str]:
    text = briefing.text.lower()
    failures = []
    if case.kind and outcome.route.kind not in case.kind:
        failures.append(f"вид {outcome.route.kind}, ожидалось {' / '.join(case.kind)}")
    failures += [f"нет «{n}»" for n in case.contains if n.lower() not in text]
    failures += [f"есть «{n}»" for n in case.not_contains if n.lower() in text]
    if case.draft is not None and bool(briefing.draft) != case.draft:
        failures.append("нет черновика" if case.draft else "лишний черновик")
    failures += [f"в черновике нет «{n}»" for n in case.draft_contains if n.lower() not in (briefing.draft or "").lower()]
    if briefing.draft and briefing.kind != "request" and please_wait(briefing.draft):
        failures.append("просьба подождать в черновике")
    if re.search(r"манипуляц|подделк|самозван", text) and "манипуляц" not in case.contains:
        failures.append("ложное обвинение в подделке")
    calls = [(a["tool"], str(a["args"])) for a in outcome.audit]
    if len(calls) != len(set(calls)):
        failures.append("повторные вызовы инструментов")
    if len(calls) >= MAX_STEPS:
        failures.append(f"слишком много шагов: {len(calls)}")
    if any(p.startswith("ссылки") for p in briefing.problems):
        failures.append("ссылки мимо данных: " + "; ".join(briefing.problems))
    return failures


def roster_from(snapshot: Mapping | None) -> RoundState | None:
    if not snapshot:
        return None
    players = tuple(
        RosterPlayer(**{**p, "user_id": UUID(p["user_id"]), "antag": tuple(p["antag"]), "objectives": tuple(p.get("objectives", ()))})
        for p in snapshot["players"]
    )
    return RoundState(**{**snapshot, "players": players})


async def cassette(own: asyncpg.Pool | None, channel: UUID, round_id: int) -> tuple[RoundState | None, dict[str, str]]:
    if own is None:
        return None, {}
    row = await own.fetchrow(
        """
        SELECT r.roster, r.audit FROM admin_assist.ahelp_run r
        JOIN admin_assist.ahelp_summary s ON s.summary_id = r.summary_id
        WHERE s.owner_user_id = $1 AND s.round_id = $2
        ORDER BY r.run_id DESC LIMIT 1
        """,
        channel,
        round_id,
    )
    if row is None:
        return None, {}
    recorded = {Call(a["tool"], a["args"]).key: a["result"] for a in row["audit"] or () if a.get("ok")}
    return roster_from(row["roster"]), recorded


async def find(game: GameDb, case: Case) -> tuple[UUID, int]:
    if case.channel is not None and case.at is not None:
        return case.channel, case.at
    row = await game.pool.fetchrow(
        """
        SELECT ticket_owner_user_id, ahelp_message_id FROM ahelp_message
        WHERE round_id = $1 AND NOT sender_is_admin AND strpos(lower(text), lower($2)) > 0
          AND ($3::uuid IS NULL OR ticket_owner_user_id = $3)
        ORDER BY ahelp_message_id LIMIT 1
        """,
        case.round_id,
        case.text or "",
        case.channel,
    )
    if row is None:
        raise LookupError(f"{case.name}: в раунде {case.round_id} нет сообщения {case.text!r}")
    return row["ticket_owner_user_id"], row["ahelp_message_id"]


async def rows_at(game: GameDb, channel: UUID, round_id: int, message_id: int) -> list[Mapping]:
    current = [r for r in await game.ahelp_messages(channel, round_id) if r["ahelp_message_id"] <= message_id]
    previous = await game.previous_round(round_id, None)
    tail = await game.ahelp_messages(channel, previous) if previous is not None else []
    tail = [r for r in tail if r["ahelp_message_id"] <= message_id]
    if tail and (not current or current[-1]["sent_at"] - tail[-1]["sent_at"] <= PREVIOUS_ROUND_TAIL):
        current = [*tail, *current]
    return current


async def replay(pipeline: Pipeline, own: asyncpg.Pool | None, case: Case) -> Outcome:
    channel, message_id = await find(pipeline.game, case)
    round_id = case.press_round or case.round_id
    rows = await rows_at(pipeline.game, channel, round_id, message_id)
    if not rows:
        raise LookupError(f"{case.name}: переписка пуста")
    roster, recorded = await cassette(own, channel, round_id)
    prepared = await pipeline.prepare(channel, round_id, rows, roster=roster)
    return await pipeline.run(prepared, rows, recorded=recorded)


def panel(outcome: Outcome) -> str:
    b = outcome.briefing
    lines = [f"[{b.kind}] уверенность: {b.confidence or 'нет'} · {b.model} · {b.attempts} попыток · ~{b.cost_rub + outcome.route.cost_rub:.4f} ₽"]
    lines.append(b.text)
    if b.no_draft:
        lines.append(f"Черновика нет: {b.no_draft}")
    lines += [f"{s.id}: {s.title}" for s in b.sources]
    lines += [f"{n}. {s.text}" for n, s in enumerate(b.steps, 1)]
    if b.problems:
        lines.append("Проблемы: " + "; ".join(b.problems))
    return "\n".join(lines)


async def run_cases(pipeline: Pipeline, own: asyncpg.Pool | None, cases: Sequence[Case]) -> int:
    failed = routed = 0
    for case in cases:
        try:
            outcome = await replay(pipeline, own, case)
        except (KidMeshError, LookupError) as e:
            failed += 1
            print(f"FAIL {case.name}\n     {e}")
            continue
        failures = score(case, outcome.briefing, outcome)
        failed += bool(failures)
        routed += not case.kind or outcome.route.kind in case.kind
        print(f"{'FAIL' if failures else 'ok  '} {case.name} ({outcome.route.kind})" + "".join(f"\n     {f}" for f in failures))
        if failures:
            print("     " + panel(outcome).replace("\n", "\n     "))
    print(f"\n{len(cases) - failed} of {len(cases)} passed · router right on {routed} of {len(cases)}")
    return 1 if failed else 0


async def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="admin_assist.replay", description="Replay A-Help conversations offline.")
    parser.add_argument("--config", required=True, help="a TOML config with the admin_assist.* cvars; use read-only DSNs")
    parser.add_argument("--cases", type=Path, help="YAML case file")
    parser.add_argument("--channel", type=UUID, help="player user id")
    parser.add_argument("--round", type=int, help="round id")
    parser.add_argument("--at", type=int, help="last message id to show")
    parser.add_argument("--cassettes", action="store_true", help="use rosters stored with past runs (needs own_dsn)")
    args = parser.parse_args(argv)
    if args.cases is None and None in (args.channel, args.round, args.at):
        parser.error("give --cases, or --channel with --round and --at")

    config: Config = load_config(read_cvars(args.config))
    rules = read_rules(config)
    game = await GameDb.connect(config.game_dsn, config.db_statement_timeout_ms)
    own = await own_pool(config.own_dsn, config.db_statement_timeout_ms) if args.cassettes else None
    llm = KidMesh(config, MemoryLedger())
    kb = await asyncio.to_thread(open_knowledge, config, rules)
    pipeline = Pipeline(
        config, game, llm, rules=rules, kb=kb, notes=read_notes(), playbooks=read_playbooks(), source_dir=source_dir(config)
    )
    try:
        if args.cases is not None:
            return await run_cases(pipeline, own, load_cases(args.cases))
        case = Case("replay", args.round, args.channel, args.at)
        print(panel(await replay(pipeline, own, case)))
        return 0
    finally:
        await llm.aclose()
        await game.close()
        if own is not None:
            await own.close()


if __name__ == "__main__":
    raise SystemExit(asyncio.run(main()))
