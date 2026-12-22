from __future__ import annotations

from collections.abc import Mapping
from typing import Any

from .knowledge import Knowledge
from .knowledge.sources import PROTO, compact

MAX_TARGETS = 12


def resolve_items(kb: Knowledge, item: str, kinds: tuple[str, ...] = ("entity", "reagent")) -> list[tuple[str, str]]:
    item = item.strip()
    found = [(k, i) for k, i in kb.find_protos(item) if k in kinds]
    if found:
        return found
    for hit in kb.search(item, kinds=[PROTO], limit=30):
        kind, _, proto_id = hit.card.key.partition(":")
        if kind in kinds and (kind, proto_id) not in found:
            found.append((kind, proto_id))
    return found[:MAX_TARGETS]


def _as_list(value: Any) -> list:
    if value is None:
        return []
    return list(value) if isinstance(value, (list, tuple)) else [value]


def _recipe_result(recipe_id: str, data: Mapping) -> set[str]:
    out = {str(data["result"])} if data.get("result") else set()
    out |= {str(r) for r in (data.get("resultReagents") or {})}
    return out or {recipe_id}


def recipe_for(kb: Knowledge, item: str) -> list[str]:
    targets = resolve_items(kb, item)
    if not targets:
        return [f'Прототип "{item}" не найден. Попробуйте kb_search.']
    ids = {proto_id for _, proto_id in targets}
    names = {proto_id: kb.name(kind, proto_id) or proto_id for kind, proto_id in targets}
    lines = [f"Ищу рецепты для: {', '.join(f'{names[i]} ({i})' for i in sorted(ids))}"]

    recipes = {}
    for recipe_id, _, path in kb.protos.of("latheRecipe"):
        data = kb.merged("latheRecipe", recipe_id) or {}
        if not data.get("abstract") and _recipe_result(recipe_id, data) & ids:
            recipes[recipe_id] = (data, path)

    packs: dict[str, set[str]] = {}
    for pack_id, _, _ in kb.protos.of("latheRecipePack"):
        for recipe in _as_list((kb.merged("latheRecipePack", pack_id) or {}).get("recipes")):
            packs.setdefault(str(recipe), set()).add(pack_id)
    parents: dict[str, set[str]] = {}
    for pack_id, data, _ in kb.protos.of("latheRecipePack"):
        for parent in _as_list(data.get("parent")):
            parents.setdefault(str(parent), set()).add(pack_id)

    def with_children(found: set[str]) -> set[str]:
        todo, seen = list(found), set(found)
        while todo:
            for child in parents.get(todo.pop(), ()):
                if child not in seen:
                    seen.add(child)
                    todo.append(child)
        return seen

    lathes: list[tuple[str, set[str], set[str], set[str]]] = []
    if recipes:
        for lathe_id in kb.entities_with("Lathe", "EmagLatheRecipes"):
            components = (kb.merged("entity", lathe_id) or {}).get("components", {})
            lathe, emag = components.get("Lathe", {}), components.get("EmagLatheRecipes", {})
            static = {str(p) for p in _as_list(lathe.get("staticPacks"))}
            dynamic = {str(p) for p in _as_list(lathe.get("dynamicPacks"))}
            emagged = {str(p) for p in _as_list(emag.get("emagStaticPacks")) + _as_list(emag.get("emagDynamicPacks"))}
            lathes.append((lathe_id, static, dynamic, emagged))

    unlocks: dict[str, list[str]] = {}
    for tech_id, data, _ in kb.protos.of("technology"):
        for recipe in _as_list(data.get("recipeUnlocks")):
            unlocks.setdefault(str(recipe), []).append(f"{kb.name('technology', tech_id) or tech_id} ({data.get('discipline')}, тир {data.get('tier')})")

    for recipe_id, (data, path) in recipes.items():
        lines.append(f"Рецепт фабрикатора {recipe_id} [{path}]: материалы {compact(data.get('materials') or {}, 160)}")
        wanted = with_children(packs.get(recipe_id, set()))
        static = [i for i, s, _, _ in lathes if s & wanted]
        dynamic = [i for i, _, d, _ in lathes if d & wanted]
        emagged = [i for i, _, _, e in lathes if e & wanted]
        for label, group in (("сразу доступен в", static), ("после исследования в", dynamic), ("только после емага в", emagged)):
            if group:
                lines.append(f"  {label}: " + ", ".join(f"{kb.name('entity', i) or i} ({i})" for i in group[:8]))
        if recipe_id in unlocks:
            lines.append("  исследование: " + "; ".join(unlocks[recipe_id][:3]))
        if not (static or dynamic or emagged):
            lines.append("  ни один фабрикатор этот рецепт не содержит")
        extra = {k: v for k, v in data.items() if k in ("alertLevels", "alertLevel", "minAlertLevel", "access", "requiredAccess")}
        if extra:
            lines.append("  условия: " + compact(extra, 200))
    if not recipes:
        lines.append("Рецептов фабрикатора нет.")

    for craft_id, data, path in kb.protos.of("construction"):
        graph = data.get("graph")
        target = kb.merged("constructionGraph", str(graph)) if graph else None
        nodes = _as_list((target or {}).get("graph"))
        node = next((n for n in nodes if isinstance(n, dict) and n.get("node") == data.get("targetNode")), None)
        if craft_id in ids or (node and str(node.get("entity")) in ids):
            first = next((n for n in nodes if isinstance(n, dict) and n.get("node") == data.get("startNode")), {})
            lines.append(f"Крафт {craft_id} [{path}], граф {graph}: {compact(first.get('edges') or nodes, 400)}")
    for reaction_id, data, path in kb.protos.of("reaction"):
        if {str(p) for p in (data.get("products") or {})} & ids:
            lines.append(
                f"Реакция {reaction_id} [{path}]: {compact(data.get('reactants') or {}, 200)} -> {compact(data['products'], 120)}"
                + (f", нагрев от {data['minTemp']} К" if data.get("minTemp") else "")
            )
    for meal_id, data, path in kb.protos.of("microwaveMealRecipe"):
        if str(data.get("result")) in ids:
            lines.append(f"Готовка {meal_id} [{path}]: {compact({k: data[k] for k in ('solids', 'reagents', 'time') if k in data}, 250)}")
    for cargo_id, data, path in kb.protos.of("cargoProduct"):
        if str(data.get("product")) in ids:
            lines.append(f"Заказ в снабжении {cargo_id} [{path}]: {data.get('cost')} кредитов, группа {data.get('group', 'market')}")
    return lines


def uplink_info(kb: Knowledge, item: str) -> list[str]:
    ids = {proto_id for _, proto_id in resolve_items(kb, item, ("entity",))} | {item.strip()}
    lines = []
    for listing_id, _, path in kb.protos.of("listing"):
        data = kb.merged("listing", listing_id) or {}
        if listing_id not in ids and str(data.get("productEntity")) not in ids:
            continue
        shown = kb.name("entity", str(data.get("productEntity"))) or listing_id
        lines.append(
            f"{shown} ({listing_id}) [{path}]: цена {compact(data.get('cost') or {}, 100)}, "
            f"категории {compact(data.get('categories') or [], 120)}"
        )
        if data.get("conditions"):
            lines.append("  условия: " + compact(data["conditions"], 400))
        if len(lines) >= 20:
            break
    return lines or [f'В каталогах нет "{item}".']
