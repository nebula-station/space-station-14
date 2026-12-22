from __future__ import annotations

import pytest

from admin_assist.knowledge import Card, Knowledge
from admin_assist.knowledge.sources import build, file_cards, merged, read_faq, read_ftl, read_prototypes, resolve, rule_cards
from admin_assist.recipes import recipe_for, uplink_info

PROTOTYPES = """
- type: entity
  abstract: true
  id: BaseLathe
  components:
  - type: Lathe
    staticPacks:
    - AmmoStatic

- type: entity
  parent: BaseLathe
  id: AmmoLathe
  name: ammo lathe

- type: entity
  id: ShellSmall
  name: small shell
  components:
  - type: Ammo
    damage: !type:Big
      amount: 5

- type: latheRecipe
  id: ShellSmallRecipe
  result: ShellSmall
  materials:
    Steel: 10

- type: latheRecipePack
  id: AmmoStatic
  parent: AmmoBase

- type: latheRecipePack
  id: AmmoBase
  recipes:
  - ShellSmallRecipe

- type: listing
  id: UplinkShell
  productEntity: ShellSmall
  cost:
    Telecrystal: 3
  conditions:
  - !type:BuyerAntagCondition
    whitelist: [ Traitor ]

- type: entityEffect
  id: Gift
  message: "Вас озаряет прозрение о магии!"
"""
FTL = """
ent-ShellSmall = ружейный патрон
    .desc = Маленький { ent-ShellSmall } для ружья
ent-AmmoLathe = фабрикатор патронов
ui-options-function-swap-hands = Поменять руки
popup-hello = Привет,
    мир
"""
KEYBINDS = """
binds:
- function: SwapHands
  type: State
  key: X
- function: Swap
  type: State
  key: X
  mod1: Shift
"""


@pytest.fixture
def resources(tmp_path):
    root = tmp_path / "Resources"
    for path, text in (
        ("Prototypes/_Nebula/a.yml", PROTOTYPES),
        ("Locale/ru-RU/a.ftl", FTL),
        ("keybinds.yml", KEYBINDS),
        ("ServerInfo/Guidebook/Medical.xml", "<!-- x --><Document>\n# Вирусы\n<Box>Лечатся препаратами.</Box>\n</Document>"),
    ):
        file = root / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(text, encoding="utf-8")
    (root / "Locale/ru-RU/folder.ftl").mkdir()
    (root / "Prototypes/broken.yml").write_text("- type: [", encoding="utf-8")
    return root


@pytest.fixture
def kb(resources, tmp_path):
    return Knowledge.open(resources, "🚨 1.1 Гриф\nНельзя.\n\n🚨 2.2 Павергейминг\nТоже нельзя.", tmp_path / "kb.sqlite")


def keys(hits):
    return [h.card.key for h in hits]


def test_ftl_and_references():
    loc = {k: (v, "") for k, v in read_ftl(FTL).items()}
    assert loc["popup-hello"][0] == "Привет,\nмир"
    assert resolve(loc["ent-ShellSmall.desc"][0], loc) == "Маленький ружейный патрон для ружья"


def test_prototypes_merge_parents_and_unknown_tags(resources):
    built = build(resources, "")
    assert merged(built.protos, "entity", "AmmoLathe")["components"]["Lathe"] == {"staticPacks": ["AmmoStatic"]}
    assert merged(built.protos, "entity", "ShellSmall")["components"]["Ammo"]["damage"] == {"!type": "Big", "amount": 5}
    assert merged(built.protos, "entity", "Nope") is None


def test_prototypes_with_a_tab_after_a_list_dash_still_load(tmp_path):
    root = tmp_path / "Prototypes"
    root.mkdir()
    (root / "lang.yml").write_text("- type: language\n  id: Tau\n  syllables:\n  - ca\n  -\tci\n", encoding="utf-8")
    assert read_prototypes(root)[("language", "Tau")][0]["syllables"] == ["ca", "ci"]


def test_search_finds_russian_names_keys_rules_and_guides(kb):
    assert keys(kb.search("где взять ружейные патроны"))[0] == "entity:ShellSmall"
    assert keys(kb.search("как поменять руки"))[0] == "SwapHands"
    assert kb.search("как поменять руки")[0].card.text.startswith("Клавиша по умолчанию: X.")
    assert keys(kb.search("что за правило 2.2"))[0] == "2.2"
    assert any("Medical" in k for k in keys(kb.search("чем лечатся вирусы")))
    assert kb.search("и что") == [] and kb.search('"; DROP TABLE card') == []


def test_prototype_messages_are_searchable(kb):
    assert kb.loc_search("прозрение о магии")[0][0] == "entityEffect:Gift"
    assert kb.loc_search("по") == []


def test_recipe_and_uplink(kb):
    text = "\n".join(recipe_for(kb, "ShellSmall"))
    assert "ShellSmallRecipe" in text and "фабрикатор патронов (AmmoLathe)" in text and "Steel: 10" in text
    assert "ShellSmallRecipe" in "\n".join(recipe_for(kb, "ружейный патрон"))
    assert "не найден" in recipe_for(kb, "абракадабра")[0]
    text = "\n".join(uplink_info(kb, "ShellSmall"))
    assert "Telecrystal: 3" in text and "BuyerAntagCondition" in text


def test_the_index_is_rebuilt_only_when_the_content_changes(resources, tmp_path, monkeypatch):
    cache = tmp_path / "kb.sqlite"
    writes = []
    write = Knowledge.write
    monkeypatch.setattr(Knowledge, "write", staticmethod(lambda *a, **k: (writes.append(1), write(*a, **k))))
    Knowledge.open(resources, "1.1 Правило", cache)
    Knowledge.open(resources, "1.1 Правило", cache)
    assert len(writes) == 1
    Knowledge.open(resources, "1.1 Другое", cache)
    (resources / "keybinds.yml").write_text(KEYBINDS.replace("key: X", "key: Z", 1))
    Knowledge.open(resources, "1.1 Другое", cache)
    assert len(writes) == 3
    cache.write_bytes(b"not a database")
    Knowledge.open(resources, "1.1 Другое", cache)
    assert len(writes) == 4


def test_fast_answer_needs_a_checked_entry(kb):
    card = Card("faq", "faq1", "Какие лекарства лечат вирусы", "Иммурин", tags=("вирус",), checked=False)
    kb.set_extra([card])
    assert kb.fast_answer("какие лекарства лечат вирусы?", 0.6) is None
    kb.set_extra([Card(**{**card.__dict__, "checked": True})])
    assert kb.fast_answer("какие лекарства лечат вирусы?", 0.6).text == "Иммурин"
    assert kb.fast_answer("какие вирусы бывают у обезьян на борту", 0.6) is None


def test_curated_files_parse():
    cards = file_cards()
    assert len([c for c in cards if c.source == "faq"]) == 16 and not any(c.checked for c in cards)
    assert all("—" not in c.text for c in cards)
    (card,) = read_faq("q: вопрос\na: ответ: с двоеточием\nchecked: yes")
    assert (card.text, card.checked) == ("ответ: с двоеточием", True)


def test_rules_split_by_number():
    cards = rule_cards("📜 Раздел 1: Начало\nВводная.\n\n🚨 1.1 Гриф\nНельзя.")
    assert [c.key for c in cards][-1] == "1.1" and "Нельзя." in cards[-1].text
