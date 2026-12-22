from __future__ import annotations

import json
import re

_FENCE = re.compile(r"^```\w*\s*|\s*```$")


class BadJson(Exception):
    ...


def read_object(text: str) -> dict:
    text = _FENCE.sub("", text.strip()).strip()
    start = text.find("{")
    if start < 0:
        raise BadJson("ответ не JSON")
    try:
        value, _ = json.JSONDecoder(strict=False).raw_decode(text[start:])
    except ValueError as e:
        raise BadJson(f"ответ не JSON: {e}") from None
    if not isinstance(value, dict):
        raise BadJson("ответ не JSON-объект")
    return value


def text_of(value: object) -> str:
    if value is None:
        return ""
    if isinstance(value, str):
        return value.strip() if value.strip().lower() not in ("null", "none") else ""
    if isinstance(value, list):
        return "; ".join(t for t in (text_of(v) for v in value) if t)
    if isinstance(value, dict):
        return "; ".join(f"{k}: {t}" for k, t in ((k, text_of(v)) for k, v in value.items()) if t)
    return str(value)


def list_of(value: object, limit: int = 8) -> list[str]:
    if isinstance(value, str):
        value = [value]
    if not isinstance(value, list):
        return []
    return [t for t in (text_of(v) for v in value) if t][:limit]
