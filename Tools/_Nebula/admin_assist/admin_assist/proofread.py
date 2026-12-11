from __future__ import annotations

import re
from dataclasses import dataclass

from .kidmesh import KidMeshError
from .policy import edit_distance, fix_quotes, strip_dashes
from .render import load_prompt

FEATURE = "proofread"
MAX_CHARS = 1000
MAX_TOKENS = 1200
TIMEOUT_S = 3.0

_TOKEN = re.compile(r"https?://\S+|(?<!\S)/\S+|\[[^\[\]\n]*\]|[^\W_]+(?:[-'][^\W_]+)*")
_PLAIN_WORD = re.compile(r"[^\W\d_]+(?:[-'][^\W\d_]+)*")
_SEPARATOR = re.compile(r"[\s.,;:!?\"'()«»„“”…]*")
_DASHES = re.compile(r"[-—–―−‒]")
_SMILE = re.compile(r"[()]")
_ENDS = re.compile(r"[.!?…]")
_LATIN = re.compile(r"[A-Za-z]")
_PROTECTED = re.compile(r"https?://\S+|(?<!\S)/\S+")


@dataclass(frozen=True)
class Proofread:
    text: str
    words: int
    marks: int
    used_model: bool
    layout: str | None = None


def cleanup(text: str) -> str:
    out, at = [], 0
    for match in _PROTECTED.finditer(text):
        out += [strip_dashes(fix_quotes(text[at : match.start()])), match.group(0)]
        at = match.end()
    return "".join([*out, strip_dashes(fix_quotes(text[at:]))])


def _split(text: str) -> tuple[list[str], list[str]]:
    words, separators, at = [], [], 0
    for match in _TOKEN.finditer(text):
        separators.append(text[at : match.start()])
        words.append(match.group(0))
        at = match.end()
    separators.append(text[at:])
    return words, separators


def _yo(word: str) -> str:
    return word.lower().replace("ё", "е")


def _keep_word(old: str, new: str) -> str:
    if old == new or _yo(old) == _yo(new):
        return old
    if not _PLAIN_WORD.fullmatch(old) or not _PLAIN_WORD.fullmatch(new):
        return old
    if _LATIN.search(old) or _LATIN.search(new) or (len(old) > 1 and old.isupper()):
        return old
    if edit_distance(_yo(old), _yo(new)) > (1 if len(old) <= 4 else 2):
        return old
    if old[0].islower() and new[0].isupper():
        new = new[0].lower() + new[1:]
    elif old[0].isupper() and new[0].islower():
        new = new[0].upper() + new[1:]
    return new


def _keep_separator(old: str, new: str, *, last: bool) -> str:
    if old == new or not _SEPARATOR.fullmatch(new) or _SMILE.findall(old) != _SMILE.findall(new):
        return old
    if not _SEPARATOR.fullmatch(_DASHES.sub("", old)):
        return old
    if old.strip() and _DASHES.search(old) and not re.search(r"\s[-—–―−‒]+\s", old):
        return old
    if last and "." in new and "." not in old and "…" not in old:
        return old
    if not last and not old.strip() and not new:
        return old
    if _ENDS.findall(old) != _ENDS.findall(new):
        return old
    return new


def guard(original: str, edited: str) -> tuple[str, int, int] | None:
    old_words, old_separators = _split(original)
    new_words, new_separators = _split(edited.strip())
    if len(old_words) != len(new_words):
        return None
    words = [_keep_word(a, b) for a, b in zip(old_words, new_words)]
    ends = len(old_separators) - 1
    separators = [
        _keep_separator(a, b, last=n == ends) for n, (a, b) in enumerate(zip(old_separators, new_separators))
    ]
    text = separators[0] + "".join(w + s for w, s in zip(words, separators[1:]))
    fixed_words = sum(a != b for a, b in zip(old_words, words))
    fixed_marks = sum(a != b for a, b in zip(old_separators, separators))
    return text, fixed_words, fixed_marks


_EN = "`qwertyuiop[]asdfghjkl;'zxcvbnm,./~QWERTYUIOP{}ASDFGHJKL:\"ZXCVBNM<>?@#$^&"
_RU = "ёйцукенгшщзхъфывапролджэячсмитьбю.ЁЙЦУКЕНГШЩЗХЪФЫВАПРОЛДЖЭЯЧСМИТЬБЮ,\"№;:?"
_LAYOUT = str.maketrans(_EN, _RU)
_RU_BIGRAMS = frozenset(
    "ст но то на ен ов ни ра во ко ал ли по ре ос пр го от ро ка ер та не ет ит ан ол ак ом ор де ва те ло об "
    "ел да ль ес ла ри ти ть ат ин ле за ам до же мо ил ви ме он ве ся тр се ог ил ск ий ас ны ая ые да ть бу".split()
)
_EN_BIGRAMS = frozenset(
    "th he in er an re on at en nd ti es or te of ed is it al ar st to nt ng se ha as ou io le ve co me de hi ri "
    "ro ic ne ea ra ce li ch ll be ma si om ur ok".split()
)


def _bigram_share(text: str, known: frozenset[str]) -> float:
    pairs = [w[i : i + 2] for w in re.findall(r"[^\W\d_]+", text.lower()) for i in range(len(w) - 1)]
    return sum(p in known for p in pairs) / len(pairs) if pairs else 0.0


def wrong_layout(text: str) -> str | None:
    if re.search(r"[а-яё]", text, re.I) or len(_LATIN.findall(text)) < 4 or re.search(r"https?:|^/", text):
        return None
    converted = text.translate(_LAYOUT)
    russian, english = _bigram_share(converted, _RU_BIGRAMS), _bigram_share(text, _EN_BIGRAMS)
    words = re.findall(r"[^\W\d_]+", converted.lower())
    voiced = sum(bool(re.search(r"[аеёиоуыэюя]", w)) for w in words)
    if russian < 0.25 or russian <= english * 1.5 or voiced * 3 < len(words) * 2:
        return None
    return converted


async def proofread(llm, text: str) -> Proofread:
    original = text[:MAX_CHARS]
    layout = wrong_layout(original)
    if layout is not None:
        return Proofread(original, 0, 0, False, layout)
    try:
        result = await llm.chat(
            FEATURE,
            [{"role": "system", "content": load_prompt("proofread")}, {"role": "user", "content": original}],
            max_tokens=MAX_TOKENS,
            timeout=TIMEOUT_S,
            attempts=1,
            fallback=False,
        )
    except KidMeshError:
        return Proofread(cleanup(original), 0, 0, False)
    guarded = None if "�" in result.text else guard(original, result.text)
    if guarded is None:
        return Proofread(cleanup(original), 0, 0, True)
    fixed, words, marks = guarded
    return Proofread(cleanup(fixed), words, marks, True)
