from __future__ import annotations

import contextlib
import importlib.util
import sqlite3
import sys

import pytest
from fastapi import HTTPException

import bot_web_console as core
import store_rule_sync as rules


class FakeControlPlane:
    def __init__(self, path):
        self.path = str(path)

    @contextlib.contextmanager
    def db(self):
        conn = sqlite3.connect(self.path)
        conn.row_factory = sqlite3.Row
        try:
            yield conn
            conn.commit()
        finally:
            conn.close()

    @staticmethod
    def iso_now():
        return "2026-08-11T00:00:00+00:00"


def setup_cp(tmp_path):
    cp = FakeControlPlane(tmp_path / "store-rules.db")
    core._cp = cp
    with cp.db() as conn:
        conn.executescript(
            """
            PRAGMA foreign_keys=ON;
            CREATE TABLE client_tokens(id INTEGER PRIMARY KEY);
            CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT NOT NULL);
            INSERT INTO client_tokens(id) VALUES(1);
            INSERT INTO bot_client_shop_binding(client_id,shop_key) VALUES(1,'shop-a');
            """
        )
    rules.init_db()
    return cp


def sample_profile(content="仅支持本店明确列出的服务范围"):
    return {
        "schemaVersion": 2,
        "rawInput": "原始店铺资料",
        "standardPrompt": "",
        "corePrompt": "所有回复必须遵守本店服务边界，不得自行扩大承诺。",
        "rules": [
            {
                "Id": "service-boundary",
                "Title": "服务范围",
                "Category": "链接范围",
                "Scope": "both",
                "Priority": 90,
                "Enabled": True,
                "Triggers": ["支持", "能不能"],
                "Content": content,
            }
        ],
    }


def test_store_rule_state_is_revisioned_per_client_token(tmp_path):
    setup_cp(tmp_path)
    first_hash = "a" * 64
    first = rules._save_state(1, sample_profile(), first_hash, "windows")
    assert first["revision"] == 1
    assert first["content_hash"] == first_hash

    second_hash = "b" * 64
    second = rules._save_state(
        1,
        sample_profile("售后问题只按本店规则回答"),
        second_hash,
        "windows",
    )
    assert second["revision"] == 2

    state = rules._state(1)
    assert state["revision"] == 2
    assert state["content_hash"] == second_hash
    assert state["profile"]["rules"][0]["Content"] == "售后问题只按本店规则回答"


def test_store_rule_state_rejects_invalid_hash_and_oversized_rule_set(tmp_path):
    setup_cp(tmp_path)
    with pytest.raises(HTTPException) as bad_hash:
        rules._save_state(1, sample_profile(), "not-a-sha256", "windows")
    assert bad_hash.value.status_code == 400

    profile = sample_profile()
    profile["rules"] = profile["rules"] * 81
    with pytest.raises(HTTPException) as too_many:
        rules._save_state(1, profile, "c" * 64, "windows")
    assert too_many.value.status_code == 400


def test_bot_web_store_rule_center_reads_and_updates_client_isolated_state(tmp_path):
    cp = setup_cp(tmp_path)
    with cp.db() as conn:
        conn.execute("INSERT INTO client_tokens(id) VALUES(2)")

    profile = sample_profile("售前只回答本店明确支持的服务")
    saved = rules.web_store_rules_update(
        rules.StoreRuleWebInput(profile=profile, expected_revision=0),
        client={"id": 1},
    )
    assert saved["ok"] is True
    assert saved["revision"] == 1
    assert saved["updated_by"] == "web"
    assert saved["content_hash"] == rules._profile_hash(profile)

    loaded = rules.web_store_rules(client={"id": 1})
    assert loaded["profile"]["rules"][0]["Content"] == "售前只回答本店明确支持的服务"
    assert loaded["revision"] == 1

    isolated = rules.web_store_rules(client={"id": 2})
    assert isolated["revision"] == 0
    assert isolated["profile"] == {}

    unchanged = rules.web_store_rules_update(
        rules.StoreRuleWebInput(profile=profile, expected_revision=1),
        client={"id": 1},
    )
    assert unchanged["revision"] == 1

    changed_profile = sample_profile("售后问题必须按本店规则回答")
    changed = rules.web_store_rules_update(
        rules.StoreRuleWebInput(profile=changed_profile, expected_revision=1),
        client={"id": 1},
    )
    assert changed["revision"] == 2
    assert changed["content_hash"] == rules._profile_hash(changed_profile)



def test_runtime_merges_windows_and_web_changes_to_different_profile_fields(tmp_path):
    cp = setup_cp(tmp_path)
    base = sample_profile()
    first = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=base),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    assert first["revision"] == 1

    cloud = sample_profile()
    cloud["corePrompt"] = "云端修改后的核心规则"
    rules.web_store_rules_update(
        rules.StoreRuleWebInput(profile=cloud, expected_revision=1),
        client={"id": 1},
    )

    local = sample_profile()
    local["rawInput"] = "Windows 本地新资料"
    result = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(
            enabled=True,
            revision=1,
            content_hash=rules._profile_hash(local),
            profile=local,
        ),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    assert result["profile"]["rawInput"] == "Windows 本地新资料"
    assert result["profile"]["corePrompt"] == "云端修改后的核心规则"
    assert result["revision"] == 3
    assert result["conflicts"] == []


def test_runtime_same_field_conflict_prefers_pending_cloud_and_keeps_windows_copy(tmp_path):
    setup_cp(tmp_path)
    base = sample_profile()
    rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=base),
        x_shop_key="shop-a",
        client={"id": 1},
    )

    cloud = sample_profile()
    cloud["corePrompt"] = "云端待应用核心规则"
    rules.web_store_rules_update(
        rules.StoreRuleWebInput(profile=cloud, expected_revision=1),
        client={"id": 1},
    )

    local = sample_profile()
    local["corePrompt"] = "Windows 本地核心规则"
    result = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(
            enabled=True,
            revision=1,
            content_hash=rules._profile_hash(local),
            profile=local,
        ),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    assert result["profile"]["corePrompt"] == "云端待应用核心规则"
    unresolved = [item for item in result["conflicts"] if not item.get("resolved")]
    assert len(unresolved) == 1
    assert unresolved[0]["field"] == "corePrompt"
    assert unresolved[0]["local"] == "Windows 本地核心规则"
    assert unresolved[0]["cloud"] == "云端待应用核心规则"


def test_runtime_merges_independent_rule_additions_and_rule_fields(tmp_path):
    setup_cp(tmp_path)
    base = sample_profile()
    rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=base),
        x_shop_key="shop-a",
        client={"id": 1},
    )

    cloud = sample_profile()
    cloud["rules"][0]["Title"] = "云端规则标题"
    cloud["rules"].append({
        "Id": "cloud-added", "Title": "云端新增", "Category": "通用", "Scope": "both",
        "Priority": 60, "Enabled": True, "Triggers": ["云端"], "Content": "云端新增内容",
    })
    rules.web_store_rules_update(
        rules.StoreRuleWebInput(profile=cloud, expected_revision=1),
        client={"id": 1},
    )

    local = sample_profile()
    local["rules"][0]["Content"] = "Windows 本地规则内容"
    local["rules"].append({
        "Id": "windows-added", "Title": "Windows 新增", "Category": "通用", "Scope": "both",
        "Priority": 70, "Enabled": True, "Triggers": ["本地"], "Content": "Windows 新增内容",
    })
    result = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(
            enabled=True,
            revision=1,
            content_hash=rules._profile_hash(local),
            profile=local,
        ),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    by_id = {item["Id"]: item for item in result["profile"]["rules"]}
    assert by_id["service-boundary"]["Title"] == "云端规则标题"
    assert by_id["service-boundary"]["Content"] == "Windows 本地规则内容"
    assert "cloud-added" in by_id and "windows-added" in by_id



def test_store_rule_merge_never_downgrades_schema_version(tmp_path):
    setup_cp(tmp_path)
    base = sample_profile()
    base["schemaVersion"] = 1
    rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=base),
        x_shop_key="shop-a",
        client={"id": 1},
    )

    cloud = sample_profile()
    cloud["schemaVersion"] = 2
    cloud["corePrompt"] = "云端新增字段内容"
    rules.web_store_rules_update(
        rules.StoreRuleWebInput(profile=cloud, expected_revision=1),
        client={"id": 1},
    )

    local = sample_profile()
    local["schemaVersion"] = 3
    local["rawInput"] = "Windows 新版本资料"
    result = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(
            enabled=True,
            revision=1,
            content_hash=rules._profile_hash(local),
            profile=local,
        ),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    assert result["profile"]["schemaVersion"] == 3
    assert result["profile"]["rawInput"] == "Windows 新版本资料"
    assert result["profile"]["corePrompt"] == "云端新增字段内容"

def test_store_rule_web_compare_and_swap_rejects_stale_editor(tmp_path):
    setup_cp(tmp_path)
    profile = sample_profile()
    rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=profile),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    first = sample_profile("第一次 Web 修改")
    rules.web_store_rules_update(
        rules.StoreRuleWebInput(profile=first, expected_revision=1),
        client={"id": 1},
    )
    stale = sample_profile("过期 Web 修改")
    with pytest.raises(HTTPException) as conflict:
        rules.web_store_rules_update(
            rules.StoreRuleWebInput(profile=stale, expected_revision=1),
            client={"id": 1},
        )
    assert conflict.value.status_code == 409
    assert conflict.value.detail["code"] == "revision_conflict"
    assert rules.web_store_rules(client={"id": 1})["profile"]["rules"][0]["Content"] == "第一次 Web 修改"


def test_store_rule_sync_rejects_wrong_shop_and_keeps_token_scoped_state(tmp_path):
    cp = setup_cp(tmp_path)
    with cp.db() as conn:
        conn.execute("INSERT INTO client_tokens(id) VALUES(2)")
        conn.execute("INSERT INTO bot_client_shop_binding(client_id,shop_key) VALUES(2,'shop-b')")
    profile_a = sample_profile("店铺 A 规则")
    rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=profile_a),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    profile_b = sample_profile("店铺 B 规则")
    rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=profile_b),
        x_shop_key="shop-b",
        client={"id": 2},
    )
    assert rules.web_store_rules(client={"id": 1})["profile"]["rules"][0]["Content"] == "店铺 A 规则"
    assert rules.web_store_rules(client={"id": 2})["profile"]["rules"][0]["Content"] == "店铺 B 规则"
    with pytest.raises(HTTPException) as mismatch:
        rules.runtime_store_rule_sync(
            rules.StoreRuleSyncInput(enabled=True, revision=1, profile=profile_a),
            x_shop_key="shop-b",
            client={"id": 1},
        )
    assert mismatch.value.status_code == 403


def test_store_rule_local_change_survives_repeated_sync_after_restart(tmp_path):
    cp = setup_cp(tmp_path)
    base = sample_profile()
    rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=base),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    local = sample_profile("Windows 已保存并同步的规则")
    first = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(
            enabled=True,
            revision=1,
            content_hash=rules._profile_hash(local),
            profile=local,
        ),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    assert first["revision"] == 2
    spec = importlib.util.spec_from_file_location("store_rule_sync_restarted", rules.__file__)
    restarted = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = restarted
    spec.loader.exec_module(restarted)
    restarted.init_db()
    again = restarted.runtime_store_rule_sync(
        restarted.StoreRuleSyncInput(
            enabled=True,
            revision=2,
            content_hash=restarted._profile_hash(local),
            profile=local,
        ),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    assert again["revision"] == 2
    assert rules.web_store_rules(client={"id": 1})["profile"]["rules"][0]["Content"] == "Windows 已保存并同步的规则"

def test_bot_web_store_rule_center_reuses_runtime_validation(tmp_path):
    setup_cp(tmp_path)
    invalid = sample_profile()
    invalid["rules"] = invalid["rules"] * 81
    with pytest.raises(HTTPException) as too_many:
        rules.web_store_rules_update(
            rules.StoreRuleWebInput(profile=invalid, expected_revision=0),
            client={"id": 1},
        )
    assert too_many.value.status_code == 400

def test_merge_profile_matches_windows_client_rule_normalization():
    legacy = {
        "schemaVersion": 0,
        "rawInput": None,
        "standardPrompt": "",
        "corePrompt": "核心规则",
        "rules": [
            {
                "Id": " Legacy Rule! ",
                "Title": " 标题 \r\n  A ",
                "Category": " 类别 ",
                "Scope": "chat",
                "Priority": 150,
                "Enabled": False,
                "Triggers": ["支持, 能不能", "能不能|售后"],
                "Content": " 内容 ",
            },
            {
                "Id": "empty-content",
                "Title": "空规则",
                "Category": "",
                "Scope": "",
                "Priority": 50,
                "Enabled": True,
                "Triggers": [],
                "Content": "  ",
            },
        ],
    }

    normalized = rules._normalize_merge_profile(legacy)

    assert normalized["schemaVersion"] == 2
    assert normalized["rawInput"] == ""
    assert normalized["rules"] == [
        {
            "Id": "legacy-rule",
            "Title": "标题 A",
            "Category": "类别",
            "Scope": "text",
            "Priority": 100,
            "Enabled": False,
            "Triggers": ["支持", "能不能", "售后"],
            "Content": "内容",
        }
    ]
    assert rules._profile_hash(legacy) == rules._profile_hash(normalized)


def test_runtime_store_rule_sync_canonicalizes_legacy_profile_once(tmp_path):
    setup_cp(tmp_path)
    legacy = {
        "schemaVersion": 2,
        "rawInput": "旧版规则",
        "standardPrompt": "",
        "corePrompt": "所有回复必须遵守本店服务边界。",
        "rules": [
            {
                "Id": "legacy-rule",
                "Title": "服务范围",
                "Category": "通用",
                "Scope": "chat",
                "Priority": 90,
                "Enabled": True,
                "Triggers": ["支持, 能不能"],
                "Content": "只回答本店明确支持的服务。",
            }
        ],
    }

    first = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=legacy),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    assert first["revision"] == 1
    assert rules.web_store_rules(client={"id": 1})["profile"]["rules"][0]["Scope"] == "text"

    canonical = rules._normalize_merge_profile(legacy)
    second = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(
            enabled=True,
            revision=1,
            content_hash=rules._profile_hash(canonical),
            profile=canonical,
        ),
        x_shop_key="shop-a",
        client={"id": 1},
    )
    assert second["revision"] == 1
    assert "profile" not in second



def test_store_rule_sync_accepts_canonical_shop_id_header_without_legacy_header(tmp_path):
    from types import SimpleNamespace

    setup_cp(tmp_path)
    result = rules.runtime_store_rule_sync(
        rules.StoreRuleSyncInput(enabled=True, revision=0, profile=sample_profile()),
        x_shop_key=None,
        client={"id": 1},
        request=SimpleNamespace(headers={"x-shop-id": "shop-a"}),
    )
    assert result["revision"] == 1


def test_store_rule_sync_rejects_conflicting_shop_headers(tmp_path):
    from types import SimpleNamespace

    setup_cp(tmp_path)
    with pytest.raises(HTTPException) as rejected:
        rules.runtime_store_rule_sync(
            rules.StoreRuleSyncInput(enabled=True, revision=0, profile=sample_profile()),
            x_shop_key="shop-a",
            client={"id": 1},
            request=SimpleNamespace(headers={"x-shop-id": "shop-b", "x-shop-key": "shop-a"}),
        )
    assert rejected.value.status_code == 400
