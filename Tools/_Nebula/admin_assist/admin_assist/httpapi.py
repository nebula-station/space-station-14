from __future__ import annotations

import asyncio
import hmac
import json
import logging
import time
from dataclasses import asdict

from .proofread import proofread
from .router import Chat
from .tips import choose

log = logging.getLogger(__name__)

MAX_HEAD = 8192
MAX_BODY = 8192
READ_TIMEOUT_S = 5.0
PER_ADMIN_S = 1.0
REASONS = {200: "OK", 400: "Bad Request", 401: "Unauthorized", 404: "Not Found", 429: "Too Many Requests", 500: "Internal Server Error"}


class HttpApi:
    def __init__(self, llm: Chat, token: str, *, clock=time.monotonic) -> None:
        self._llm = llm
        self._token = token
        self._clock = clock
        self._last: dict[str, float] = {}
        self._server: asyncio.Server | None = None

    @property
    def port(self) -> int:
        return self._server.sockets[0].getsockname()[1] if self._server else 0

    async def start(self, port: int) -> None:
        self._server = await asyncio.start_server(self._serve, "127.0.0.1", port)
        log.info("http: listening on 127.0.0.1:%s", self.port)

    async def close(self) -> None:
        if self._server is not None:
            self._server.close()
            await self._server.wait_closed()

    async def _serve(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        try:
            status, body = await asyncio.wait_for(self._answer(reader), 30)
        except (TimeoutError, asyncio.IncompleteReadError, asyncio.LimitOverrunError, ValueError, ConnectionError):
            status, body = 400, {"error": "bad request"}
        except Exception:
            log.exception("http: request failed")
            status, body = 500, {"error": "internal error"}
        data = json.dumps(body, ensure_ascii=False).encode("utf-8")
        head = f"HTTP/1.1 {status} {REASONS[status]}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {len(data)}\r\nConnection: close\r\n\r\n"
        try:
            writer.write(head.encode("ascii") + data)
            await writer.drain()
            writer.close()
            await writer.wait_closed()
        except ConnectionError:
            pass

    async def _answer(self, reader: asyncio.StreamReader) -> tuple[int, dict]:
        head = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), READ_TIMEOUT_S)
        if len(head) > MAX_HEAD:
            return 400, {"error": "bad request"}
        lines = head.decode("latin-1").split("\r\n")
        method, path, _ = lines[0].split(" ", 2)
        headers = {k.strip().lower(): v.strip() for k, _, v in (line.partition(":") for line in lines[1:] if line)}
        if not hmac.compare_digest(headers.get("authorization", "").encode(), f"SS14Token {self._token}".encode()):
            return 401, {"error": "unauthorized"}
        if method != "POST" or path not in ("/proofread", "/tip"):
            return 404, {"error": "not found"}
        size = int(headers.get("content-length", "0"))
        if not 0 < size <= MAX_BODY:
            return 400, {"error": "bad request"}
        data = json.loads(await asyncio.wait_for(reader.readexactly(size), READ_TIMEOUT_S))
        if not isinstance(data, dict):
            return 400, {"error": "bad request"}
        if path == "/tip":
            texts = data.get("texts")
            if not isinstance(texts, list) or not all(isinstance(t, str) for t in texts):
                return 400, {"error": "bad request"}
            return 200, {"tip": await choose(self._llm, texts)}
        text, admin = data.get("text"), str(data.get("admin", ""))
        if not isinstance(text, str) or not text.strip():
            return 400, {"error": "bad request"}
        now = self._clock()
        if now - self._last.get(admin, -PER_ADMIN_S) < PER_ADMIN_S:
            return 429, {"error": "too many requests"}
        self._last[admin] = now
        return 200, asdict(await proofread(self._llm, text))
