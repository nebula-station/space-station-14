from __future__ import annotations

import re
import threading
from functools import lru_cache

import snowballstemmer

_LOCAL = threading.local()
_WORD = re.compile(r"[^\W_]+")
_CYRILLIC = re.compile(r"[а-яё]")


@lru_cache(maxsize=100_000)
def stem(word: str) -> str:
    word = word.lower().replace("ё", "е")
    if not hasattr(_LOCAL, "ru"):
        _LOCAL.ru, _LOCAL.en = snowballstemmer.stemmer("russian"), snowballstemmer.stemmer("english")
    return (_LOCAL.ru if _CYRILLIC.search(word) else _LOCAL.en).stemWord(word)


def words(text: str) -> list[str]:
    return _WORD.findall(text.lower())


def stemmed(text: str) -> list[str]:
    return [stem(w) for w in words(text)]
