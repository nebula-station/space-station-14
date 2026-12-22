from __future__ import annotations

from collections.abc import Sequence

from .kidmesh import KidMeshError
from .render import load_prompt

FEATURE = "tips"
TIPS = ("mechanics", "complaint", "whoami", "bug")
MAX_MESSAGES = 3
MAX_CHARS = 600
TIMEOUT_S = 8.0


async def choose(llm, texts: Sequence[str]) -> str | None:
    lines = [t.strip()[:MAX_CHARS] for t in texts if t and t.strip()][-MAX_MESSAGES:]
    if not lines:
        return None
    try:
        result = await llm.chat(
            FEATURE,
            [{"role": "system", "content": load_prompt("tips")}, {"role": "user", "content": "\n".join(f"- {t}" for t in lines)}],
            max_tokens=10,
            timeout=TIMEOUT_S,
            attempts=1,
            fallback=False,
        )
    except KidMeshError:
        return None
    word = result.text.strip().strip(".\"'`").lower()
    return word if word in TIPS else None
