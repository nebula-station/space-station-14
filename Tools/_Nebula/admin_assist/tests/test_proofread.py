from __future__ import annotations

import pytest

from admin_assist.kidmesh import KidMeshError
from admin_assist.proofread import guard, proofread, wrong_layout

from .fakes import FakeLLM


def fixed(original: str, edited: str) -> str:
    result = guard(original, edited)
    assert result is not None
    return result[0]


def test_spelling_is_fixed_and_caps_are_left_alone():
    text = "у него как минимум цель открыть как можно больше шлюзой ЛЮБЫХ"
    assert fixed(text, text.replace("шлюзой", "шлюзов").replace("ЛЮБЫХ", "любых")) == text.replace("шлюзой", "шлюзов")


def test_only_the_comma_is_added():
    text = "ниндзя может взламывать любые шлюзы которые пожелает"
    expected = "ниндзя может взламывать любые шлюзы, которые пожелает"
    assert fixed(text, "Ниндзя может взламывать любые шлюзы, которые пожелает.") == expected


def test_rephrasing_is_thrown_away():
    text = "ниндзя может взламывать любые шлюзы"
    assert guard(text, "Ниндзя вправе вскрывать какие угодно шлюзы на станции") is None
    assert fixed(text, "ниндзя вправе вскрывать любые двери") == text


@pytest.mark.parametrize(
    ("original", "edited"),
    [
        ("дай тк, ЕРП генокрад, ГВ", "дай ТК, ерп генокрад, гв."),
        ("еще раз", "ещё раз"),
        ("смотри https://a.b/c тут", "смотри https://a.b/d тут"),
        ("ладно)))", "ладно."),
        ("лол :-) ага", "лол ага"),
        ("возьми m4 и 9mm", "возьми М4 и 9мм"),
        ("да 💜 нет", "да, нет"),
    ],
)
def test_untouchable_things_stay(original, edited):
    assert fixed(original, edited) == original


def test_sentence_ends_are_never_swapped_for_commas():
    assert fixed("Здравствуйте! Подскажите пожалуйста где вы.", "Здравствуйте, Подскажите, пожалуйста, где вы.") == "Здравствуйте! Подскажите, пожалуйста, где вы."


def test_dash_is_removed_never_turned_into_a_hyphen():
    assert fixed("Яблоко - это фрукт", "Яблоко это фрукт") == "Яблоко это фрукт"
    assert fixed("Ответ - нет", "Ответ: нет") == "Ответ: нет"
    assert fixed("Ответ нет", "Ответ — нет") == "Ответ нет"
    assert fixed("кто то", "кто, то") == "кто, то"


async def test_model_reply_goes_through_the_guard():
    llm = FakeLLM(proofread="Ответ: нет")
    result = await proofread(llm, "Ответ - нет")
    assert (result.text, result.words, result.marks, result.used_model) == ("Ответ: нет", 0, 1, True)


async def test_without_a_model_only_quotes_and_dashes_are_cleaned():
    result = await proofread(FakeLLM(proofread=KidMeshError("down")), "Яблоко — это «фрукт»")
    assert (result.text, result.used_model) == ('Яблоко это "фрукт"', False)


async def test_wrong_layout_is_offered_without_asking_the_model():
    llm = FakeLLM()
    result = await proofread(llm, "jyb dct hfdyj yt j,hf,jnf.nmcz d kj,b")
    assert result.layout == "они все равно не обработаються в лоби" and llm.calls == []


@pytest.mark.parametrize("text", ["ok thanks", "hello there admin", "gg wp", "https://wiki.ss14.pw", "/respawn bob", "привет", "nuke ops are here"])
def test_normal_text_is_not_a_wrong_layout(text):
    assert wrong_layout(text) is None
