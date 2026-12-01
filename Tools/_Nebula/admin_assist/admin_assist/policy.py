from __future__ import annotations

import re
import unicodedata
from collections.abc import Iterable, Sequence
from difflib import SequenceMatcher

MAX_DRAFT = 300
MAX_SENTENCES = 3
LEAK_RUN = 20

_QUOTES = str.maketrans({"«": '"', "»": '"', "„": '"', "“": '"', "”": '"', "‟": '"', "‘": "'", "’": "'"})
_DASH = "—–―−‒"
_RANGE = re.compile(rf"(?<=\d)\s*[{_DASH}]\s*(?=\d)|(?<=\d)\s+-\s+(?=\d)")
_LINE_START = re.compile(rf"(?m)^[ \t]*(?:[{_DASH}]+[ \t]*|-{{1,2}}[ \t]+)")
_BEFORE_IS = re.compile(rf"\s+(?:[{_DASH}]+|-{{1,2}})\s+(?=(?:это|значит|вот)\b)", re.I)
_AFTER_MARK = re.compile(rf"(?<=[,:;.!?])[ \t]+(?:[{_DASH}]+|-{{1,2}})[ \t]+")
_SPACED = re.compile(rf"[ \t]+(?:[{_DASH}]+|-{{1,2}})[ \t]+")
_SPACED_END = re.compile(rf"[ \t]+(?:[{_DASH}]+|-{{1,2}})[ \t]*$", re.M)
_TIGHT = re.compile(rf"[ \t]*[{_DASH}]+[ \t]*")
_ANY_DASH = re.compile(rf"[{_DASH}]|(?<=\s)-{{1,2}}(?=\s)|(?m:^-{{1,2}}(?=\s))")

_PLEASE_WAIT = re.compile(
    r"подожди(?:те)?\b|ожида(?:й|йте|ем)\b|ждите\b|тикет\s+принят|скоро\s+(?:вам\s+)?ответ|разбира(?:юсь|емся)\b|"
    r"посмотрю\s+и\s+отвечу|минут(?:ку|очку)\b|секунд(?:у|очку)\b",
    re.I,
)
_PROMISE = re.compile(
    r"\b(?:сейчас|скоро|обязательно)\s+(?:\w+\s+)?(?:выда|сдела|отправ|верн|исправ|почин|накаж|забан|разбер|переда)\w*|"
    r"\b(?:мы|я)\s+(?:выда(?:м|дим)|сдела(?:ю|ем)|отправ(?:лю|им)|верн(?:у|ем|ём)|исправ(?:лю|им)|почин(?:ю|им)|накаж(?:у|ем)|забан(?:ю|им)|переда(?:м|дим))\b",
    re.I,
)
_ROLE_WORDS = re.compile(
    r"\b(?:антаг\w*|предател\w*|трейтор\w*|нюк\w*|ядерн\w+ оператив\w*|агент\w* синдик\w*|синдик\w*|культ\w*|генокрад\w*|"
    r"ниндз\w*|револ\w*|повстан\w*|вампир\w*|еретик\w*|маг(?:а|у|ом)?|волшебник\w*|зомби|спящ\w+ агент\w*)\b",
    re.I,
)
_WORD = re.compile(r"[^\W\d_]+")


def fix_quotes(text: str) -> str:
    return text.translate(_QUOTES).replace("…", "...")


def has_dash(text: str) -> bool:
    return bool(_ANY_DASH.search(_RANGE.sub("-", text)))


def strip_dashes(text: str) -> str:
    text = _RANGE.sub("-", text)
    text = _LINE_START.sub("", text)
    text = _BEFORE_IS.sub(" ", text)
    text = _AFTER_MARK.sub(" ", text)
    text = _SPACED_END.sub("", text)
    text = _SPACED.sub(", ", text)
    return _TIGHT.sub(", ", text) if any(d in text for d in _DASH) else text


def plain(text: str) -> str:
    return strip_dashes(fix_quotes(text))


def has_replacement_chars(text: str) -> bool:
    return "�" in text


def mostly_cyrillic(text: str) -> bool:
    letters = [c for c in text if c.isalpha()]
    if not letters:
        return False
    russian = sum("CYRILLIC" in unicodedata.name(c, "") for c in letters)
    return russian * 2 > len(letters)


def please_wait(text: str) -> bool:
    return bool(_PLEASE_WAIT.search(text))


def promises(text: str) -> bool:
    return bool(_PROMISE.search(text))


def _norm(text: str) -> str:
    return " ".join(text.lower().replace("ё", "е").split())


def leaks(draft: str, internal: Iterable[str], known: Iterable[str] = ()) -> bool:
    said = _norm(draft)
    public = _norm(" ".join(known))
    for secret in internal:
        secret = _norm(secret)
        if len(secret) < LEAK_RUN:
            continue
        for match in SequenceMatcher(None, said, secret, autojunk=False).get_matching_blocks():
            run = said[match.a : match.a + match.size]
            if match.size >= LEAK_RUN and run.strip() not in public:
                return True
    return False


def _mentions(name: str, text: str) -> bool:
    return bool(re.search(rf"(?<![\w]){re.escape(name.lower())}(?![\w])", text))


def foreign_names(draft: str, names: Sequence[str], player_texts: Sequence[str], own: Sequence[str]) -> list[str]:
    said = draft.lower()
    asked = " ".join(player_texts).lower()
    mine = {n.lower() for n in own}
    found = []
    for name in names:
        if name.lower() in mine:
            continue
        parts = {name, *(p for p in name.split() if len(p) >= 4)}
        if any(_mentions(p, said) and not _mentions(p, asked) for p in parts):
            found.append(name)
    return found


def role_next_to_name(draft: str, names: Sequence[str], own: Sequence[str]) -> bool:
    mine = {n.lower() for n in own}
    for sentence in re.split(r"(?<=[.!?])\s+|\n", draft):
        if not _ROLE_WORDS.search(sentence):
            continue
        for name in names:
            if name.lower() not in mine and _mentions(name, sentence.lower()):
                return True
    return False


def sentences(text: str) -> list[str]:
    return [s for s in re.split(r"(?<=[.!?])\s+", text.strip()) if s]


def cut_at_sentence(text: str, limit: int) -> str:
    if len(text) <= limit:
        return text
    head = text[:limit]
    ends = [m.end() for m in re.finditer(r"[.!?](?=\s|$)", head)]
    if ends and ends[-1] >= limit // 3:
        return head[: ends[-1]]
    space = head.rfind(" ")
    return (head[:space] if space > 0 else head).rstrip(" ,;:")


def draft_problems(
    draft: str,
    *,
    kind: str,
    internal: Sequence[str] = (),
    player_texts: Sequence[str] = (),
    public_texts: Sequence[str] = (),
    names: Sequence[str] = (),
    own: Sequence[str] = (),
) -> list[str]:
    problems = []
    if has_replacement_chars(draft):
        problems.append("в черновике битые символы")
    if not mostly_cyrillic(draft):
        problems.append("черновик не на русском")
    if kind != "request" and please_wait(draft):
        problems.append("в черновике просьба подождать вместо ответа")
    if promises(draft):
        problems.append("черновик обещает действие")
    if len(draft) > MAX_DRAFT:
        problems.append(f"черновик длиннее {MAX_DRAFT} символов")
    if leaks(draft, internal, public_texts):
        problems.append("черновик повторяет скрытое сообщение админов")
    if foreign := foreign_names(draft, names, player_texts, own):
        problems.append("черновик называет тех, о ком игрок не писал: " + ", ".join(foreign[:3]))
    if role_next_to_name(draft, names, own):
        problems.append("черновик раскрывает роль другого игрока")
    if has_dash(fix_quotes(draft)):
        problems.append("в черновике тире: перестрой фразу без тире, не заменяй его дефисом")
    return problems


SOFT = ("в черновике тире", "черновик длиннее")


def hard(problems: Iterable[str]) -> list[str]:
    return [p for p in problems if not p.startswith(SOFT)]


def edit_distance(a: str, b: str) -> int:
    if a == b:
        return 0
    previous = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        row = [i]
        for j, cb in enumerate(b, 1):
            row.append(min(previous[j] + 1, row[j - 1] + 1, previous[j - 1] + (ca != cb)))
        previous = row
    return previous[-1]
