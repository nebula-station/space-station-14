from __future__ import annotations

import json
from dataclasses import replace

import pytest

from admin_assist import branches
from admin_assist.branches import Task
from admin_assist.jsonout import BadJson, read_object
from admin_assist.kidmesh import KidMeshError
from admin_assist.knowledge import Card, Hit
from admin_assist.router import Route, parse_route, route
from admin_assist.ticket import LogLine, Participant, RoundInfo, TicketContext, TicketMessage

from .fakes import FakeLLM

FAQ = Card("faq", "faq1", "Какие лекарства лечат вирусы", "Иммурин, Девирейт, Космоцилин", fork=True, checked=False)
HITS = [Hit(FAQ, 3.0, 1.0)]


def ctx(text: str = "есть лекарства которые лечат вирусы?", **kwargs) -> TicketContext:
    return TicketContext(
        RoundInfo(3, "00:10"),
        (TicketMessage("00:10:00", "vasya", text), TicketMessage("00:10:05", "Boss", "секретная заметка админов про вирусолога", True, True)),
        (Participant("vasya", True, "Вася Пупкин", "инженер", (), "alive"), Participant("petya", False, "Пётр Ильин", "врач", ("Предатель",), "alive")),
        **kwargs,
    )


def task(kind: str = "mechanics", **kwargs) -> Task:
    return Task(kwargs.pop("context", ctx()), None, Route(kind, "чем лечить вирус"), rules="1.1 Гриф", **kwargs)


def reply(**kwargs) -> str:
    return json.dumps({"gist": "чем лечить вирус", "found": True, "answer": "Иммурин [S1].", "confidence": "высокая", "draft": "Вирусы лечит Иммурин.", **kwargs}, ensure_ascii=False)


async def ask(*replies, **kwargs):
    llm = FakeLLM(ahelp_answer=list(replies))
    return llm, await branches.answer(llm, task(**kwargs), HITS, max_tokens=500)


async def test_answer_with_a_source_has_a_draft():
    llm, b = await ask(reply())
    assert b.draft == "Вирусы лечит Иммурин." and not b.unreliable and len(llm.calls) == 1
    assert b.confidence == "средняя"
    assert [s.id for s in b.sources] == ["S1"] and b.fields()["sources"][0]["title"].startswith("FAQ")
    assert "Ответ: Иммурин [S1]." in b.text


async def test_please_wait_is_asked_again_and_then_dropped():
    bad = reply(draft="Подождите немного, пожалуйста.")
    llm, b = await ask(bad, bad)
    assert len(llm.calls) == 2 and "исправь" in llm.calls[1][1]
    assert b.draft is None and "подождать" in b.no_draft and not b.unreliable


async def test_second_try_wins_when_it_is_better():
    _, b = await ask(reply(draft="Подождите."), reply())
    assert b.draft == "Вирусы лечит Иммурин."


async def test_dashes_get_one_retry_and_then_the_code_fallback():
    dashed = reply(draft="Вирусы лечит Иммурин — это лекарство.")
    llm, b = await ask(dashed, dashed)
    assert len(llm.calls) == 2 and b.draft == "Вирусы лечит Иммурин это лекарство."


async def test_hidden_staff_text_never_reaches_the_draft():
    leak = reply(draft="Есть секретная заметка админов про вирусолога.")
    _, b = await ask(leak, leak)
    assert b.draft is None and "скрытое" in b.no_draft


async def test_unknown_source_marks_the_answer_unreliable():
    bad = reply(answer="Иммурин [S7].")
    _, b = await ask(bad, bad)
    assert b.unreliable and "S7" in b.problems[0]


async def test_unsourced_mechanics_answer_has_low_confidence_and_no_draft():
    _, b = await ask(reply(answer="Иммурин."), context=replace(ctx(), participants=(Participant("vasya", True),)))
    assert b.confidence == "низкая" and b.draft is None


async def test_not_found_says_so_and_has_no_draft():
    _, b = await ask(reply(found=False, answer="Посмотрите в гайдбуке.", draft="Наверное, Иммурин."))
    assert b.lines[0].text == "в базе нет. Посмотрите в гайдбуке." and b.draft is None


async def test_bad_json_goes_to_the_fallback_tier_once():
    llm = FakeLLM(ahelp_answer=["не знаю", reply()])
    tiers = []
    chat = llm.chat

    async def spy(feature, messages, **options):
        tiers.append(options.get("tier"))
        return await chat(feature, messages, **options)

    llm.chat = spy
    b = await branches.answer(llm, task(), HITS, max_tokens=500)
    assert b.draft and tiers == [None, "fallback"]

    with pytest.raises(KidMeshError):
        await branches.answer(FakeLLM(ahelp_answer=["нет", "нет"]), task(), HITS, max_tokens=500)


async def test_replacement_characters_are_a_problem():
    llm, _ = await ask(reply(answer="позд��о [S1]"), reply())
    assert len(llm.calls) == 2


COMPLAINT = {
    "priority": "ОБЫЧНЫЙ", "type": "жалоба", "gist": "vasya утверждает, что его убил petya", "participants": "vasya, petya",
    "logs": "petya довёл vasya до крита [L1].", "discrepancies": None, "rules": "явно применимого правила нет",
    "assessment": "неясно, причина не видна", "confidence": "средняя", "check": "чат petya", "flags": None,
}  # fmt: skip
LOGS = (
    LogLine("00:09:00", "petya caused vasya state to change from Alive to Critical", (901,)),
    LogLine("00:09:05", "petya caused vasya state to change from Critical to Dead", (902,)),
)


async def complain(*replies, check='{"unsupported": []}', kind="complaint"):
    llm = FakeLLM(ahelp_complaint=[json.dumps({**COMPLAINT, **r}, ensure_ascii=False) for r in replies], claim_check=check)
    context = ctx("меня убили - не знаю кто", logs=LOGS, window=("00:08:00", "00:10:00"))
    return llm, await branches.complaint(llm, task(kind, context=context), max_tokens=500)


async def test_complaint_keeps_citations_and_has_no_draft():
    llm, b = await complain({})
    assert b.citations == {"L1": (901,)} and b.draft is None and not b.unreliable
    assert [line.label for line in b.lines] == ["Участники", "Логи", "Правила", "Оценка", "Проверить"]
    assert "уверенность: средняя" in b.text and llm.count("claim_check") == 1


async def test_kill_verbs_need_a_line_that_shows_death():
    llm, b = await complain({"logs": "petya добил vasya [L1]."}, {})
    assert llm.count("ahelp_complaint") == 2 and not b.unreliable
    _, b = await complain({"logs": "petya убил vasya [L2]."})
    assert not b.unreliable
    _, b = await complain({"logs": "petya добил vasya [L1]."}, {"logs": "petya добил vasya [L1]."})
    assert b.unreliable


async def test_claim_check_marks_wrong_statements():
    _, b = await complain({}, check='{"unsupported": [{"text": "довёл до крита", "why": "другой игрок"}]}')
    assert b.unreliable and b.lines[-1].label == "Логи этого не показывают" and b.draft is None


async def test_claim_check_that_did_not_run_is_shown_not_hidden():
    _, b = await complain({}, check=KidMeshError("claim_check: all model tiers failed"))
    assert not b.unreliable and b.lines[-1].label == "Проверка" and "не выполнена" in b.lines[-1].text


@pytest.mark.parametrize("check", ['{"unsupported": null}', '{"unsupported": [{"text": "довёл до крита"}]}'])
async def test_claim_check_with_a_broken_answer_is_not_a_pass(check):
    _, b = await complain({}, check=check)
    assert b.lines[-1].label == "Проверка" and "не выполнена" in b.lines[-1].text


async def test_urgent_is_always_high_priority():
    _, b = await complain({}, kind="urgent")
    assert b.priority == "ВЫСОКИЙ"


async def test_request_has_no_drafts_and_a_known_player():
    raw = {"gist": "в лобби", "facts": ["в лобби"], "action": {"kind": "respawn", "player": "VASYA"}, "draft": "Готово, отправил вас в лобби.", "draft_no": "Не могу: раунд уже идёт."}
    llm = FakeLLM(ahelp_request=json.dumps(raw, ensure_ascii=False))
    b = await branches.request(llm, task("request", context=ctx("в лоби откиньте")), max_tokens=300)
    assert b.action == {"kind": "respawn", "player": "vasya"} and b.draft is None and b.draft_no is None and b.no_draft is None

    raw["action"] = {"kind": "ban", "player": "petya"}
    b = await branches.request(FakeLLM(ahelp_request=json.dumps(raw, ensure_ascii=False)), task("request"), max_tokens=300)
    assert b.action is None


async def test_bug_matches_a_known_issue():
    issue = Card("issue", "issue1", "Нет 8 калибра", "Статус: подтверждено.", fork=True)
    raw = {"gist": "нет патронов", "known": "S1", "check": "рецепта нет [S1]", "repro": "где искали?", "confidence": "средняя", "draft": "Какой фабрикатор вы проверяли?"}
    b = await branches.bug(FakeLLM(ahelp_bug=json.dumps(raw, ensure_ascii=False)), task("bug"), [Hit(issue, 1, 1)], max_tokens=300)
    assert b.lines[0].label == "Известная проблема" and "Нет 8 калибра" in b.lines[0].text and b.draft


def test_idle_kinds_cost_nothing_and_chatter_may_answer():
    b = branches.idle(Task(ctx("ахелп платный?"), None, Route("chatter", "", reply="Нет, ахелп бесплатный.")))
    assert b.gist == "не требует разбора" and b.draft == "Нет, ахелп бесплатный."
    b = branches.idle(Task(ctx("ау"), None, Route("empty", "", reply="Подождите.")))
    assert "не описана" in b.gist and b.draft is None


def test_route_parsing():
    r = parse_route('```json\n{"kind": "Bug", "open_item": "a", "related": ["e1"], "queries": ["x", "y"], "playbook": null}\n```')
    assert (r.kind, r.related, r.queries, r.playbook) == ("bug", ("e1",), ("x", "y"), None)
    with pytest.raises(BadJson):
        parse_route('{"kind": "banana"}')
    with pytest.raises(BadJson):
        read_object("[1]")


async def test_router_retries_on_the_fallback_tier_then_fails():
    llm = FakeLLM(ahelp_router=["мусор", '{"kind": "bug", "open_item": "x"}'])
    assert (await route(llm, ctx())).kind == "bug" and len(llm.calls) == 2
    with pytest.raises(KidMeshError):
        await route(FakeLLM(ahelp_router="мусор"), ctx())


async def test_staff_lines_reach_the_router_as_staff():
    llm = FakeLLM(ahelp_router='{"kind": "bug", "open_item": "x"}')
    await route(llm, ctx())
    assert '"from": "staff_internal"' in llm.calls[0][1]


def test_claim_lines_show_the_whole_stretch_in_order_and_mark_the_cited():
    book = branches.LogBook({f"L{n}": f"00:00:{n:02} line {n}" for n in range(1, 31)}, {f"L{n}": (n,) for n in range(1, 31)})
    lines = branches._claim_lines(book, ["L20", "L12"])
    assert lines[0].startswith(" [L6]") and lines[-1].startswith(" [L26]")
    assert [l for l in lines if l.startswith("*")] == ["*[L12] 00:00:12 line 12", "*[L20] 00:00:20 line 20"]


async def test_claim_check_knows_who_is_who():
    llm, _ = await complain({"participants": "petya (Петя, кадет СБ, антаг: нет, жив)"})
    prompt = next(p for f, p in llm.calls if f == "claim_check")
    assert "Кто есть кто" in prompt and "кадет СБ" in prompt
