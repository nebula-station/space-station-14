from __future__ import annotations

import json

import pytest

from admin_assist.service import REQUEST_ASK, REQUEST_ASSIST, REQUEST_BRIEFING

from .test_service import COMPLAINT, Harness, answered, make, routed
from .world import ADMIN, P, log, request, say

__all__ = ["Harness", "make"]
pytestmark = pytest.mark.db

REPLY = '<submit>{"answer": "Первым ударил petya [L5].", "general": null}</submit>'
CALL = '<tool name="logs_search">{"text": "ударил"}</tool>'


async def rank(world, *flags):
    await world.execute("INSERT INTO admin (user_id, title) VALUES ($1, 'x') ON CONFLICT DO NOTHING", ADMIN)
    await world.execute("DELETE FROM admin_flag WHERE admin_id = $1", ADMIN)
    for flag in flags:
        await world.execute("INSERT INTO admin_flag (flag, negative, admin_id) VALUES ($1, false, $2)", flag, ADMIN)


@pytest.fixture
async def staff(world):
    await rank(world, "ADMINHELP", "LOGS")
    yield
    await world.execute("DELETE FROM admin_flag")
    await world.execute("DELETE FROM admin")


async def asks(world):
    return [{**dict(r), "steps": json.loads(r["steps"])} for r in await world.fetch("SELECT * FROM admin_assist.ahelp_ask ORDER BY ask_id")]


async def test_a_follow_up_about_a_briefing(make, world, staff):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered(), ahelp_ask=[CALL, REPLY])
    await log(world, 5, "petya ударил vasya", -10, [P])
    await say(world, P, "меня ударили", 0)
    await h.press(20)
    (summary,) = await h.summaries()
    await request(world, P, REQUEST_ASK, 30, summary_id=summary["summary_id"], text="кто ударил первым?")
    await h.tick(31)
    (row,) = await asks(world)
    assert (row["state"], row["answer"], row["admin_user_id"], row["summary_id"]) == ("done", "Первым ударил petya [L5].", ADMIN, summary["summary_id"])
    assert row["steps"][0]["link"] == "logs"
    prompt = h.llm.calls[-1][1]
    assert "кто ударил первым?" in prompt and "Прошлый разбор" in prompt and "меня ударили" in prompt

    await request(world, P, REQUEST_ASK, 40, summary_id=summary["summary_id"], text="а потом?")
    await h.tick(41)
    assert "Админ спрашивал: кто ударил первым?" in h.llm.calls[-1][1]


async def test_a_question_without_a_ticket(make, world, staff):
    h = await make(ahelp_ask='<submit>{"answer": "Не знаю.", "general": "обычно 5 секунд"}</submit>')
    await request(world, ADMIN, REQUEST_ASSIST, 10, text="что делает теневое ядро?")
    await h.tick(11)
    (row,) = await asks(world)
    assert row["state"] == "done" and row["owner_user_id"] is None and "по сборке не проверено" in row["answer"]


async def test_tools_follow_the_admins_own_flags(make, world, staff):
    await rank(world, "ADMINHELP")
    h = await make(ahelp_ask=[CALL, '<submit>{"answer": "Нет прав на логи."}</submit>'])
    await request(world, ADMIN, REQUEST_ASSIST, 10, text="кто ударил?")
    await h.tick(11)
    assert "недоступен" in h.llm.calls[-1][1]
    await rank(world)
    await request(world, ADMIN, REQUEST_ASSIST, 20, text="кто ударил?")
    await h.tick(21)
    assert [(r["state"], r["detail"]) for r in await asks(world)][1] == ("failed", "Нет прав на A-Help")


async def test_made_up_citations_are_marked(make, world, staff):
    h = await make(ahelp_ask=REPLY)
    await request(world, ADMIN, REQUEST_ASSIST, 10, text="кто?")
    await h.tick(11)
    assert "Ненадёжно: ссылки на логи" in (await asks(world))[0]["answer"]


async def test_asks_left_from_before_a_restart_fail(make, world, store, staff):
    h = await make()
    await store.add_ask(request_id=9, server_id=1, round_id=7, owner=None, summary_id=None, admin=ADMIN, question="x")
    again = h.new_service()
    await again.start()
    assert (await asks(world))[0]["detail"] == "Сайдкар перезапускался"


async def test_complaints_are_investigated_by_the_agent(make, world):
    raw = json.loads(COMPLAINT)
    raw.update(logs="petya добил vasya [L2].")
    final = json.dumps(raw, ensure_ascii=False)
    h = await make(
        ahelp_router=routed("complaint"), claim_check='{"unsupported": []}', log_digest="petya убил vasya [L2]. Кто-то ещё [L99].",
        ahelp_agent=['<tool name="logs_investigate">{"question": "кто убил", "players": "vasya"}</tool>', f"<submit>{final}</submit>"],
    )  # fmt: skip
    await log(world, 1, "petya caused vasya state to change from Alive to Critical", -20, [P])
    await log(world, 2, "petya caused vasya state to change from Critical to Dead", -10, [P])
    await say(world, P, "меня убили", 0)
    await request(world, P, REQUEST_BRIEFING, 20)
    await h.tick(21)
    (row,) = await h.summaries()
    assert row["kind"] == "complaint" and not row["unreliable"] and json.loads(row["citations"]) == {"L2": [2]}
    links = [(s["link"], bool(s["players"])) for s in row["fields"]["steps"]]
    assert links == [("logs", True), ("logs", True)]
    first = next(p for f, p in h.llm.calls if f == "ahelp_agent")
    assert "death_chain vasya" in first and "[L2]" in first


async def test_a_lost_complaint_agent_falls_back_to_the_fixed_pipeline(make, world):
    h = await make(ahelp_router=routed("complaint"), ahelp_agent="не знаю", ahelp_complaint=COMPLAINT)
    await say(world, P, "меня убили", 0)
    await h.press(20)
    assert h.llm.count("ahelp_complaint") == 1 and (await h.jobs())[0][1] == "done"
