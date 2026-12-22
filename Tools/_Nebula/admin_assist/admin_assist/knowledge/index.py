from __future__ import annotations

import json
import logging
import math
import os
import re
import sqlite3
import threading
from collections.abc import Iterable, Iterator, Mapping, Sequence
from dataclasses import dataclass
from functools import lru_cache
from pathlib import Path

from ..slang import expand, slang
from ..stems import stemmed, words
from . import sources
from .sources import FAQ, GUIDE, ISSUE, KEYBIND, LOCALE, PROTO, RULE, Card

log = logging.getLogger(__name__)

PRIORITY = {FAQ: 2.0, ISSUE: 1.8, KEYBIND: 1.5, RULE: 1.2, PROTO: 1.0, GUIDE: 1.0, LOCALE: 0.75}
FORK_BONUS = 1.2
MAX_CARDS = 12
MAX_TOTAL = 6000
CANDIDATES = 400
MIN_COVERAGE = 0.2

_STOP = frozenset(
    stem
    for stem in stemmed(
        "и в во не что он на я с со как а то все она так его но да ты к у же вы за бы по только ее мне было вот от меня "
        "еще нет о из ему теперь когда даже ну вдруг ли если уже или ни быть был него до вас нибудь опять уж вам ведь там "
        "потом себя ничего ей может они тут где есть надо ней для мы тебя их чем была сам чтоб без будто чего раз тоже себе "
        "под будет ж тогда кто этот того потому этого какой совсем ним здесь этом один почти мой тем чтобы нее сейчас были "
        "куда зачем всех никогда можно при наконец два об другой хоть после над больше тот через эти нас про всего них какая "
        "много разве три эту моя свою этой перед иногда лучше чуть том нельзя такой им более всегда конечно всю между "
        "которые пожалуйста здравствуйте привет админ подскажите скажите the a an is are to of how what do i in on"
    )
)

SCHEMA = """
CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
CREATE TABLE card (id INTEGER PRIMARY KEY, source TEXT, key TEXT, title TEXT, text TEXT, path TEXT, fork INTEGER, checked INTEGER, tags TEXT);
CREATE INDEX card_key ON card (source, key);
CREATE VIRTUAL TABLE card_fts USING fts5 (title, text, content='', tokenize='unicode61');
CREATE TABLE proto (kind TEXT, id TEXT, path TEXT, data TEXT, PRIMARY KEY (kind, id));
CREATE INDEX proto_id ON proto (id);
CREATE TABLE loc (key TEXT PRIMARY KEY, value TEXT, path TEXT, lowered TEXT);
CREATE TABLE component (name TEXT, id TEXT);
CREATE INDEX component_name ON component (name);
CREATE TABLE ru (key TEXT, value TEXT, path TEXT, lowered TEXT);
"""


@dataclass(frozen=True)
class Hit:
    card: Card
    score: float
    coverage: float


def query_terms(*queries: str) -> list[str]:
    terms: dict[str, None] = {}
    for query in queries:
        for raw, stem in zip(words(expand(query)), stemmed(expand(query))):
            if stem not in _STOP and (len(raw) >= 3 or raw.isdigit() or raw in slang()):
                terms[stem] = None
    return list(terms)


class _Protos(Mapping):
    def __init__(self, knowledge: Knowledge) -> None:
        self._knowledge = knowledge
        self._read = lru_cache(maxsize=4000)(self._read_row)

    def _read_row(self, key: tuple[str, str]) -> tuple[dict, str] | None:
        row = self._knowledge._db.execute("SELECT data, path FROM proto WHERE kind = ? AND id = ?", key).fetchone()
        return (json.loads(row["data"]), row["path"]) if row else None

    def __getitem__(self, key: tuple[str, str]) -> tuple[dict, str]:
        found = self._read(key)
        if found is None:
            raise KeyError(key)
        return found

    def __iter__(self) -> Iterator[tuple[str, str]]:
        return iter([(r["kind"], r["id"]) for r in self._knowledge._db.execute("SELECT kind, id FROM proto")])

    def __len__(self) -> int:
        return self._knowledge._db.execute("SELECT count(*) FROM proto").fetchone()[0]

    def of(self, kind: str) -> Iterator[tuple[str, dict, str]]:
        for row in self._knowledge._db.execute("SELECT id, data, path FROM proto WHERE kind = ?", (kind,)).fetchall():
            yield row["id"], json.loads(row["data"]), row["path"]


class _Loc(Mapping):
    def __init__(self, knowledge: Knowledge) -> None:
        self._knowledge = knowledge

    def __getitem__(self, key: str) -> tuple[str, str]:
        row = self._knowledge._db.execute("SELECT value, path FROM loc WHERE key = ?", (key,)).fetchone()
        if row is None:
            raise KeyError(key)
        return row["value"], row["path"]

    def __iter__(self) -> Iterator[str]:
        return iter([r["key"] for r in self._knowledge._db.execute("SELECT key FROM loc")])

    def __len__(self) -> int:
        return self._knowledge._db.execute("SELECT count(*) FROM loc").fetchone()[0]


class Knowledge:
    def __init__(self, path: Path, extra: Iterable[Card] = ()) -> None:
        self.path = path
        self._local = threading.local()
        self._extra = list(extra)
        self._total = self._db.execute("SELECT count(*) FROM card").fetchone()[0]
        self.protos = _Protos(self)
        self.loc = _Loc(self)

    @property
    def _db(self) -> sqlite3.Connection:
        conn = getattr(self._local, "conn", None)
        if conn is None:
            conn = self._local.conn = sqlite3.connect(f"file:{self.path}?mode=ro", uri=True)
            conn.row_factory = sqlite3.Row
        return conn

    @classmethod
    def open(cls, resources: Path, rules: str, cache: Path, *, guide: Path | None = None) -> Knowledge:
        digest = sources.content_hash(resources, rules, guide=guide)
        if cls._hash(cache) != digest:
            cls.write(cache, sources.build(resources, rules, guide=guide), digest)
        else:
            log.info("knowledge: the index is up to date")
        return cls(cache, sources.file_cards())

    @staticmethod
    def _hash(path: Path) -> str | None:
        if not path.is_file():
            return None
        try:
            conn = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
            try:
                row = conn.execute("SELECT value FROM meta WHERE key = 'hash'").fetchone()
            finally:
                conn.close()
        except sqlite3.DatabaseError:
            return None
        return row[0] if row else None

    @staticmethod
    def write(path: Path, built: sources.Build, digest: str = "") -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        temp = path.with_suffix(f".{os.getpid()}.tmp")
        temp.unlink(missing_ok=True)
        conn = sqlite3.connect(temp)
        try:
            conn.executescript(SCHEMA)
            for n, card in enumerate(built.cards, 1):
                conn.execute(
                    "INSERT INTO card VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)",
                    (n, card.source, card.key, card.title, card.text, card.path, card.fork, card.checked, ",".join(card.tags)),
                )
                conn.execute(
                    "INSERT INTO card_fts (rowid, title, text) VALUES (?, ?, ?)",
                    (n, " ".join(stemmed(f"{card.title} {card.key}")), " ".join(stemmed(card.text))),
                )
            conn.executemany(
                "INSERT INTO proto VALUES (?, ?, ?, ?)",
                ((k, i, p, json.dumps(d, ensure_ascii=False, default=str)) for (k, i), (d, p) in built.protos.items()),
            )
            conn.executemany(
                "INSERT INTO loc VALUES (?, ?, ?, ?)", ((k, v, p, v.lower()) for k, (v, p) in built.loc.items())
            )
            conn.executemany(
                "INSERT INTO ru VALUES (?, ?, ?, ?)",
                (
                    (f"{kind}:{proto_id}", value, path, value.lower())
                    for (kind, proto_id), (data, path) in built.protos.items()
                    for value in dict.fromkeys(sources.russian_strings(data))
                ),
            )
            conn.executemany("INSERT INTO component VALUES (?, ?)", built.components)
            conn.execute("INSERT INTO meta VALUES ('hash', ?)", (digest,))
            conn.commit()
        finally:
            conn.close()
        os.replace(temp, path)
        log.info("knowledge: %s cards, %s prototypes, %s locale strings", len(built.cards), len(built.protos), len(built.loc))

    def set_extra(self, cards: Iterable[Card]) -> None:
        self._extra = list(cards)

    @property
    def curated(self) -> list[Card]:
        return list(self._extra)

    def _frequency(self, term: str) -> int:
        row = self._db.execute("SELECT count(*) FROM card_fts WHERE card_fts MATCH ?", (f'"{term}"',)).fetchone()
        return row[0] + sum(term in stemmed(f"{c.title} {c.text}") for c in self._extra)

    def search(self, *queries: str, kinds: Sequence[str] | None = None, limit: int = MAX_CARDS) -> list[Hit]:
        terms = query_terms(*queries)
        if not terms:
            return []
        weight = {t: math.log(1 + self._total / (1 + self._frequency(t))) for t in terms}
        total = sum(weight.values()) or 1.0
        match = " OR ".join(f'"{t}"' for t in terms)
        numbers = {n for q in queries for n in re.findall(r"\d+(?:\.\d+)+", q)}
        where, args = "card_fts MATCH ?", [match]
        if kinds is not None:
            where += f" AND c.source IN ({','.join('?' * len(kinds))})"
            args += list(kinds)
        rows = self._db.execute(
            "SELECT c.*, bm25(card_fts, 4.0, 1.0) AS rank FROM card_fts JOIN card c ON c.id = card_fts.rowid"
            f" WHERE {where} ORDER BY rank LIMIT ?",
            (*args, CANDIDATES),
        ).fetchall()
        cards = [
            Card(r["source"], r["key"], r["title"], r["text"], r["path"], bool(r["fork"]), bool(r["checked"]),
                 tuple(t for t in r["tags"].split(",") if t))
            for r in rows
        ]  # fmt: skip
        hits = []
        for card in [*self._extra, *cards]:
            if kinds is not None and card.source not in kinds:
                continue
            title = set(stemmed(f"{card.title} {card.key} {' '.join(card.tags)}"))
            body = set(stemmed(card.text))
            covered = sum(w for t, w in weight.items() if t in title or t in body) / total
            if covered < MIN_COVERAGE:
                continue
            in_title = sum(w for t, w in weight.items() if t in title) / total
            precision = sum(t in title for t in terms) / max(1, len(title - _STOP))
            score = (covered + in_title + 0.5 * precision) * PRIORITY.get(card.source, 1.0)
            if card.fork and card.source not in (FAQ, ISSUE):
                score *= FORK_BONUS
            if card.source == RULE and card.key in numbers:
                score += 5
            hits.append(Hit(card, score, covered))
        hits.sort(key=lambda h: -h.score)
        return hits[:limit]

    def fast_answer(self, question: str, threshold: float) -> Card | None:
        asked = set(query_terms(question))
        if not asked:
            return None
        best: tuple[float, Card] | None = None
        for card in self._extra:
            if card.source != FAQ or not card.checked:
                continue
            known = set(query_terms(card.title, *card.tags))
            if not known:
                continue
            shared = len(asked & known)
            score = 2 * shared / (len(asked) + len(known))
            if shared >= 2 and (best is None or score > best[0]):
                best = (score, card)
        return best[1] if best and best[0] >= threshold else None

    def get(self, source: str, key: str) -> Card | None:
        for card in self._extra:
            if (card.source, card.key) == (source, key):
                return card
        row = self._db.execute("SELECT * FROM card WHERE source = ? AND key = ?", (source, key)).fetchone()
        return Card(row["source"], row["key"], row["title"], row["text"], row["path"], bool(row["fork"])) if row else None

    def find_protos(self, proto_id: str) -> list[tuple[str, str]]:
        rows = self._db.execute("SELECT kind, id FROM proto WHERE id = ? COLLATE NOCASE", (proto_id,)).fetchall()
        return [(r["kind"], r["id"]) for r in rows]

    def entities_with(self, *components: str) -> list[str]:
        marks = ", ".join("?" * len(components))
        rows = self._db.execute(f"SELECT DISTINCT id FROM component WHERE name IN ({marks}) ORDER BY id", components)
        return [r["id"] for r in rows.fetchall()]

    def merged(self, kind: str, proto_id: str) -> dict | None:
        return sources.merged(self.protos, kind, proto_id)

    def name(self, kind: str, proto_id: str) -> str:
        data = self.merged(kind, proto_id)
        return sources.display_name(kind, proto_id, data, self.loc)[0] if data else ""

    def loc_search(self, text: str, limit: int = 12) -> list[tuple[str, str, str]]:
        needle = re.sub(r"\s+", " ", text.lower()).strip()
        if len(needle) < 3:
            return []
        pattern = f"%{needle.replace('%', '').replace('_', ' ')}%"
        rows = self._db.execute("SELECT key, value, path FROM loc WHERE lowered LIKE ? LIMIT ?", (pattern, limit)).fetchall()
        found = [(r["key"], r["value"], r["path"]) for r in rows]
        rows = self._db.execute("SELECT key, value, path FROM ru WHERE lowered LIKE ? LIMIT ?", (pattern, limit - len(found)))
        found += [(r["key"], r["value"], r["path"]) for r in rows.fetchall()]
        return found
