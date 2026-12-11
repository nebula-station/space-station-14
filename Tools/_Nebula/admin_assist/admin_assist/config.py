from __future__ import annotations

import tomllib
from collections.abc import Mapping
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, BinaryIO

TIERS = ("main", "fast", "fallback", "small", "tiny")
EFFORTS = ("none", "low", "medium", "high")

DEFAULT_FEATURES: dict[str, tuple[str, str]] = {
    "ahelp_router": ("fast", "none"),
    "ahelp_answer": ("main", "low"),
    "ahelp_agent": ("main", "low"),
    "ahelp_bug": ("main", "low"),
    "ahelp_request": ("small", "none"),
    "ahelp_complaint": ("main", "low"),
    "claim_check": ("fast", "none"),
    "log_digest": ("main", "none"),
    "ahelp_ask": ("main", "low"),
    "proposals": ("small", "none"),
    "done_typing": ("small", "none"),
    "proofread": ("small", "none"),
    "tips": ("tiny", "none"),
}

BUDGET_EXEMPT = frozenset(
    {"ahelp_router", "ahelp_answer", "ahelp_bug", "ahelp_request", "ahelp_complaint", "claim_check"}
)
AUTO_MODES = ("off", "triage", "prepare", "urgent", "all")
AGENT_PROTOCOLS = ("text", "native")


class ConfigError(Exception):
    pass


@dataclass(frozen=True)
class ModelConfig:
    id: str
    api_key: str = field(repr=False)
    multiplier: float


@dataclass(frozen=True)
class FeatureConfig:
    tier: str
    effort: str


@dataclass(frozen=True)
class Config:
    game_dsn: str
    own_dsn: str
    db_statement_timeout_ms: int

    kidmesh_base_url: str
    kidmesh_timeout_s: float
    kidmesh_max_retries: int
    kidmesh_pause_s: float
    kidmesh_fold_system: bool
    kidmesh_catalog_url: str
    models: Mapping[str, ModelConfig]
    features: Mapping[str, FeatureConfig]

    price_rub_per_mtok: float
    cached_input_factor: float
    budget_rub: float
    budget_alert_fraction: float
    budget_exempt: frozenset[str]

    erp_text_to_model: bool

    round_state_url: str
    round_state_token: str
    round_state_timeout_s: float

    isolate_records: bool
    server_name: str

    context_before_s: int
    context_after_s: int
    context_max_log_lines: int
    context_max_participants: int
    rules_file: str
    poll_s: float
    detector_debounce_s: float
    detector_force_s: float
    ticket_gap_s: float
    ticket_stale_s: float
    ticket_max_summaries: int
    auto_mode: str
    summary_max_tokens: int
    agent: bool
    agent_complaint: bool
    proposals: bool
    proposals_quiet_s: float
    proposals_poll_s: float
    build: str
    live_cache_s: float
    agent_protocol: str
    agent_calls_question: int
    agent_calls_complaint: int
    agent_time_s: float
    agent_background_time_s: float
    agent_run_tokens: int
    fast_path_score: float
    typing_settle_s: float
    typing_wait_s: float
    followup_s: float
    resources_dir: str
    source_dir: str
    http_port: int
    http_token: str
    mcp_port: int
    max_parallel_calls: int

    feedback_poll_s: float
    catalog_poll_s: float


def _bool(name: str, value: Any) -> bool:
    if isinstance(value, bool):
        return value
    text = str(value).strip().lower()
    if text in ("1", "true", "yes", "on"):
        return True
    if text in ("", "0", "false", "no", "off"):
        return False
    raise ConfigError(f"{name}={value!r}: expected true|false")


def _count(name: str, value: Any) -> int:
    count = int(value)
    if count < 0:
        raise ConfigError(f"admin_assist.{name}={count}: must be 0 or more")
    return count


def _feature(name: str, raw: str) -> FeatureConfig:
    tier, _, effort = raw.partition(":")
    tier, effort = tier.strip(), (effort.strip() or "none")
    if tier not in TIERS or effort not in EFFORTS:
        raise ConfigError(f"admin_assist.feature_{name}={raw!r}: expected <{'|'.join(TIERS)}>:<{'|'.join(EFFORTS)}>")
    return FeatureConfig(tier, effort)


def _choice(name: str, value: str, allowed: tuple[str, ...]) -> str:
    value = value.strip().lower()
    if value not in allowed:
        raise ConfigError(f"admin_assist.{name}={value!r}: expected {'|'.join(allowed)}")
    return value


def read_cvars(path: str | Path) -> dict[str, Any]:
    try:
        with open(path, "rb") as f:
            data = f.read()
    except OSError as e:
        raise ConfigError(f"server config {str(path)!r} cannot be read: {e}") from None
    return parse_cvars(data, repr(str(path)))


def read_stdin_cvars(stream: BinaryIO) -> dict[str, Any]:
    header = stream.readline()
    try:
        size = int(header)
    except ValueError:
        raise ConfigError("stdin: expected the config length in bytes on the first line") from None
    data = stream.read(size)
    if len(data) != size:
        raise ConfigError(f"stdin: config cut short, got {len(data)} of {size} bytes")
    return parse_cvars(data, "from stdin")


def parse_cvars(data: bytes, source: str) -> dict[str, Any]:
    try:
        tables = tomllib.loads(data.decode("utf-8"))
    except (UnicodeDecodeError, tomllib.TOMLDecodeError) as e:
        raise ConfigError(f"server config {source} is not valid TOML: {e}") from None
    return {
        f"{table}.{key}": value
        for table, values in tables.items()
        if isinstance(values, dict)
        for key, value in values.items()
    }


def load_config(cvars: Mapping[str, Any]) -> Config:
    def raw(name: str, default: Any) -> Any:
        value = cvars.get(name)
        return default if value is None or value == "" else value

    def get(key: str, default: Any) -> Any:
        return raw(f"admin_assist.{key}", default)

    shared_key = str(get("kidmesh_key", ""))

    models = {}
    for tier, default_id, default_mult in (
        ("main", "gpt-6.2-sol", 4.0),
        ("fast", "gpt-6.1-terra", 3.6),
        ("fallback", "deepseek-v4.1-flash-1017", 0.65),
        ("small", "gemini-3.5-flash-lite", 0.6),
        ("tiny", "deepseek-v4-flash", 0.1),
    ):
        prefix = f"model_{tier}_"
        models[tier] = ModelConfig(
            id=str(get(prefix + "id", default_id)),
            api_key=str(get(prefix + "key", shared_key)),
            multiplier=float(get(prefix + "multiplier", default_mult)),
        )

    features = {}
    for name, (tier, effort) in DEFAULT_FEATURES.items():
        features[name] = _feature(name, str(get(f"feature_{name}", f"{tier}:{effort}")))

    return Config(
        game_dsn=str(get("game_dsn", "")),
        own_dsn=str(get("own_dsn", "")),
        db_statement_timeout_ms=int(get("db_statement_timeout_ms", 5000)),
        kidmesh_base_url=str(get("kidmesh_base_url", "https://api.kidmesh.best/v1")).rstrip("/"),
        kidmesh_timeout_s=float(get("kidmesh_timeout_s", 60)),
        kidmesh_max_retries=int(get("kidmesh_max_retries", 2)),
        kidmesh_pause_s=float(get("kidmesh_pause_s", 600)),
        kidmesh_fold_system=_bool("admin_assist.kidmesh_fold_system", get("kidmesh_fold_system", True)),
        kidmesh_catalog_url=str(cvars.get("admin_assist.kidmesh_catalog_url", "https://kidmesh.best/api/models")),
        models=models,
        features=features,
        price_rub_per_mtok=float(get("price_rub_per_mtok", 4.35)),
        cached_input_factor=float(get("cached_input_factor", 0.5)),
        budget_rub=float(get("budget_rub", 750)),
        budget_alert_fraction=float(get("budget_alert_fraction", 0.8)),
        budget_exempt=BUDGET_EXEMPT,
        erp_text_to_model=_bool("admin_assist.erp_text_to_model", get("erp_text_to_model", False)),
        round_state_url=str(get("round_state_url", "")),
        round_state_token=str(get("round_state_token", "")),
        round_state_timeout_s=float(get("round_state_timeout_s", 3)),
        isolate_records=_bool("nebula.isolate_records", raw("nebula.isolate_records", False)),
        server_name=str(raw("adminlogs.server_name", "")),
        context_before_s=int(get("context_before_s", 300)),
        context_after_s=int(get("context_after_s", 10)),
        context_max_log_lines=int(get("context_max_log_lines", 150)),
        context_max_participants=int(get("context_max_participants", 6)),
        rules_file=str(get("rules_file", "")),
        poll_s=float(get("poll_s", 2)),
        detector_debounce_s=float(get("detector_debounce_s", 6)),
        detector_force_s=float(get("detector_force_s", 75)),
        ticket_gap_s=float(get("ticket_gap_s", 900)),
        ticket_stale_s=float(get("ticket_stale_s", 600)),
        ticket_max_summaries=int(get("ticket_max_summaries", 3)),
        auto_mode=_choice("auto_mode", str(get("auto_mode", "off")), AUTO_MODES),
        agent=_bool("admin_assist.agent", get("agent", True)),
        agent_complaint=_bool("admin_assist.agent_complaint", get("agent_complaint", True)),
        proposals=_bool("admin_assist.proposals", get("proposals", True)),
        proposals_quiet_s=float(get("proposals_quiet_s", 120)),
        proposals_poll_s=float(get("proposals_poll_s", 15)),
        build=str(raw("build.version", "")),
        live_cache_s=float(get("live_cache_s", 60)),
        agent_protocol=_choice("agent_protocol", str(get("agent_protocol", "text")), AGENT_PROTOCOLS),
        agent_calls_question=_count("agent_calls_question", get("agent_calls_question", 8)),
        agent_calls_complaint=_count("agent_calls_complaint", get("agent_calls_complaint", 14)),
        agent_time_s=float(get("agent_time_s", 120)),
        agent_background_time_s=float(get("agent_background_time_s", 180)),
        agent_run_tokens=int(get("agent_run_tokens", 150_000)),
        fast_path_score=float(get("fast_path_score", 0.6)),
        typing_settle_s=float(get("typing_settle_s", 5)),
        typing_wait_s=float(get("typing_wait_s", 15)),
        followup_s=float(get("followup_s", 60)),
        resources_dir=str(get("resources_dir", "")),
        source_dir=str(get("source_dir", "")),
        http_port=int(get("http_port", 0)),
        http_token=str(get("http_token", "")),
        mcp_port=int(get("mcp_port", 0)),
        summary_max_tokens=int(get("summary_max_tokens", 4000)),
        max_parallel_calls=int(get("max_parallel_calls", 3)),
        feedback_poll_s=float(get("feedback_poll_s", 300)),
        catalog_poll_s=float(get("catalog_poll_s", 600)),
    )
