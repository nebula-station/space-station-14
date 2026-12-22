from __future__ import annotations

import json
from datetime import timedelta
from uuid import UUID

import pytest

from admin_assist import proposals
from admin_assist.conversation import build
from admin_assist.kidmesh import KidMeshError
from admin_assist.service import (
    REQUEST_DRAFT,
    REQUEST_ENTRY_CHECK,
    REQUEST_ENTRY_DELETE,
    REQUEST_PROPOSAL_DROP,
    REQUEST_PROPOSAL_SAVE,
    REQUEST_PROPOSAL_SKIP,
    REQUEST_REPORT_DONE,
    REQUEST_TESTCASE_DROP,
    REQUEST_TESTCASE_SAVE,
)

from .test_conversation import P as OWNER
from .test_conversation import thread
from .test_service import Harness, answered, make, routed
from .world import ADMIN, P, request, say, sec

__all__ = ["Harness", "make"]

FAQ = json.dumps({"kind": "faq", "question": "Чем лечить вирус", "answer": "Иммурин — лучше всего", "tags": ["вирус"], "unsure": False}, ensure_ascii=False)
ISSUE = json.dumps(
    {"kind": "issue", "question": "Нет магазинов 9мм", "answer": "", "report": {"title": "Нет магазинов 9мм", "steps": "открыть фаб", "expected": "есть", "actual": "нет"}},
    ensure_ascii=False,
)  # fmt: skip
QUIET = timedelta(seconds=120)


def ends(rows, after: float):
    built = build(OWNER, 27, rows)
    return [e.id for e in proposals.finished(built, rows[-1]["sent_at"] + timedelta(seconds=after), QUIET)]


def test_only_answered_episodes_that_went_quiet_are_read():
    asked = ("19:00:00", "player", "чем лечить вирус?")
    reply = ("19:00:20", "staff", "иммурин")
    assert ends(thread(asked, reply), 30) == [] and ends(thread(asked, reply), 121) == ["e1"]
    assert ends(thread(asked, reply, ("19:00:40", "player", "спасибо")), 1) == ["e1"]
    assert ends(thread(asked, reply, ("19:00:40", "player", "а где его взять?")), 500) == []
    assert ends(thread(asked, ("19:00:20", "hidden", "иммурин")), 500) == []
    assert ends(thread(("19:00:00", "staff", "зайди в дискорд"), ("19:00:30", "player", "ок")), 500) == []


def read(text, *lines):
    (episode,) = build(OWNER, 27, thread(*(lines or (("19:00:00", "player", "чем?"), ("19:00:20", "staff", "вроде иммурин"))))).episodes
    return proposals.parse(text, [proposals.entry_card({"kind": "faq", "entry_id": 5, "question": "q", "answer": "a", "checked": False, "tags": []})], episode)


def test_drafts_are_cleaned_and_hedges_are_noticed():
    found = read(FAQ)
    assert found.kind == "faq" and "—" not in found.answer and found.unsure
    assert read('{"kind": null}').kind == read('{"kind": "faq", "question": "x", "answer": ""}').kind == "none"
    assert read(FAQ.replace('"unsure": false', '"update": "entry5"')).updates == 5
    assert read(FAQ.replace('"unsure": false', '"update": "entry6"')).updates is None
    assert read(ISSUE).report["title"] == "Нет магазинов 9мм"


pytestmark = pytest.mark.db


async def tick(h, at):
    await h.tick(at)
    await h.service.proposals_tick()


async def rows(world, table="proposal"):
    return [dict(r) for r in await world.fetch(f"SELECT * FROM admin_assist.{table} ORDER BY 1")]


async def ticket(world, reply="Иммурин"):
    await say(world, P, "чем лечить вирус?", 0)
    await say(world, P, reply, 20, admin=True)


async def test_a_finished_ticket_becomes_one_card_for_the_admin_who_answered(make, world):
    h = await make(proposals=FAQ)
    await ticket(world)
    await tick(h, 30)
    assert h.llm.calls == []
    await say(world, P, "спасибо", 40)
    for at in (45, 60, 400):
        await tick(h, at)
    (row,) = await rows(world)
    assert (row["state"], row["kind"], row["admin_user_id"], row["question"]) == ("new", "faq", ADMIN, "Чем лечить вирус")
    assert h.llm.count("proposals") == 1


async def test_nothing_worth_saving_is_remembered_too(make, world):
    h = await make(proposals='{"kind": null}')
    await ticket(world, "Руками")
    for at in (200, 220):
        await tick(h, at)
    (row,) = await rows(world)
    assert (row["kind"], row["state"]) == ("none", "dropped") and h.llm.count("proposals") == 1


async def test_a_dead_drafter_changes_nothing(make, world):
    h = await make(proposals=KidMeshError("down"))
    await ticket(world)
    await tick(h, 200)
    assert await rows(world) == []


async def test_nobodys_name_gets_into_the_base(make, world):
    h = await make(proposals=FAQ.replace("Чем лечить вирус", "Чем лечить vasya"))
    await ticket(world)
    await tick(h, 200)
    assert (await rows(world))[0]["kind"] == "none"


async def test_cards_wait_while_something_urgent_is_going_on(make, world):
    h = await make(proposals=FAQ)
    await ticket(world)
    h.service._urgent_until = sec(500)
    await tick(h, 200)
    assert await rows(world) == []
    await tick(h, 501)
    assert len(await rows(world)) == 1


async def test_save_edit_check_and_delete(make, world, store):
    h = await make(proposals=FAQ)
    await ticket(world)
    await tick(h, 200)
    (card,) = await rows(world)
    text = json.dumps({"answer": "Иммурин и Девирейт"}, ensure_ascii=False)
    await request(world, P, REQUEST_PROPOSAL_SAVE, 210, summary_id=card["proposal_id"], text=text)
    await request(world, P, REQUEST_PROPOSAL_SAVE, 211, summary_id=card["proposal_id"])
    await h.tick(212)
    (entry,) = await rows(world, "knowledge_entry")
    assert (entry["answer"], entry["checked"], entry["saved_by"]) == ("Иммурин и Девирейт", False, ADMIN)
    assert (await rows(world))[0]["state"] == "saved"

    await request(world, P, REQUEST_ENTRY_CHECK, 220, summary_id=entry["entry_id"])
    await h.tick(221)
    assert (await rows(world, "knowledge_entry"))[0]["checked"]
    await request(world, P, REQUEST_ENTRY_DELETE, 230, summary_id=entry["entry_id"])
    await h.tick(231)
    assert await store.knowledge() == []


async def decide(h, world, kind, at, card):
    await request(world, P, kind, at, summary_id=card["proposal_id"])
    await h.tick(at + 1)
    return next(r["state"] for r in await rows(world) if r["proposal_id"] == card["proposal_id"])


async def test_not_now_goes_to_the_queue_and_remove_is_final(make, world):
    h = await make(proposals=FAQ)
    await ticket(world)
    await tick(h, 200)
    (card,) = await rows(world)
    assert await decide(h, world, REQUEST_PROPOSAL_SKIP, 210, card) == "queued"
    assert await decide(h, world, REQUEST_PROPOSAL_SKIP, 220, card) == "queued"
    assert await decide(h, world, REQUEST_PROPOSAL_DROP, 230, card) == "dropped"
    assert await decide(h, world, REQUEST_PROPOSAL_SAVE, 240, card) == "dropped"
    assert await rows(world, "knowledge_entry") == []


async def test_a_card_nobody_touched_is_removed_at_once(make, world):
    h = await make(proposals=FAQ)
    await ticket(world)
    await tick(h, 200)
    (card,) = await rows(world)
    assert card["state"] == "new" and await decide(h, world, REQUEST_PROPOSAL_DROP, 210, card) == "dropped"


async def test_test_cases_and_proposals_cannot_be_mixed_up(make, world, store):
    h = await make(proposals=FAQ)
    await ticket(world)
    await tick(h, 200)
    (card,) = await rows(world)
    case_id = await store.add_proposal(
        proposals.Proposal("testcase", "причина"), owner=P, round_id=7, server_id=1, admin=None, last_message_id=999, state="queued"
    )
    case = {"proposal_id": case_id}
    for kind in (REQUEST_PROPOSAL_SAVE, REQUEST_PROPOSAL_SKIP, REQUEST_PROPOSAL_DROP):
        assert await decide(h, world, kind, 210 + kind, case) == "queued"
    for kind in (REQUEST_TESTCASE_SAVE, REQUEST_TESTCASE_DROP):
        assert await decide(h, world, kind, 230 + kind, card) == "new"
    assert await rows(world, "replay_case") == [] and await rows(world, "knowledge_entry") == []
    assert await decide(h, world, REQUEST_TESTCASE_DROP, 260, case) == "dropped"


async def test_a_confirmed_bug_also_makes_a_report(make, world):
    h = await make(proposals=ISSUE)
    await ticket(world, "да, баг")
    await tick(h, 200)
    (card,) = await rows(world)
    await request(world, P, REQUEST_PROPOSAL_SAVE, 210, summary_id=card["proposal_id"])
    await h.tick(211)
    (report,) = await rows(world, "bug_report")
    assert report["title"] == "Нет магазинов 9мм" and "Шаги: открыть фаб" in report["body"] and report["state"] == "new"
    await request(world, P, REQUEST_REPORT_DONE, 220, summary_id=report["report_id"])
    await h.tick(221)
    assert (await rows(world, "bug_report"))[0]["state"] == "done"


async def test_a_rewritten_draft_becomes_a_test_case(make, world):
    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    last = await say(world, P, "как менять руки", 0)
    await h.press(20)
    (summary,) = await h.summaries()
    await request(world, P, REQUEST_DRAFT, 30, summary_id=summary["summary_id"], text="Клавиша X.")
    await h.tick(31)
    await say(world, P, "Нажмите X, чтобы поменять руки", 40, admin=True)
    await h.tick(41)
    (case,) = await rows(world)
    assert (case["kind"], case["state"], case["last_message_id"], case["admin_user_id"]) == ("testcase", "queued", last, None)
    await request(world, P, REQUEST_TESTCASE_SAVE, 50, summary_id=case["proposal_id"])
    await h.tick(51)
    (stored,) = await rows(world, "replay_case")
    assert (stored["message_id"], stored["expected"]) == (last, "Нажмите X, чтобы поменять руки")


async def test_a_downvote_becomes_a_test_case_once(make, world):
    from admin_assist.service import utcnow

    h = await make(ahelp_router=routed("rules"), ahelp_answer=answered())
    await say(world, P, "как менять руки", 0)
    await h.press(20)
    (summary,) = await h.summaries()
    await world.execute(
        "INSERT INTO ahelp_briefing_vote (summary_id, admin_user_id, vote, voted_at) VALUES ($1, $2, -1, now())", summary["summary_id"], UUID(int=5)
    )
    h.at = utcnow()
    await h.service.feedback_tick()
    await h.service.feedback_tick()
    assert [r["kind"] for r in await rows(world)] == ["testcase"]


