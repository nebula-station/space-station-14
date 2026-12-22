from __future__ import annotations

import hashlib
import json
import logging
import re
from collections.abc import Iterable, Iterator, Mapping
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import yaml

log = logging.getLogger(__name__)

KNOWLEDGE_DIR = Path(__file__).resolve().parent.parent.parent / "knowledge"
FAQ, ISSUE, LOCALE, PROTO, KEYBIND, GUIDE, RULE = "faq", "issue", "locale", "proto", "keybind", "guide", "rule"
FORK_DIR = "_Nebula"
MAX_CARD = 600
MAX_CHUNK = 800

SKIPPED_TYPES = frozenset(
    "marking decal Tag soundCollection tile flavor stack dungeonRoom jobIcon statusIcon shader htnCompound chameleonOutfit "
    "loadout loadoutGroup startingGear roleLoadout emoteSounds weightedRandom playTimeTracker sourcePort sinkPort "
    "foodSequenceElement randomHumanoidSettings localizedDataset holiday latheCategory loadoutEffectGroup language accent "
    "parallax lobbyBackground ambientMusic navMapBlip font biomeTemplate gameMap gameMapPool wireLayout barSign "
    "speechSounds speechVerb typingIndicator damageModifierSet polymorph dungeonConfig entityTable".split()
)


@dataclass(frozen=True)
class Card:
    source: str
    key: str
    title: str
    text: str
    path: str = ""
    fork: bool = False
    checked: bool = True
    tags: tuple[str, ...] = ()


@dataclass
class Build:
    cards: list[Card] = field(default_factory=list)
    protos: dict[tuple[str, str], tuple[dict, str]] = field(default_factory=dict)
    loc: dict[str, tuple[str, str]] = field(default_factory=dict)
    components: list[tuple[str, str]] = field(default_factory=list)


class _Loader(getattr(yaml, "CSafeLoader", yaml.SafeLoader)):
    pass


def _tagged(loader: Any, suffix: str, node: yaml.Node) -> Any:
    if isinstance(node, yaml.MappingNode):
        return {"!type": suffix, **loader.construct_mapping(node, deep=True)}
    if isinstance(node, yaml.SequenceNode):
        return loader.construct_sequence(node, deep=True)
    return {"!type": suffix} if not node.value else loader.construct_scalar(node)


_Loader.add_multi_constructor("!type:", _tagged)
_Loader.add_multi_constructor("!", _tagged)


def fork_path(path: str) -> bool:
    return f"{FORK_DIR}/" in path


_FTL_LINE = re.compile(r"^(-?[A-Za-z][\w-]*)\s*=\s?(.*)$")
_FTL_ATTR = re.compile(r"^\s+\.([A-Za-z][\w-]*)\s*=\s?(.*)$")
_FTL_REF = re.compile(r"\{\s*(-?[A-Za-z][\w-]*(?:\.[\w-]+)?)\s*\}")
_FTL_STRING = re.compile(r"\{\s*\"([^\"]*)\"\s*\}")


def read_ftl(text: str) -> dict[str, str]:
    out: dict[str, str] = {}
    key = current = None
    for line in text.splitlines():
        if not line.strip() or line.startswith("#"):
            continue
        if match := _FTL_LINE.match(line):
            key = current = match.group(1)
            out[current] = match.group(2).strip()
        elif key is not None and (match := _FTL_ATTR.match(line)):
            current = f"{key}.{match.group(1)}"
            out[current] = match.group(2).strip()
        elif current is not None and line[0] in " \t":
            out[current] = f"{out[current]}\n{line.strip()}".strip()
    return out


def read_locale(root: Path) -> dict[str, tuple[str, str]]:
    loc: dict[str, tuple[str, str]] = {}
    for path in sorted(p for p in root.rglob("*.ftl") if p.is_file()):
        rel = path.relative_to(root.parent.parent).as_posix()
        try:
            entries = read_ftl(path.read_text(encoding="utf-8-sig"))
        except (OSError, UnicodeDecodeError) as e:
            log.warning("locale %s: %s", rel, e)
            continue
        for key, value in entries.items():
            loc[key] = (value, rel)
    return loc


def resolve(value: str, loc: Mapping[str, tuple[str, str]], depth: int = 4) -> str:
    def ref(match: re.Match) -> str:
        found = loc.get(match.group(1))
        return found[0] if found else match.group(0)

    value = _FTL_STRING.sub(r"\1", value)
    for _ in range(depth):
        new = _FTL_REF.sub(ref, value)
        if new == value:
            break
        value = new
    return value


def _load_yaml(text: str) -> Any:
    try:
        return yaml.load(text, Loader=_Loader)
    except yaml.YAMLError:
        if "\t" not in text:
            raise
        return yaml.load(text.replace("\t", " "), Loader=_Loader)


def read_prototypes(root: Path) -> dict[tuple[str, str], tuple[dict, str]]:
    out: dict[tuple[str, str], tuple[dict, str]] = {}
    for path in sorted(p for p in root.rglob("*.yml") if p.is_file()):
        rel = path.relative_to(root.parent).as_posix()
        try:
            data = _load_yaml(path.read_text(encoding="utf-8-sig"))
        except (OSError, UnicodeDecodeError, yaml.YAMLError) as e:
            log.warning("prototypes %s: %s", rel, str(e).splitlines()[0])
            continue
        for item in data if isinstance(data, list) else ():
            if isinstance(item, dict) and isinstance(item.get("type"), str) and isinstance(item.get("id"), (str, int)):
                out[(item["type"], str(item["id"]))] = (item, rel)
    return out


def parents_of(item: Mapping) -> list[str]:
    parent = item.get("parent", item.get("parents"))
    if parent is None:
        return []
    return [str(p) for p in parent] if isinstance(parent, list) else [str(parent)]


def _components(item: Mapping) -> dict[str, dict]:
    found = {}
    for component in item.get("components") or ():
        if isinstance(component, dict) and isinstance(component.get("type"), str):
            found[component["type"]] = {k: v for k, v in component.items() if k != "type"}
    return found


def merged(protos: Mapping[tuple[str, str], tuple[dict, str]], kind: str, proto_id: str, depth: int = 12) -> dict | None:
    entry = protos.get((kind, proto_id))
    if entry is None:
        return None
    item = entry[0]
    out: dict[str, Any] = {}
    components: dict[str, dict] = {}
    if depth > 0:
        for parent in reversed(parents_of(item)):
            base = merged(protos, kind, parent, depth - 1)
            if base is None:
                continue
            for name, value in base.pop("components", {}).items():
                components[name] = {**components.get(name, {}), **value}
            for key, value in base.items():
                if key not in ("id", "abstract", "parent", "parents", "type", "suffix"):
                    out[key] = value
    out.update({k: v for k, v in item.items() if k != "components"})
    for name, value in _components(item).items():
        components[name] = {**components.get(name, {}), **value}
    if components:
        out["components"] = components
    return out


def _entity_name(proto_id: str, data: Mapping, loc: Mapping[str, tuple[str, str]]) -> tuple[str, str]:
    name = loc.get(f"ent-{proto_id}", (None,))[0] or data.get("name") or ""
    desc = loc.get(f"ent-{proto_id}.desc", (None,))[0] or data.get("description") or ""
    return resolve(str(name), loc).strip(), resolve(str(desc), loc).strip()


def display_name(kind: str, proto_id: str, data: Mapping, loc: Mapping[str, tuple[str, str]]) -> tuple[str, str]:
    if kind == "entity":
        return _entity_name(proto_id, data, loc)
    name = data.get("name") or ""
    desc = data.get("desc") or data.get("description") or data.get("objective") or ""
    if isinstance(name, str) and name in loc:
        name = resolve(loc[name][0], loc)
    if isinstance(desc, str) and desc in loc:
        desc = resolve(loc[desc][0], loc)
    return str(name).strip(), str(desc).strip()


_CYRILLIC = re.compile(r"[а-яё]", re.I)


def russian_strings(value: Any) -> Iterator[str]:
    if isinstance(value, str):
        if _CYRILLIC.search(value):
            yield value
    elif isinstance(value, dict):
        for item in value.values():
            yield from russian_strings(item)
    elif isinstance(value, list):
        for item in value:
            yield from russian_strings(item)


def compact(value: Any, limit: int) -> str:
    text = json.dumps(value, ensure_ascii=False, separators=(", ", ": "), default=str)
    text = text.replace('"', "")
    return text if len(text) <= limit else text[: limit - 3] + "..."


_HIDDEN_KEYS = frozenset("type id parent parents name desc description abstract icon sprite color suffix components placement save".split())


def proto_card(kind: str, proto_id: str, data: Mapping, path: str, loc: Mapping[str, tuple[str, str]]) -> Card:
    name, desc = display_name(kind, proto_id, data, loc)
    parts = [f"{kind} {proto_id}"]
    if desc:
        parts.append(desc)
    parts += [s for s in dict.fromkeys(russian_strings(data)) if s not in (name, desc)][:4]
    details = {k: v for k, v in data.items() if k not in _HIDDEN_KEYS}
    if details:
        parts.append(compact(details, 300))
    if components := data.get("components"):
        parts.append("компоненты: " + ", ".join(list(components)[:25]))
    return Card(PROTO, f"{kind}:{proto_id}", name or proto_id, "\n".join(parts)[:MAX_CARD], path, fork_path(path))


_KEBAB = re.compile(r"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")


def keybind_cards(path: Path, loc: Mapping[str, tuple[str, str]]) -> list[Card]:
    try:
        data = _load_yaml(path.read_text(encoding="utf-8-sig"))
    except (OSError, yaml.YAMLError) as e:
        log.warning("keybinds: %s", e)
        return []
    cards = []
    for bind in (data or {}).get("binds") or ():
        function = bind.get("function")
        if not function or not bind.get("key"):
            continue
        keys = [str(bind[m]) for m in ("mod1", "mod2", "mod3") if bind.get(m)] + [str(bind["key"])]
        label = "ui-options-function-" + _KEBAB.sub("-", function).lower()
        name = resolve(loc[label][0], loc) if label in loc else function
        text = f"Клавиша по умолчанию: {'+'.join(keys)}. Действие {function}. Меняется в настройках управления."
        cards.append(Card(KEYBIND, function, f"Управление: {name}", text, "keybinds.yml"))
    return cards


_TAG = re.compile(r"<[^>]*>|\[/?[a-z]+(?:=[^\]]*)?/?\]|\[[a-z]+=[^\]]*\]", re.I)
_XML_COMMENT = re.compile(r"<!--.*?-->", re.S)


def guide_cards(root: Path) -> list[Card]:
    cards = []
    for path in sorted(p for p in root.rglob("*.xml") if p.is_file()):
        rel = path.relative_to(root.parent).as_posix()
        try:
            text = path.read_text(encoding="utf-8-sig")
        except (OSError, UnicodeDecodeError):
            continue
        text = _TAG.sub("", _XML_COMMENT.sub("", text))
        heading, chunk, number = path.stem, "", 0

        def flush() -> None:
            nonlocal chunk, number
            if chunk.strip():
                number += 1
                cards.append(Card(GUIDE, f"{rel}#{number}", heading, chunk.strip(), rel, fork_path(rel)))
            chunk = ""

        for line in (raw.strip() for raw in text.splitlines()):
            if line.startswith("#"):
                flush()
                heading = f"{path.stem}: {line.lstrip('# ')}"
            elif line:
                for at in range(0, len(line), MAX_CHUNK):
                    piece = line[at : at + MAX_CHUNK]
                    if len(chunk) + len(piece) > MAX_CHUNK:
                        flush()
                    chunk += piece + "\n"
        flush()
    return cards


_RULE = re.compile(r"^\W*(\d+(?:\.\d+)*)\.?\s+(.+)$")


def rule_cards(text: str) -> list[Card]:
    cards, number, title, body = [], "", "", []

    def flush() -> None:
        if title or body:
            full = "\n".join([title, *body]).strip()
            cards.append(Card(RULE, number or f"p{len(cards) + 1}", f"Правило {number}: {title}" if number else title or "Правила", full[:1500]))

    for line in (raw.strip() for raw in text.splitlines()):
        if not line:
            continue
        if match := _RULE.match(line):
            flush()
            number, title, body = match.group(1), match.group(2), []
        else:
            body.append(line)
    flush()
    return cards


def read_faq(text: str, source: str = FAQ) -> list[Card]:
    cards = []
    for block in re.split(r"\n\s*\n", text.strip()):
        fields: dict[str, str] = {}
        for line in block.splitlines():
            key, sep, value = line.partition(":")
            if sep and key.strip() in ("q", "a", "checked", "tags", "status"):
                fields[key.strip()] = value.strip()
        if fields.get("q") and (fields.get("a") or source == ISSUE):
            answer = fields.get("a", "")
            if fields.get("status"):
                answer = f"{answer} Статус: {fields['status']}.".strip()
            tags = tuple(t.strip() for t in fields.get("tags", "").split(",") if t.strip())
            checked = fields.get("checked", "no").lower() == "yes"
            cards.append(Card(source, f"{source}{len(cards) + 1}", fields["q"], answer, f"{source}.ru.txt", True, checked, tags))
    return cards


def file_cards(directory: Path = KNOWLEDGE_DIR) -> list[Card]:
    cards = []
    for name, source in (("faq.ru.txt", FAQ), ("known_issues.ru.txt", ISSUE)):
        path = directory / name
        if path.is_file():
            cards += read_faq(path.read_text(encoding="utf-8"), source)
    return cards


def locale_cards(loc: Mapping[str, tuple[str, str]], used: Iterable[str]) -> list[Card]:
    skip = set(used)
    cards = []
    for key, (value, path) in loc.items():
        base = key.partition(".")[0]
        if base.startswith(("ent-", "ui-options-")) or base in skip or not _CYRILLIC.search(value):
            continue
        cards.append(Card(LOCALE, key, key, resolve(value, loc)[:MAX_CARD], path, fork_path(path)))
    return cards


def build(resources: Path, rules: str, *, guide: Path | None = None) -> Build:
    out = Build()
    out.loc = read_locale(resources / "Locale" / "ru-RU")
    out.protos = read_prototypes(resources / "Prototypes")
    used: set[str] = set()
    for (kind, proto_id), (item, path) in out.protos.items():
        if kind in SKIPPED_TYPES or item.get("abstract"):
            continue
        data = merged(out.protos, kind, proto_id) or {}
        used.update(v for v in (item.get("name"), item.get("desc"), item.get("description")) if isinstance(v, str))
        if kind == "entity":
            out.components += [(name, proto_id) for name in data.get("components", {})]
        out.cards.append(proto_card(kind, proto_id, data, path, out.loc))
    out.cards += keybind_cards(resources / "keybinds.yml", out.loc)
    guide = guide or resources / "ServerInfo"
    if guide.is_dir():
        out.cards += guide_cards(guide)
    out.cards += locale_cards(out.loc, used)
    out.cards += rule_cards(rules)
    return out


def content_hash(resources: Path, rules: str, *, guide: Path | None = None) -> str:
    digest = hashlib.sha256(rules.encode("utf-8"))
    roots = [resources / "Locale" / "ru-RU", resources / "Prototypes", guide or resources / "ServerInfo"]
    for root in roots:
        for path in sorted(p for p in root.rglob("*") if p.suffix in (".ftl", ".yml", ".xml") and p.is_file()):
            stat = path.stat()
            digest.update(f"{path.relative_to(root).as_posix()}:{stat.st_size}:".encode())
            digest.update(path.read_bytes())
    keybinds = resources / "keybinds.yml"
    if keybinds.is_file():
        digest.update(keybinds.read_bytes())
    digest.update(Path(__file__).read_bytes())
    return digest.hexdigest()
