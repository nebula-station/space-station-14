from __future__ import annotations

import re
import threading
from collections.abc import Iterable

import pymorphy3

from .policy import edit_distance
from .stems import stem

MIN_LEN = 6
PREFIX = 5
RARE_DOCS = 20
_WORD = re.compile(r"[а-яёА-ЯЁ]+")


_MORPH: pymorphy3.MorphAnalyzer | None = None
_MORPH_LOCK = threading.Lock()


def russian_word(word: str) -> bool:
    global _MORPH
    with _MORPH_LOCK:
        if _MORPH is None:
            _MORPH = pymorphy3.MorphAnalyzer()
        return _MORPH.word_is_known(word)


def _norm(word: str) -> str:
    return word.lower().replace("ё", "е")


class Names:
    def __init__(self, known_stems: Iterable[str], name_words: Iterable[str], docs: dict[str, int] | None = None) -> None:
        self.known = frozenset(known_stems)
        docs = docs or {}
        self.names = frozenset(w for w in map(_norm, name_words) if len(w) >= MIN_LEN and docs.get(stem(w), 0) <= RARE_DOCS)

    @classmethod
    def of(cls, kb) -> "Names":
        db = kb._db
        db.execute("CREATE VIRTUAL TABLE IF NOT EXISTS temp.names_vocab USING fts5vocab(main, card_fts, row)")
        docs = {r[0]: r[1] for r in db.execute("SELECT term, doc FROM temp.names_vocab")}
        values = db.execute(
            "SELECT value FROM loc WHERE (key LIKE 'ent-%' AND key NOT LIKE '%.%') OR key LIKE 'reagent-name-%'"
        )
        words = {w for (v,) in values for w in _WORD.findall(v)}
        return cls(docs, words, docs)

    def suspects(self, text: str, sources: Iterable[str], said: str = "") -> list[tuple[str, str]]:
        mine = {stem(_norm(w)) for w in _WORD.findall(text)}
        near = {n for n in ({_norm(w) for s in sources for w in _WORD.findall(s)} & self.names) if stem(n) not in mine}
        theirs = {stem(_norm(w)) for w in _WORD.findall(said)}
        found: list[tuple[str, str]] = []
        for raw in dict.fromkeys(_WORD.findall(text)):
            word = _norm(raw)
            if len(word) < MIN_LEN or word in self.names or stem(word) in self.known or stem(word) in theirs:
                continue
            if russian_word(word):
                continue
            for name in sorted(near):
                if self._close(word, name):
                    found.append((raw, name))
                    break
        return found

    def _close(self, word: str, name: str) -> bool:
        if word[:PREFIX] != name[:PREFIX] or abs(len(word) - len(name)) > 2 or stem(word) == stem(name):
            return False
        shared = next((i for i, (x, y) in enumerate(zip(word, name)) if x != y), min(len(word), len(name)))
        if shared >= min(len(word), len(name)) - 2:
            return False
        limit = 1 if min(len(word), len(name)) <= 6 else 2
        return edit_distance(stem(word), stem(name)) <= limit or edit_distance(word, name) <= limit


_LOCK = threading.Lock()
_CACHE: dict[int, Names] = {}


def names_of(kb) -> Names | None:
    if kb is None:
        return None
    with _LOCK:
        if id(kb) not in _CACHE:
            _CACHE[id(kb)] = Names.of(kb)
        return _CACHE[id(kb)]
