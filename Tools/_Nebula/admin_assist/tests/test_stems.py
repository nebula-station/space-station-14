from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor

from admin_assist.stems import stem, stemmed


def test_stemming_is_safe_from_many_threads():
    words = [f"патронов{n} лечение{n} crafting{n} шлюзами{n}" for n in range(3000)]
    expected = [stemmed(w) for w in words[:50]]
    stem.cache_clear()
    with ThreadPoolExecutor(8) as pool:
        results = list(pool.map(stemmed, words))
    assert results[:50] == expected
