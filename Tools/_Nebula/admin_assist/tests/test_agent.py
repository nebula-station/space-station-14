from __future__ import annotations

import json
from datetime import datetime, timezone
from uuid import UUID

import pytest

from admin_assist import agent
from admin_assist.agent import AgentFailed, Inbox, Limits
from admin_assist.conversation import Message, build
from admin_assist.knowledge import Card, Knowledge
from admin_assist.knowledge.sources import Build
from admin_assist.ticket import Participant
from admin_assist.tools import Call, Toolbox, cap, describe
from dataclasses import replace

from .fakes import FakeLLM
from .test_branches import ctx, task

P = UUID("00000000-0000-0000-0000-0000000000a1")
T0 = datetime(2026, 11, 13, 19, 0, tzinfo=timezone.utc)
CARD = Card("proto", "entityEffect:MagicalGift", "MagicalGift", "Вас озаряет прозрение о магии!", "Prototypes/_Trauma/magical_gift.yml")


@pytest.fixture
def kb(tmp_path):
    built = Build(
        cards=[CARD],
        protos={("entityEffect", "MagicalGift"): ({"type": "entityEffect", "id": "MagicalGift", "message": "Вас озаряет прозрение о магии!"}, "Prototypes/_Trauma/magical_gift.yml")},
        loc={"some-key": ("Текст со строкой 100%", "Locale/ru-RU/a.ftl")},
    )
    Knowledge.write(tmp_path / "kb.sqlite", built, "hash")
    return Knowledge(tmp_path / "kb.sqlite")


@pytest.fixture
def source(tmp_path):
    root = tmp_path / "src"
    (root / "Content.Server").mkdir(parents=True)
    (root / "Content.Server" / "Magic.cs").write_text("class Magic\n{\n    void Gift() {}\n}\n")
    (root / "Content.Server" / "secret.toml").write_text("key = 1")
    (root / ".env").write_text("KEY=1")
    (tmp_path / "outside.cs").write_text("outside")
    return root


def toolbox(kb, kind="mechanics", source=None) -> Toolbox:
    row = {
        "ahelp_message_id": 1, "round_id": 7, "sender_user_id": P, "sender_name": "vasya", "sender_is_admin": False,
        "admin_only": False, "text": "Чу за озарение о магии?", "sent_at": T0,
    }  # fmt: skip
    return Toolbox(kind, P, 7, build(P, 7, [row]), None, kb=kb, source_dir=source)


def submit(**kwargs) -> str:
    raw = {"gist": "что за озарение", "found": True, "answer": "Это эффект MagicalGift [K1].", "confidence": "средняя", "draft": "Это эффект магического дара.", **kwargs}
    return f"<submit>{json.dumps(raw, ensure_ascii=False)}</submit>"


SEARCH = '<tool name="kb_search">{"query": "прозрение о магии"}</tool>'
LIMITS = Limits(4, 60, 100_000)


async def run(kb, *replies, box=None, **kwargs):
    llm = FakeLLM(ahelp_agent=list(replies))
    box = box or toolbox(kb)
    quiet = replace(ctx(), participants=(Participant("vasya", True),))
    return llm, box, await agent.run(llm, task(context=quiet), box, LIMITS, **kwargs)


async def test_tools_are_called_and_the_result_is_cited(kb):
    steps = []

    async def progress(text):
        steps.append(text)

    llm, box, b = await run(kb, SEARCH, submit(), progress=progress)
    assert steps == ["Ищу в базе знаний: прозрение о магии"] and [s.text for s in b.steps] == steps
    assert "озаряет прозрение" in llm.calls[1][1] and not b.unreliable
    assert b.draft == "Это эффект магического дара." and b.sources[0].id == "K1"
    assert box.audit[0]["tool"] == "kb_search" and box.audit[0]["ok"]


async def test_made_up_citations_are_rejected(kb):
    llm, _, b = await run(kb, submit(answer="Точно [K9], см. Magic.cs:12 и [L77]."), submit(answer="Точно [K9]."))
    assert len(llm.calls) == 2 and "не прошёл проверку" in llm.calls[1][1]
    assert b.unreliable and "K9" in b.problems[0] and b.draft is None


async def test_the_budget_forces_a_finish_without_tools(kb):
    other = '<tool name="kb_search">{"query": "магия %s"}</tool>'
    llm, box, b = await run(kb, *(other % n for n in range(4)), submit())
    assert len(box.audit) == 4 and agent.FINISH in llm.calls[-1][1] and b.gist


async def test_repeated_calls_come_from_the_cache(kb):
    _, box, _ = await run(kb, SEARCH, SEARCH, submit())
    assert [a["repeated"] for a in box.audit] == [False, True]


async def test_no_result_is_a_failure_so_the_fixed_pipeline_can_run(kb):
    with pytest.raises(AgentFailed):
        await run(kb, "не знаю", "всё ещё не знаю")


async def test_new_messages_and_hints_arrive_between_turns(kb):
    mail = [Inbox(), Inbox((Message(2, T0, "player", P, "vasya", "это после алтаря", 7),), ("смотри алтари",))]

    async def inbox():
        return mail.pop(0) if mail else Inbox()

    llm, _, _ = await run(kb, SEARCH, submit(), inbox=inbox)
    assert "это после алтаря" in llm.calls[1][1] and "Подсказка админа: смотри алтари" in llm.calls[1][1]


async def test_an_answer_written_after_the_players_correction_wins(kb):
    mail = [Inbox(), Inbox((Message(2, T0, "player", P, "vasya", "не магия, а алтарь", 7),))]

    async def inbox():
        return mail.pop(0) if mail else Inbox()

    first = submit(gist="до поправки", answer="Точно [K9].")
    second = submit(gist="после поправки", answer="Точно [K9], алтарь.")
    llm, _, b = await run(kb, first, second, inbox=inbox)
    assert "не магия, а алтарь" in llm.calls[1][1] and b.gist == "после поправки"


async def test_stop(kb):
    async def inbox():
        return Inbox(stopped=True)

    with pytest.raises(AgentFailed, match="остановлено"):
        await run(kb, submit(), inbox=inbox)


async def test_native_calls(kb):
    class Native(FakeLLM):
        async def chat(self, feature, messages, **options):
            result = await super().chat(feature, [m for m in messages if isinstance(m["content"], str)], **options)
            if options.get("tools") and len(self.calls) == 1:
                call = {"id": "c1", "function": {"name": "kb_search", "arguments": '{"query": "прозрение о магии"}'}}
                return replace(result, text="", tool_calls=(call,))
            return result

    llm = Native(ahelp_agent=["-", submit().removeprefix("<submit>").removesuffix("</submit>")])
    b = await agent.run(llm, task(), toolbox(kb), Limits(4, 60, 100_000, "native"))
    assert b.sources and not b.unreliable


async def test_allowlist_and_arguments(kb):
    box = toolbox(kb)
    names = {t.name for t in box.available()}
    assert "kb_search" in names and not names & {"player_record", "logs_search", "death_chain", "code_read", "player_info"}
    denied = await box.run(Call("player_record", {"player": "petya"}))
    assert not denied.ok and "недоступен" in denied.text
    assert not (await box.run(Call("kb_search", {}))).ok
    assert not (await box.run(Call("kb_search", {"query": "x", "evil": "1"}))).ok
    assert "player_record" in {t.name for t in toolbox(kb, "complaint").available()}


async def test_code_tools_stay_inside_the_checkout(kb, source):
    box = toolbox(kb, source=source)
    good = await box.run(Call("code_read", {"path": "Content.Server/Magic.cs", "from_line": 1, "to_line": 2}))
    assert good.ok and good.text == "Content.Server/Magic.cs:1 class Magic\nContent.Server/Magic.cs:2 {"
    for path in ("../outside.cs", "/etc/passwd", ".env", "Content.Server/secret.toml", "Content.Server/../../outside.cs", "Content.Server"):
        assert not (await box.run(Call("code_read", {"path": path}))).ok, path
    (source / "Content.Server" / "link.cs").symlink_to(source.parent / "outside.cs")
    assert not (await box.run(Call("code_read", {"path": "Content.Server/link.cs"}))).ok
    found = await box.run(Call("code_search", {"pattern": "void Gift"}))
    assert "Content.Server/Magic.cs" in found.text
    assert not (await box.run(Call("code_search", {"pattern": "x", "glob": "*.toml"}))).ok
    option = await box.run(Call("code_search", {"pattern": "--files"}))
    assert option.ok


async def test_content_tools(kb):
    box = toolbox(kb)
    assert "MagicalGift" in (await box.run(Call("loc_search", {"text": "прозрение о магии"}))).text
    assert "some-key" in (await box.run(Call("loc_search", {"text": "строкой 100%"}))).text
    assert "entityEffect MagicalGift" in (await box.run(Call("proto_get", {"id": "magicalgift"}))).text
    assert "Чу за озарение" in (await box.run(Call("ahelp_episode", {"id": "e1"}))).text
    assert not (await box.run(Call("ahelp_episode", {"id": "e9"}))).ok


def test_results_are_capped_and_described():
    text = cap([f"строка {n} " + "я" * 100 for n in range(100)])
    assert len(text) <= 2000 and "уточни фильтр" in text
    assert describe(Call("logs_search", {"players": "petya", "since": "01:48:00", "until": "01:53:00"})) == "Ищу в логах: petya с 01:48:00 до 01:53:00"

