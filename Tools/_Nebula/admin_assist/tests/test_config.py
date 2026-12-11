import re

import pytest

from admin_assist.config import DEFAULT_FEATURES, ConfigError, load_config, read_cvars


def test_defaults_match_the_brief():
    cfg = load_config({})
    assert cfg.kidmesh_base_url == "https://api.kidmesh.best/v1"
    assert (cfg.models["main"].id, cfg.models["main"].multiplier) == ("gpt-6.2-sol", 4.0)
    assert (cfg.models["fallback"].id, cfg.models["fallback"].multiplier) == ("deepseek-v4.1-flash-1017", 0.65)
    assert (cfg.models["small"].id, cfg.models["small"].multiplier) == ("gemini-3.5-flash-lite", 0.6)
    assert cfg.price_rub_per_mtok == 4.35
    assert cfg.cached_input_factor == 0.5
    assert cfg.budget_rub == 750
    assert cfg.budget_alert_fraction == 0.8
    assert "ahelp_answer" in cfg.budget_exempt and "ahelp_agent" not in cfg.budget_exempt
    assert cfg.erp_text_to_model is False
    assert set(cfg.features) == set(DEFAULT_FEATURES)
    assert (cfg.features["ahelp_complaint"].tier, cfg.features["ahelp_complaint"].effort) == ("main", "low")
    assert (cfg.features["done_typing"].tier, cfg.features["done_typing"].effort) == ("small", "none")
    assert cfg.features["claim_check"].tier == "fast" and cfg.features["ahelp_request"].tier == "small"
    assert (cfg.features["ahelp_router"].tier, cfg.features["ahelp_router"].effort) == ("fast", "none")
    assert cfg.kidmesh_fold_system is True


def test_one_master_key_serves_every_tier():
    cfg = load_config({"admin_assist.kidmesh_key": "master", "admin_assist.model_fallback_key": "own"})
    assert [cfg.models[t].api_key for t in ("main", "fallback", "small")] == ["master", "own", "master"]
    assert "master" not in repr(cfg)


def test_overrides():
    cfg = load_config(
        {
            "admin_assist.model_main_id": "deepseek-v4.1-flash-1201",
            "admin_assist.model_main_key": "k",
            "admin_assist.feature_ahelp_complaint": "fallback:medium",
            "admin_assist.budget_rub": "250",
            "admin_assist.erp_text_to_model": "true",
            "admin_assist.kidmesh_base_url": "http://localhost:9/v1/",
        }
    )
    assert cfg.models["main"].id == "deepseek-v4.1-flash-1201"
    assert cfg.models["main"].api_key == "k"
    assert (cfg.features["ahelp_complaint"].tier, cfg.features["ahelp_complaint"].effort) == ("fallback", "medium")
    assert cfg.budget_rub == 250
    assert cfg.erp_text_to_model is True
    assert cfg.kidmesh_base_url == "http://localhost:9/v1"


@pytest.mark.parametrize("raw", ["huge:low", "main:extreme", ":low"])
def test_bad_feature_override_is_rejected(raw):
    with pytest.raises(ConfigError):
        load_config({"admin_assist.feature_done_typing": raw})



def test_auto_mode_is_off_until_set_and_checked():
    assert load_config({}).auto_mode == "off"
    assert load_config({"admin_assist.auto_mode": "Triage"}).auto_mode == "triage"
    with pytest.raises(ConfigError, match="auto_mode"):
        load_config({"admin_assist.auto_mode": "sometimes"})


def test_reads_cvars_from_the_server_toml(tmp_path):
    path = tmp_path / "server_config.toml"
    path.write_text(
        '[admin_assist]\nmodel_main_key = "k"\nbudget_rub = 250\nerp_text_to_model = true\n'
        '[nebula]\nisolate_records = true\n[adminlogs]\nserver_name = "nebula-1"\n',
        encoding="utf-8",
    )
    cfg = load_config(read_cvars(path))
    assert cfg.models["main"].api_key == "k"
    assert cfg.budget_rub == 250
    assert cfg.erp_text_to_model is True
    assert (cfg.isolate_records, cfg.server_name) == (True, "nebula-1")


def test_unreadable_server_config_is_a_config_error(tmp_path):
    with pytest.raises(ConfigError, match="cannot be read"):
        read_cvars(tmp_path / "nope.toml")
    bad = tmp_path / "bad.toml"
    bad.write_text("[admin_assist\n", encoding="utf-8")
    with pytest.raises(ConfigError, match="not valid TOML"):
        read_cvars(bad)


def test_bad_switches_and_call_limits_are_rejected():
    assert load_config({"admin_assist.agent": "false"}).agent is False
    with pytest.raises(ConfigError, match=re.escape("admin_assist.agent=")):
        load_config({"admin_assist.agent": "ture"})
    with pytest.raises(ConfigError, match="agent_calls_question"):
        load_config({"admin_assist.agent_calls_question": -3})
