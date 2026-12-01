from __future__ import annotations

import asyncio
import json
from dataclasses import replace
from uuid import UUID

import httpx
import pytest

from admin_assist.kidmesh import KidMeshError
from admin_assist.service import (
    FOLLOWUP_NOTE,
    REQUEST_BRIEFING,
    REQUEST_CLOSE,
    REQUEST_DRAFT,
    REQUEST_EVENT_BRIEF,
    UNAVAILABLE_TEXT,
    Service,
    utcnow,
)

from .fakes import FakeDelivery, FakeLLM
from .world import ADMIN, NAMES, P, Q, ROUND, request, say, sec

RULES = "1.1 Не убивать без причины (тестовые правила)."
DOWN = KidMeshError("all models failed")


def routed(kind: str = "mechanics", **kwargs) -> str:
    return json.dumps({"kind": kind, "open_item": "как менять руки", **kwargs}, ensure_ascii=False)


def answered(text: str = "Клавиша X.") -> str:
    return json.dumps({"gist": "как менять руки", "found": True, "answer": "Клавиша X.", "confidence": "средняя", "draft": text}, ensure_ascii=False)


COMPLAINT = json.dumps(
    {"priority": "ОБЫЧНЫЙ", "type": "жалоба", "gist": "vasya жалуется, что его убили", "participants": "vasya", "logs": "в логах этого нет",
     "rules": "явно применимого правила нет", "assessment": "неясно", "confidence": "низкая", "check": "чат"},
    ensure_ascii=False,
)  # fmt: skip


class Harness:
    def __init__(self, config, game, store, conn, **scripts) -> None:
        self.config, self.game, self.store, self.conn = config, game, store, conn
        self.llm = FakeLLM(**scripts)
        self.delivery = FakeDelivery()
        self.at = sec(0)
        self.on_sleep = None
        self.service = self.new_service()

    def new_service(self) -> Service:
        return Service(
            self.config, self.game, self.store, self.llm, self.delivery, httpx.AsyncClient(), rules=RULES,
            now=lambda: self.at, sleep=self.sleep,
        )  # fmt: skip

    async def sleep(self, seconds: float) -> None:
        self.at += sec(seconds) - sec(0)
        if self.on_sleep is not None:
            await self.on_sleep()
        await asyncio.sleep(0)

    async def tick(self, at: float, *, service: Service | None = None) -> None:
        service = service or self.service
        self.at = sec(at)
        await service.ahelp_tick()
        await service.drain()

    async def press(self, at: float, **kwargs) -> int:
        request_id = await request(self.conn, kwargs.pop("owner", P), REQUEST_BRIEFING, at, **kwargs)
        await self.tick(at + 1)
        return request_id

    async def summaries(self) -> list[dict]:
        rows = await self.conn.fetch("SELECT * FROM admin_assist.ahelp_summary ORDER BY summary_id")
        return [{**dict(r), "fields": json.loads(r["fields"])} for r in rows]

    async def jobs(self) -> list[tuple[str, str, str]]:
        rows = await self.conn.fetch("SELECT trigger, state, detail FROM admin_assist.ahelp_briefing_job ORDER BY job_id")
        return [tuple(r) for r in rows]


@pytest.fixture
async def make(config, world, world_game, store):
    async def build(mode: str = "off", **scripts) -> Harness:
        harness = Harness(replace(config, auto_mode=mode), world_game, store, world, **scripts)
        await harness.service.start()
        return harness

    return build


pytestmark = pytest.mark.db


async def test_press_makes_a_briefing_with_a_draft(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    last = await say(world, P, "как менять руки", 0)
    request_id = await h.press(20)
    assert await h.jobs() == [("manual", "done", "")]
    (row,) = await h.summaries()
    assert (row["owner_user_id"], row["round_id"], row["through_message_id"], row["input_until"]) == (P, ROUND, last, sec(0))
    assert (row["kind"], row["fields"]["draft"], row["trigger"]) == ("rules", "Клавиша X.", "manual")
    job = await world.fetchrow("SELECT * FROM admin_assist.ahelp_briefing_job")
    assert (job["request_id"], job["kind"], job["summary_id"]) == (request_id, "rules", row["summary_id"])
    run = await world.fetchrow("SELECT * FROM admin_assist.ahelp_run")
    assert run["summary_id"] == row["summary_id"] and "как менять руки" in run["prompts"]


async def test_nothing_runs_by_itself_while_auto_is_off(make, world):
    h = await make(done_typing="DONE")
    await say(world, P, "админ", 0)
    for at in (10, 80, 300):
        await h.tick(at)
    assert h.llm.calls == [] and await h.jobs() == []


async def test_refresh_sees_everything_and_marks_what_is_new(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "как менять руки", 0)
    await h.press(20)
    await request(world, P, REQUEST_CLOSE, 100)
    await say(world, P, "и ещё как бросать вещи", 110)
    await h.press(130)
    assert len(await h.summaries()) == 2
    prompt = h.llm.calls[-1][1]
    assert "как менять руки" in prompt and "как бросать" in prompt and prompt.count('"new": true}') == 1
    assert "<previous_" in prompt


async def test_a_press_after_the_round_changed_still_sees_the_player(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await world.execute("INSERT INTO round (round_id, number, server_id, start_date) VALUES (8, 4, 1, $1)", sec(60))
    await say(world, P, "что со взрывом?", 0)
    await h.press(120, round_id=8)
    (row,) = await h.summaries()
    assert (row["round_id"], row["logs_round_id"]) == (8, ROUND)

    await h.press(3600, round_id=8)
    assert (await h.jobs())[-1] == ("manual", "empty", "Нечего разбирать: игрок не писал в этом раунде")


async def test_empty_channels_say_why(make, world):
    h = await make()
    await h.press(5, owner=Q)
    await say(world, P, "зайди в дискорд", 10, admin=True)
    await h.press(20)
    assert [j[1:] for j in await h.jobs()] == [
        ("empty", "Нечего разбирать: игрок не писал в этом раунде"),
        ("empty", "Нечего разбирать: в канале только сообщения админов"),
    ]
    assert h.llm.calls == []


async def test_a_dead_model_is_a_visible_failure_and_the_next_press_retries(make, world):
    h = await make(ahelp_router=[DOWN, routed("rules")], ahelp_answer=answered())
    await say(world, P, "как менять руки", 0)
    await h.press(20)
    assert await h.jobs() == [("manual", "failed", "Ошибка: модель не ответила")]
    assert h.delivery.alerts == [(UNAVAILABLE_TEXT, False)]
    await h.press(40)
    assert (await h.jobs())[1][:2] == ("manual", "done")


async def test_chatter_is_one_line_without_a_second_call(make, world):
    h = await make(ahelp_router=routed("chatter", reply="Нет, ахелп бесплатный."))
    await say(world, P, "ахелп платный?", 0)
    await h.press(20)
    (row,) = await h.summaries()
    assert row["fields"]["gist"] == "не требует разбора" and row["fields"]["draft"] == "Нет, ахелп бесплатный."
    assert [f for f, _ in h.llm.calls] == ["ahelp_router"]


async def test_typing_is_waited_for(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "а вот", 0)
    seen = []

    async def on_sleep():
        seen.append((await h.jobs())[0][1])
        if len(seen) == 4:
            await say(world, P, "как менять руки?", 23)

    h.on_sleep = on_sleep
    await h.press(20, typing=True)
    assert set(seen) == {"waiting_typing"}
    assert "как менять руки?" in h.llm.calls[0][1]
    (row,) = await h.summaries()
    assert row["input_until"] == sec(23)


async def test_the_typing_wait_has_an_end(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "а вот", 0)
    await h.press(20, typing=True)
    assert (h.at - sec(21)).total_seconds() == pytest.approx(h.config.typing_wait_s, abs=0.6)
    assert (await h.jobs())[0][1] == "done"


async def test_a_message_right_after_the_briefing_refreshes_it_once(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "меня убили", 0)
    await h.press(20)
    await say(world, P, "это был клоун", 40)
    await h.tick(41)
    await say(world, P, "и мим", 60)
    await h.tick(61)
    assert [j[0] for j in await h.jobs()] == ["manual", "followup"]
    rows = await h.summaries()
    assert rows[1]["fields"]["note"] == FOLLOWUP_NOTE and rows[0]["fields"]["note"] is None


async def test_a_late_message_does_not_refresh(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "меня убили", 0)
    await h.press(20)
    await say(world, P, "спустя время", 200)
    await h.tick(201)
    assert len(await h.jobs()) == 1


async def test_second_press_joins_the_running_job(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "меня убили", 0)
    await request(world, P, REQUEST_BRIEFING, 20)
    await request(world, P, REQUEST_BRIEFING, 20.5)
    await h.tick(21)
    assert len(await h.jobs()) == 1 and len(await h.summaries()) == 1


async def test_requests_left_from_before_a_restart(make, world, store):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "меня убили", 0)
    await say(world, Q, "и меня", 0)
    stuck = await store.add_job(P, ROUND, 1, "manual", "generating", request_id=900)
    await world.execute("UPDATE admin_assist.ahelp_briefing_job SET created_at = $2 WHERE job_id = $1", stuck, sec(-600))
    await world.execute("SELECT setval('ahelp_ticket_request_ahelp_ticket_request_id_seq', 1000)")
    await request(world, P, REQUEST_BRIEFING, 10)
    await request(world, Q, REQUEST_BRIEFING, 290)
    h.at = sec(300)
    again = h.new_service()
    await again.start()
    await again.drain()
    assert [j[:2] for j in await h.jobs()] == [("manual", "failed"), ("manual", "failed"), ("manual", "done")]
    assert (await h.jobs())[0][2] == (await h.jobs())[1][2] == "Сайдкар перезапускался"

    third = h.new_service()
    await third.start()
    await third.drain()
    assert len(await h.jobs()) == 3


async def test_triage_only_routes(make, world):
    h = await make("triage", done_typing="DONE", ahelp_router=routed("bug"))
    await say(world, P, "шлюз не открывается", 0)
    for at in (10, 11, 60, 300):
        await h.tick(at)
    assert [f for f, _ in h.llm.calls] == ["done_typing", "ahelp_router"]
    assert await h.jobs() == [("auto", "triaged", "как менять руки")] and await h.summaries() == []
    assert await world.fetchval("SELECT kind FROM admin_assist.ahelp_briefing_job") == "bug"


@pytest.mark.parametrize(("mode", "kind", "made"), [
    ("urgent", "complaint", True), ("urgent", "rules", False), ("prepare", "rules", True), ("prepare", "request", False), ("all", "rules", True),
])  # fmt: skip
async def test_auto_modes(make, world, mode, kind, made):
    h = await make(mode, done_typing="DONE", ahelp_router=routed(kind), ahelp_answer=answered(), ahelp_complaint=COMPLAINT)
    await say(world, P, "текст", 0)
    await h.tick(10)
    await h.tick(11)
    assert len(await h.summaries()) == (1 if made else 0)
    assert (await h.jobs())[0][:2] == ("auto", "done" if made else "triaged")


async def test_auto_never_runs_for_staff_or_channels_staff_opened(make, world):
    h = await make("all", done_typing="DONE", ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, Q, "зайди в дискорд", 0, admin=True)
    await say(world, Q, "ок", 5)
    await say(world, P, "я тут админ", -50, admin=True)
    await world.execute("UPDATE ahelp_message SET sender_user_id = ticket_owner_user_id WHERE ticket_owner_user_id = $1", P)
    await say(world, P, "а теперь без прав", 1)
    for at in (12, 13, 120):
        await h.tick(at)
    assert await h.summaries() == []


async def test_drafts_that_were_sent_are_measured(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "как менять руки", 0)
    await h.press(20)
    (row,) = await h.summaries()
    await request(world, P, REQUEST_DRAFT, 30, summary_id=row["summary_id"], text="Клавиша X.")
    await h.tick(31)
    await say(world, P, "Клавиша Z.", 40, admin=True)
    await h.tick(41)
    use = await world.fetchrow("SELECT * FROM admin_assist.draft_use")
    assert (use["admin_user_id"], use["sent_text"], use["distance"]) == (ADMIN, "Клавиша Z.", 1)


async def test_the_event_brief_of_this_round_reaches_the_model(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await request(world, ADMIN, REQUEST_EVENT_BRIEF, -300, text="ПВП тест имплантов")
    await say(world, P, "что происходит?", 0)
    await h.press(20)
    assert "ПВП тест имплантов" in h.llm.calls[0][1]


async def test_only_the_configured_server_is_read(config, world, world_game, store):
    h = Harness(replace(config, server_name="nebula"), world_game, store, world, ahelp_router=routed())
    await h.service.start()
    await say(world, Q, "я с другого сервера", 0, server_id=2, round_id=None)
    await request(world, Q, REQUEST_BRIEFING, 10, server_id=2, round_id=None)
    await h.tick(11)
    assert h.llm.calls == [] and await h.jobs() == []


async def test_an_old_schema_is_noticed(store, admin_conn):
    assert await store.check_schema() is None
    await admin_conn.execute("ALTER TABLE admin_assist.draft_use RENAME TO draft_use_old")
    try:
        assert "draft_use" in await store.check_schema()
    finally:
        await admin_conn.execute("ALTER TABLE admin_assist.draft_use_old RENAME TO draft_use")


async def test_in_game_votes_are_read_back_as_feedback(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "админ", 0)
    await h.press(20)
    summary_id = await world.fetchval("SELECT max(summary_id) FROM admin_assist.ahelp_summary")
    admin = UUID(int=77)
    h.at = utcnow()
    await world.execute(
        "INSERT INTO ahelp_briefing_vote (summary_id, admin_user_id, vote, voted_at) VALUES ($1, $2, -1, now())", summary_id, admin
    )
    await h.service.feedback_tick()
    assert await world.fetchval("SELECT vote FROM admin_assist.summary_feedback") == -1
    assert NAMES[P] == h.delivery.summaries[0].owner_name


def test_shown_steps_keep_the_newest_within_the_server_limit():
    from admin_assist.service import STEPS_CHARS, shown_steps

    steps = [f"шаг {n} " + "я" * 150 for n in range(8)]
    text = shown_steps(steps)
    assert len(text) <= STEPS_CHARS and text.endswith(steps[-1]) and "шаг 7" in text and "шаг 0" not in text
    assert text.startswith("… ранее шагов: ")
    assert shown_steps(["коротко", "ещё"]) == "коротко\nещё"


async def test_an_auto_briefing_that_failed_is_retried(make, world):
    h = await make("all", done_typing="DONE", ahelp_router=routed("rules"), ahelp_answer=[DOWN, answered()])
    await say(world, P, "как менять руки", 0)
    await h.tick(10)
    await h.tick(11)
    assert await h.summaries() == []
    for at in (200, 201, 400, 401):
        await h.tick(at)
    assert len(await h.summaries()) == 1
