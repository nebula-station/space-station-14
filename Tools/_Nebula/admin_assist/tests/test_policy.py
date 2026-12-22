from __future__ import annotations

import pytest

from admin_assist import policy


@pytest.mark.parametrize(
    ("text", "expected"),
    [
        ("Яблоко — это фрукт", "Яблоко это фрукт"),
        ("Яблоко - это фрукт", "Яблоко это фрукт"),
        ("от 5–10 минут", "от 5-10 минут"),
        ("от 5 - 10 минут", "от 5-10 минут"),
        ("Ответ — нет", "Ответ, нет"),
        ("слово—слово", "слово, слово"),
        ("— первый пункт", "первый пункт"),
        ("- первый пункт", "первый пункт"),
        ("да, — сказал он", "да, сказал он"),
        ("кто-то из-за ИК-чата", "кто-то из-за ИК-чата"),
        ("ладно :-) и -_- тоже", "ладно :-) и -_- тоже"),
        ("«ёлочки» „лапки“…", '"ёлочки" "лапки"...'),
    ],
)
def test_dashes_and_quotes_are_made_plain(text, expected):
    assert policy.plain(text) == expected
    assert not policy.has_dash(policy.plain(text))


def test_dash_is_noticed_but_hyphen_is_not():
    assert policy.has_dash("Ответ - нет") and policy.has_dash("так — да")
    assert not policy.has_dash("кто-то из-за 5–10 минут :-)")


@pytest.mark.parametrize("text", ["Подождите немного, пожалуйста.", "Тикет принят, разбираюсь.", "Ожидайте ответа"])
def test_please_wait_is_a_problem_unless_the_player_asked_for_something(text):
    assert any("подождать" in p for p in policy.draft_problems(text, kind="mechanics"))
    assert not any("подождать" in p for p in policy.draft_problems(text, kind="request"))


def test_hidden_staff_lines_do_not_reach_the_draft():
    hidden = ["Болезнь у него от вируса из химлаборатории, не говорите ему"]
    assert policy.leaks("У вас болезнь: вирус из химлаборатории, не говорите", hidden) is True
    assert policy.leaks("Обратитесь к врачам.", hidden) is False
    known = ["правда что вирус из химлаборатории, не знаю"]
    assert policy.leaks("Да, вирус из химлаборатории, ", hidden, known) is False


def test_draft_names_only_people_the_player_wrote_about():
    names = ["Alice", "Джон Мюллер", "vasya"]
    ask = dict(kind="complaint", names=names, own=["vasya"])
    assert any("Alice" in p for p in policy.draft_problems("Вас ударил Alice.", player_texts=["кто меня убил"], **ask))
    assert not policy.draft_problems("Вас ударил Alice, он ответит сам.", player_texts=["меня ударил alice"], **ask)
    assert any("роль" in p for p in policy.draft_problems("Alice предатель.", player_texts=["кто такой alice"], **ask))
    assert any("Мюллер" in p for p in policy.draft_problems("Спросите у Мюллер в отделе.", player_texts=["кто"], **ask))


@pytest.mark.parametrize("text", ["Press X to swap hands", "позд��о зашёл", "Сейчас выдадим вам часы"])
def test_other_bad_drafts(text):
    assert policy.draft_problems(text, kind="mechanics")


def test_long_text_is_cut_at_a_sentence_end():
    assert policy.cut_at_sentence("Первое предложение. Второе предложение длинное", 30) == "Первое предложение."
    assert policy.cut_at_sentence("коротко", 30) == "коротко"


def test_edit_distance():
    assert policy.edit_distance("шлюзой", "шлюзов") == 1
    assert policy.edit_distance("", "ab") == 2
