from __future__ import annotations

import json
from dataclasses import replace

from admin_assist import branches
from admin_assist.knowledge import Card
from admin_assist.names import Names
from admin_assist.stems import stem

from .test_branches import ctx, task

KNOWN = [stem(w) for w in "урон от ожогов или мазь обычные лечат при кислотных менее эффективна постер пшеница поставки".split()]
NAMES = Names([*KNOWN, stem("дермалин")], ["дермалин", "мазь", "постер", "пшеница", "поставки"], {stem("дермалин"): 11})
SOURCE = ["Урон от ожогов: Дермалин или мазь"]


def test_a_garbled_name_from_the_source_is_caught():
    assert NAMES.suspects("Обычные ожоги лечат дермацилом или мазью.", SOURCE) == [("дермацилом", "дермалин")]


def test_no_false_positives():
    assert NAMES.suspects("Ожоги лечат дермалином, а не дермацилом.", SOURCE) == []
    assert NAMES.suspects("Повесьте постели и пшеничная каша поставок", ["постер пшеница поставки"]) == []
    assert NAMES.suspects("Возьмите дермацил, как вы и писали.", SOURCE, said="у меня есть дермацил") == []
    assert NAMES.suspects("Обычные ожоги лечат дермацилом.", ["Тут про оружие и патроны"]) == []
    assert NAMES.suspects("Дерматит лечат иначе.", SOURCE) == []


async def test_answer_with_a_garbled_name_loses_its_draft_and_asks_again():
    card = Card("guide", "MedicalDoctor", "Лекарства", "Урон от ожогов: Дермалин или мазь")
    raw = {"gist": "ожоги", "found": True, "answer": "Ожоги лечат дермацилом [K1].", "confidence": "высокая",
           "draft": "Здравствуйте! Ожоги лечат дермацилом."}
    t = replace(task("mechanics", context=ctx("чем лечить ожоги")), names=NAMES)
    briefing, problems = branches.parse_answer(json.loads(json.dumps(raw)), t, {"K1": card})
    assert briefing.draft is None and "дермацил" in briefing.no_draft
    assert any("дермалин" in p for p in problems)
    raw["answer"], raw["draft"] = "Ожоги лечат дермалином [K1].", "Здравствуйте! Ожоги лечат дермалином."
    briefing, problems = branches.parse_answer(raw, t, {"K1": card})
    assert briefing.draft and not problems
