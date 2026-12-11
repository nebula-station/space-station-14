from __future__ import annotations

import json
from dataclasses import asdict

import pytest

from admin_assist.pipeline import Pipeline
from admin_assist.replay import Case, find, load_cases, panel, replay, roster_from, rows_at, run_cases, score
from admin_assist.roster import RosterPlayer, RoundState

from .fakes import FakeLLM
from .test_service import answered, routed
from .world import P, ROUND, say


def pipeline(config, game, **scripts) -> Pipeline:
    return Pipeline(config, game, FakeLLM(**scripts), rules="1.1 Гриф")


@pytest.mark.db
async def test_the_conversation_is_rebuilt_as_it_stood(config, world, world_game, capsys):
    await say(world, P, "Как менять руки", 0)
    cut = await say(world, P, "кнопка какая", 5)
    await say(world, P, "X", 10, admin=True)
    case = Case("руки", ROUND, text="кнопка", kind=("rules",), contains=("Клавиша X",), draft=True)
    assert await find(world_game, case) == (P, cut)
    assert [r["text"] for r in await rows_at(world_game, P, ROUND, cut)] == ["Как менять руки", "кнопка какая"]

    pipe = pipeline(config, world_game, ahelp_router=routed("rules"), ahelp_answer=answered())
    outcome = await replay(pipe, None, case)
    assert score(case, outcome.briefing, outcome) == [] and "Клавиша X." in panel(outcome)
    assert await run_cases(pipe, None, [case, Case("нет такого", ROUND, text="абракадабра")]) == 1
    assert "1 of 2 passed" in capsys.readouterr().out


@pytest.mark.db
async def test_failures_are_listed(config, world, world_game):
    await say(world, P, "Как менять руки", 0)
    case = Case("руки", ROUND, text="руки", kind=("bug",), contains=("кнопка Z",), not_contains=("Клавиша",), draft=False)
    outcome = await replay(pipeline(config, world_game, ahelp_router=routed("rules"), ahelp_answer=answered()), None, case)
    assert len(score(case, outcome.briefing, outcome)) == 4


def test_case_files_and_cassettes(tmp_path):
    path = tmp_path / "cases.yml"
    path.write_text("- {name: a, round: 27, text: руки, kind: mechanics, contains: [X]}\n- {round: 64, press_round: 65, text: b}\n", encoding="utf-8")
    first, second = load_cases(path)
    assert (first.kind, first.contains, second.press_round) == (("mechanics",), ("X",), 65)
    state = RoundState("nebula", 7, 3, "InRound", 60.0, "traitor", "Box", 1, (RosterPlayer(P, "vasya", None, None, ("Агент",), "alive", False),))
    stored = json.loads(json.dumps({**asdict(state), "players": [{**asdict(p), "user_id": str(p.user_id)} for p in state.players]}))
    assert roster_from(stored) == state and roster_from(None) is None
