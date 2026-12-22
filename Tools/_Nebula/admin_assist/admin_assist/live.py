from __future__ import annotations

import logging
import time
from collections.abc import Callable
from typing import Any

import httpx

from .config import Config

log = logging.getLogger(__name__)

MAX_CACHED = 200


class LiveApi:
    def __init__(self, config: Config, http: httpx.AsyncClient, *, clock: Callable[[], float] = time.monotonic) -> None:
        self._base = config.round_state_url.rsplit("/", 1)[0] + "/live" if config.round_state_url else ""
        self._token = config.round_state_token
        self._timeout = config.round_state_timeout_s
        self._ttl = config.live_cache_s
        self._http = http
        self._clock = clock
        self._cache: dict[tuple, tuple[float, dict]] = {}

    @property
    def enabled(self) -> bool:
        return bool(self._base and self._token)

    async def get(self, path: str, **params: Any) -> dict | None:
        key = (path, *sorted((k, str(v)) for k, v in params.items()))
        cached = self._cache.get(key)
        if cached is not None and self._clock() - cached[0] < self._ttl:
            return cached[1]
        try:
            response = await self._http.get(
                f"{self._base}/{path}",
                params={k: str(v) for k, v in params.items()},
                headers={"Authorization": f"SS14Token {self._token}"},
                timeout=self._timeout,
            )
            if response.status_code != 200:
                log.info("live %s: HTTP %s", path, response.status_code)
                return None
            data = response.json()
        except (httpx.HTTPError, ValueError) as e:
            log.warning("live %s: %s: %s", path, type(e).__name__, e)
            return None
        if not isinstance(data, dict):
            return None
        if len(self._cache) >= MAX_CACHED:
            self._cache.clear()
        self._cache[key] = (self._clock(), data)
        return data
