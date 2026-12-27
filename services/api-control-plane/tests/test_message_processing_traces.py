from __future__ import annotations

import contextlib
import io
import json
import sqlite3
import zipfile
from datetime import datetime, timedelta, timezone

from fastapi import FastAPI, HTTPException
from fastapi.testclient import TestClient

import bot_client_shop_binding
import bot_web_console
import message_processing_traces


class FakeControlPlane:
    def __init__(self, path):
        self.path = str(path)
        self.app = FastAPI()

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
        return datetime.now(timezone.utc).replace(microsecond=0).isoformat()

    @staticmethod
    def require_admin(request):
        if request.headers.get("x-test-admin") != "yes":
            raise HTTPException(status_code=401, detail="管理员未登录")
        return "admin"


def test_runtime_batch_can_be_queried_grouped_and_exported_by_authenticated_admin(tmp_path, monkeypatch):
    cp = FakeControlPlane(tmp_path / "message-traces.db")
    with cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE client_tokens(id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            INSERT INTO client_tokens(id,name) VALUES(1,'测试客户端');
            """
        )

    monkeypatch.setattr(bot_web_console, "_runtime_client", lambda request: {"id": 1, "shop_key": "shop_test"})
    monkeypatch.setattr(
        bot_client_shop_binding,
        "ensure_binding",
        lambda client_id, shop_key, force, seller: {
            "ok": True,
            "shop_key": shop_key,
        },
    )
    message_processing_traces.install(cp)
    message_processing_traces.init_db()

    # Keep the export cutoff and occurrences on the same controlled clock.
    # At UTC 16:13 the old 15-minute fixture crossed midnight in Beijing.
    fixed_now = datetime(2026, 12, 5, 16, 13, tzinfo=timezone.utc)

    class FixedDatetime(datetime):
        @classmethod
        def now(cls, tz=None):
            return fixed_now.astimezone(tz) if tz is not None else fixed_now.replace(tzinfo=None)

    monkeypatch.setattr(message_processing_traces, "datetime", FixedDatetime)
    monkeypatch.setattr(cp, "iso_now", fixed_now.isoformat)
    base = fixed_now - timedelta(minutes=10)
    timestamps = [(base + timedelta(minutes=i)).isoformat() for i in range(3)]
    beijing_day = (base + timedelta(hours=8)).strftime("%Y-%m-%d")

    with TestClient(cp.app) as client:
        uploaded = client.post(
            "/api/runtime/v1/message-processing-traces/batch",
            headers={"X-Shop-Key": "shop_test"},
            json={
                "events": [
                    {
                        "event_id": "event-1",
                        "trace_id": "trace-1",
                        "seller": "seller-a",
                        "buyer": "buyer-a",
                        "stage": "message_received",
                        "status": "processing",
                        "summary": "已识别买家消息",
                        "detail": "测试消息",
                        "occurred_at": timestamps[0],
                    },
                    {
                        "event_id": "event-2",
                        "trace_id": "trace-1",
                        "seller": "seller-a",
                        "buyer": "buyer-a",
                        "stage": "answer_ready",
                        "status": "ready",
                        "summary": "本地知识答案已就绪",
                        "detail": "未调用AI",
                        "duration_ms": 23,
                        "occurred_at": timestamps[1],
                    },
                    {
                        "event_id": "event-3",
                        "trace_id": "trace-1",
                        "seller": "seller-a",
                        "buyer": "buyer-a",
                        "stage": "delivery_confirmed",
                        "status": "success",
                        "summary": "已确认发送",
                        "detail": "真实回显已确认",
                        "duration_ms": 45,
                        "occurred_at": timestamps[2],
                    },
                ]
            },
        )
        assert uploaded.status_code == 200
        assert uploaded.json()["saved"] == 3

        unauthenticated = client.get("/api/admin/message-processing-traces")
        assert unauthenticated.status_code == 401
        unauthenticated_package = client.get("/api/admin/message-processing-conversations/export-package")
        assert unauthenticated_package.status_code == 401

        queried = client.get(
            "/api/admin/message-processing-traces",
            headers={"X-Test-Admin": "yes"},
        )
        assert queried.status_code == 200
        rows = queried.json()
        assert len(rows) == 3
        assert rows[0]["shop_key"] == "shop_test"
        assert rows[0]["trace_id"] == "trace-1"

        grouped = client.get(
            "/api/admin/message-processing-conversations",
            headers={"X-Test-Admin": "yes"},
        )
        assert grouped.status_code == 200
        conversations = grouped.json()
        assert len(conversations) == 1
        assert conversations[0]["buyer"] == "buyer-a"
        assert conversations[0]["conversation_date"] == beijing_day
        assert conversations[0]["event_count"] == 3
        assert conversations[0]["trace_count"] == 1
        assert conversations[0]["success_count"] == 1
        assert conversations[0]["failed_count"] == 0
        assert conversations[0]["latest_status"] == "success"

        detail = client.get(
            "/api/admin/message-processing-conversations/detail",
            headers={"X-Test-Admin": "yes"},
            params={
                "client_id": 1,
                "shop_key": "shop_test",
                "seller": "seller-a",
                "buyer": "buyer-a",
                "conversation_date": beijing_day,
            },
        )
        assert detail.status_code == 200
        detail_events = detail.json()["events"]
        assert [event["event_id"] for event in detail_events] == ["event-1", "event-2", "event-3"]

        previous_day = (base - timedelta(days=1)).isoformat()
        with cp.db() as conn:
            conn.execute(
                """
                INSERT INTO bot_message_processing_traces
                (client_id, shop_key, event_id, trace_id, seller, buyer, stage, status,
                 summary, detail, duration_ms, occurred_at, created_at)
                VALUES (1, 'shop_test', 'event-old', 'trace-old', 'seller-a', 'buyer-b',
                        'message_received', 'processing', '旧买家消息', '不应进入单条导出', 0, ?, ?)
                """,
                (previous_day, previous_day),
            )

        exported = client.get(
            "/api/admin/message-processing-conversations/export?window=2h",
            headers={"X-Test-Admin": "yes"},
        )
        assert exported.status_code == 200
        assert exported.headers["content-type"].startswith("text/csv")
        assert "buyer-a" in exported.text
        assert "本地知识答案已就绪" in exported.text
        assert "真实回显已确认" in exported.text

        single_export = client.get(
            "/api/admin/message-processing-conversations/export",
            headers={"X-Test-Admin": "yes"},
            params={
                "client_id": 1,
                "shop_key": "shop_test",
                "seller": "seller-a",
                "buyer": "buyer-a",
                "conversation_date": beijing_day,
            },
        )
        assert single_export.status_code == 200
        assert "buyer-a" in single_export.text
        assert "buyer-b" not in single_export.text
        assert "trace-1" in single_export.text
        assert "trace-old" not in single_export.text

        time_package_export = client.get(
            "/api/admin/message-processing-conversations/export-package",
            headers={"X-Test-Admin": "yes"},
            params={"mode": "time", "window": "2h"},
        )
        assert time_package_export.status_code == 200
        assert time_package_export.headers["content-type"].startswith("application/zip")
        assert time_package_export.headers["X-Export-Package-Count"] == "1"
        with zipfile.ZipFile(io.BytesIO(time_package_export.content)) as archive:
            manifest = json.loads(archive.read("manifest.json").decode("utf-8"))
            assert manifest["selection"]["mode"] == "time"
            assert manifest["package_count"] == 1
            assert manifest["event_count"] == 3
            assert "index.csv" in archive.namelist()
            package_path = manifest["packages"][0]["file"]
            package = json.loads(archive.read(package_path).decode("utf-8"))
            assert package["conversation"]["buyer"] == "buyer-a"
            assert package["summary"]["event_count"] == 3
            assert len(package["events"]) == 3
            assert package["events"][0]["occurred_at_beijing"]

        count_package_export = client.get(
            "/api/admin/message-processing-conversations/export-package",
            headers={"X-Test-Admin": "yes"},
            params={"mode": "count", "limit": 2},
        )
        assert count_package_export.status_code == 200
        assert count_package_export.headers["X-Export-Package-Count"] == "2"
        with zipfile.ZipFile(io.BytesIO(count_package_export.content)) as archive:
            manifest = json.loads(archive.read("manifest.json").decode("utf-8"))
            assert manifest["selection"]["mode"] == "count"
            assert manifest["selection"]["conversation_limit"] == 2
            assert manifest["package_count"] == 2
            assert manifest["event_count"] == 4
            exported_buyers = {
                item["conversation"]["buyer"] for item in manifest["packages"]
            }
            assert exported_buyers == {"buyer-a", "buyer-b"}

        count_one_export = client.get(
            "/api/admin/message-processing-conversations/export-package",
            headers={"X-Test-Admin": "yes"},
            params={"mode": "count", "limit": 1},
        )
        assert count_one_export.status_code == 200
        with zipfile.ZipFile(io.BytesIO(count_one_export.content)) as archive:
            manifest = json.loads(archive.read("manifest.json").decode("utf-8"))
            assert manifest["package_count"] == 1
            assert manifest["packages"][0]["conversation"]["buyer"] == "buyer-a"

        invalid_export_mode = client.get(
            "/api/admin/message-processing-conversations/export-package",
            headers={"X-Test-Admin": "yes"},
            params={"mode": "other"},
        )
        assert invalid_export_mode.status_code == 400

        invalid_date = client.get(
            "/api/admin/message-processing-conversations/export",
            headers={"X-Test-Admin": "yes"},
            params={"conversation_date": "2026-13-99"},
        )
        assert invalid_date.status_code == 400


def test_batch_export_uses_one_wal_snapshot_during_concurrent_ingest(tmp_path, monkeypatch):
    cp = FakeControlPlane(tmp_path / "trace-export-snapshot.db")
    with cp.db() as conn:
        assert conn.execute("PRAGMA journal_mode=WAL").fetchone()[0] == "wal"
        conn.executescript(
            "CREATE TABLE client_tokens(id INTEGER PRIMARY KEY, name TEXT NOT NULL);"
            "INSERT INTO client_tokens VALUES(1, 'fixture');"
        )
    monkeypatch.setattr(message_processing_traces, "_cp", cp)
    message_processing_traces.init_db()
    insert = (
        "INSERT INTO bot_message_processing_traces "
        "(client_id, shop_key, seller, buyer, event_id, trace_id, occurred_at, created_at) "
        "VALUES (1, 'shop', 'seller', 'buyer', ?, 'trace', "
        "'2026-12-05T08:00:00+00:00', '2026-12-05T08:00:00+00:00')"
    )
    original_db = cp.db
    with original_db() as conn:
        conn.execute(insert, ("before-snapshot",))
    concurrent_insert = False

    class ConcurrentIngestConnection(sqlite3.Connection):
        def execute(self, sql, parameters=()):
            nonlocal concurrent_insert
            if "CREATE TEMP TABLE trace_export_groups" in sql and not concurrent_insert:
                with original_db() as writer:
                    writer.execute(insert, ("after-snapshot",))
                concurrent_insert = True
            return super().execute(sql, parameters)

    @contextlib.contextmanager
    def export_db():
        conn = sqlite3.connect(cp.path, factory=ConcurrentIngestConnection)
        conn.row_factory = sqlite3.Row
        try:
            yield conn
            conn.commit()
        finally:
            conn.close()

    monkeypatch.setattr(cp, "db", export_db)

    def export_event_ids():
        response = message_processing_traces.admin_message_processing_conversation_package_export(
            mode="count", window="1d", limit=1, client_id=1, shop_key="shop",
            seller="seller", buyer="buyer", status="", trace_id="", _="admin",
        )
        with zipfile.ZipFile(io.BytesIO(response.body)) as archive:
            manifest = json.loads(archive.read("manifest.json"))
            events = json.loads(archive.read(manifest["packages"][0]["file"]))["events"]
            assert manifest["event_count"] == len(events)
            return [event["event_id"] for event in events]

    assert export_event_ids() == ["before-snapshot"]
    assert concurrent_insert
    assert export_event_ids() == ["before-snapshot", "after-snapshot"]


def test_actual_bot_reply_segments_survive_replay_and_conversation_export(tmp_path, monkeypatch):
    cp = FakeControlPlane(tmp_path / "actual-sends.db")
    with cp.db() as conn:
        conn.executescript(
            "CREATE TABLE client_tokens(id INTEGER PRIMARY KEY, name TEXT NOT NULL);"
            "INSERT INTO client_tokens(id,name) VALUES(1,'actual reply client');"
        )
    monkeypatch.setattr(bot_web_console, "_runtime_client", lambda request: {"id": 1, "shop_key": "shop_test"})
    monkeypatch.setattr(bot_client_shop_binding, "ensure_binding",
                        lambda client_id, shop_key, force, seller: {"ok": True, "shop_key": shop_key})
    message_processing_traces.install(cp)
    message_processing_traces.init_db()
    occurred = datetime.now(timezone.utc) - timedelta(minutes=1)
    beijing_day = (occurred + timedelta(hours=8)).strftime("%Y-%m-%d")
    detail_text = "来源=下单固定预设；消息内容：\n第一行\n  第二行"
    common = {"seller": "seller-a", "buyer": "buyer-a", "occurred_at": occurred.isoformat()}
    events = [
        dict(common, event_id="bot-send-1-0", trace_id="bot-send-1", stage="bot_reply_sent",
             status="success", summary="Bot实际发送回复 · 下单固定预设", detail=detail_text),
        dict(common, event_id="bot-send-1-1", trace_id="bot-send-1", stage="bot_reply_content_part",
             status="detail", summary="Bot回复内容续段", detail="续段\n  保留缩进"),
        # A separate physical send can have identical content. It must not be deduped by text.
        dict(common, event_id="bot-send-2-0", trace_id="bot-send-2", stage="bot_reply_sent",
             status="success", summary="Bot实际发送回复 · 下单固定预设", detail=detail_text),
    ]
    params = {"client_id": 1, "shop_key": "shop_test", "seller": "seller-a",
              "buyer": "buyer-a", "conversation_date": beijing_day}
    with TestClient(cp.app) as client:
        url = "/api/runtime/v1/message-processing-traces/batch"
        assert client.post(url, headers={"X-Shop-Key": "shop_test"}, json={"events": events}).json()["saved"] == 3
        assert client.post(url, headers={"X-Shop-Key": "shop_test"}, json={"events": events}).json()["saved"] == 0
        admin = {"X-Test-Admin": "yes"}
        rows = client.get("/api/admin/message-processing-conversations/detail",
                          headers=admin, params=params).json()["events"]
        assert [r["event_id"] for r in rows] == [e["event_id"] for e in events]
        assert rows[0]["detail"] == detail_text
        assert rows[1]["detail"] == "续段\n  保留缩进"
        grouped = client.get("/api/admin/message-processing-conversations", headers=admin).json()
        assert grouped[0]["success_count"] == 2
        assert grouped[0]["trace_count"] == 2
        exported = client.get("/api/admin/message-processing-conversations/export",
                              headers=admin, params=params)
        assert exported.status_code == 200 and detail_text in exported.text
        package = client.get("/api/admin/message-processing-conversations/export-package",
                             headers=admin, params={"mode": "time", "window": "2h"})
        assert package.status_code == 200
        with zipfile.ZipFile(io.BytesIO(package.content)) as archive:
            manifest = json.loads(archive.read("manifest.json").decode("utf-8"))
            content = json.loads(archive.read(manifest["packages"][0]["file"]).decode("utf-8"))
            assert content["events"][0]["detail"] == detail_text
            assert content["summary"]["success_count"] == 2


def test_delayed_trace_upload_does_not_replace_latest_conversation_or_send_status(tmp_path, monkeypatch):
    cp = FakeControlPlane(tmp_path / "trace-order.db")
    with cp.db() as conn:
        conn.executescript(
            "CREATE TABLE client_tokens(id INTEGER PRIMARY KEY, name TEXT NOT NULL);"
            "INSERT INTO client_tokens(id,name) VALUES(1,'fixture');"
        )
    monkeypatch.setattr(bot_web_console, "_runtime_client", lambda request: {"id": 1, "shop_key": "shop_test"})
    monkeypatch.setattr(bot_client_shop_binding, "ensure_binding",
                        lambda client_id, shop_key, force, seller: {"ok": True, "shop_key": shop_key})
    message_processing_traces.install(cp)
    message_processing_traces.init_db()
    # Fixed Beijing day, with several events arriving out of order and mixed offsets.
    day = (datetime.now(timezone.utc) + timedelta(hours=8)).date()
    base = datetime.fromisoformat(str(day) + "T00:00:00+08:00")
    def event(eid, buyer, when, stage, status):
        return {"event_id": eid, "trace_id": eid.split("-part")[0], "seller": "seller",
                "buyer": buyer, "stage": stage, "status": status,
                "summary": eid, "occurred_at": when.isoformat()}
    items = [
        event("send", "a", base + timedelta(minutes=3), "bot_reply_sent", "success"),
        event("send-part1", "a", base + timedelta(minutes=3), "bot_reply_content_part", "detail"),
        event("other", "b", base + timedelta(minutes=2), "message_received", "processing"),
        event("late", "a", (base + timedelta(minutes=1)).astimezone(timezone.utc), "answer_ready", "ready"),
        event("older", "b", base + timedelta(seconds=30), "delivery_failed", "failed"),
    ]
    admin = {"X-Test-Admin": "yes"}
    with TestClient(cp.app) as client:
        for item in items:
            result = client.post("/api/runtime/v1/message-processing-traces/batch",
                                 headers={"X-Shop-Key": "shop_test"}, json={"events": [item]})
            assert result.status_code == 200
        groups = client.get("/api/admin/message-processing-conversations", headers=admin).json()
        assert [g["buyer"] for g in groups] == ["a", "b"]
        assert groups[0]["latest_status"] == "success"
        assert groups[0]["latest_stage"] == "bot_reply_sent"
        raw = client.get("/api/admin/message-processing-traces", headers=admin).json()
        assert raw[0]["event_id"] == "send-part1"
        response = client.get("/api/admin/message-processing-conversations/export-package",
                              headers=admin, params={"mode": "count", "limit": 1})
        assert response.status_code == 200
        with zipfile.ZipFile(io.BytesIO(response.content)) as archive:
            manifest = json.loads(archive.read("manifest.json"))
            package = json.loads(archive.read(manifest["packages"][0]["file"]))
            assert package["conversation"]["buyer"] == "a"
            assert package["summary"]["latest_status"] == "success"
            assert [e["event_id"] for e in package["events"]] == ["late", "send", "send-part1"]


def test_message_trace_admin_filters_accept_shop_id_and_guard_legacy_alias_conflicts(tmp_path):
    cp = FakeControlPlane(tmp_path / "shop-id-traces.db")
    with cp.db() as conn:
        conn.executescript(
            "CREATE TABLE client_tokens(id INTEGER PRIMARY KEY, name TEXT NOT NULL);"
            "INSERT INTO client_tokens(id,name) VALUES(1,'trace client');"
        )
    message_processing_traces.install(cp)
    message_processing_traces.init_db()
    occurred = "2026-12-26T09:00:00+00:00"
    with cp.db() as conn:
        for shop, event, trace, buyer in (
            ("shop_test", "event-1", "trace-1", "buyer-a"),
            ("shop_other", "event-2", "trace-2", "buyer-b"),
        ):
            conn.execute(
                """INSERT INTO bot_message_processing_traces
                   (client_id,shop_key,event_id,trace_id,seller,buyer,stage,status,summary,detail,
                    duration_ms,occurred_at,created_at)
                   VALUES (1,?,?,?,?,?,'bot_reply_sent','success','sent','reply',1,?,?)""",
                (shop, event, trace, "seller-a", buyer, occurred, occurred),
            )

    admin = {"X-Test-Admin": "yes"}
    base = "/api/admin/message-processing-conversations"
    raw = "/api/admin/message-processing-traces"
    with TestClient(cp.app) as client:
        canonical = client.get(base, headers=admin, params={"shop_id": "shop_test"})
        legacy = client.get(base, headers=admin, params={"shop_key": "shop_test"})
        dual = client.get(base, headers=admin, params={"shop_id": "shop_test", "shop_key": "shop_test"})
        conflict = client.get(base, headers=admin, params={"shop_id": "shop_test", "shop_key": "shop_other"})
        raw_canonical = client.get(raw, headers=admin, params={"shop_id": "shop_test"})
        detail = client.get(base + "/detail", headers=admin, params={
            "client_id": 1, "shop_id": "shop_test", "seller": "seller-a",
            "buyer": "buyer-a", "conversation_date": "2026-12-26",
        })
        detail_legacy = client.get(base + "/detail", headers=admin, params={
            "client_id": 1, "shop_key": "shop_test", "seller": "seller-a",
            "buyer": "buyer-a", "conversation_date": "2026-12-26",
        })
        detail_conflict = client.get(base + "/detail", headers=admin, params={
            "client_id": 1, "shop_id": "shop_test", "shop_key": "shop_other",
            "seller": "seller-a", "buyer": "buyer-a", "conversation_date": "2026-12-26",
        })
        csv_export = client.get(
            base + "/export",
            headers=admin,
            params={"shop_id": "shop_test", "conversation_date": "2026-12-26"},
        )
        zip_export = client.get(base + "/export-package", headers=admin, params={
            "mode": "count", "limit": 10, "shop_id": "shop_test",
        })
        zip_legacy = client.get(base + "/export-package", headers=admin, params={
            "mode": "count", "limit": 10, "shop_key": "shop_test",
        })
        zip_conflict = client.get(base + "/export-package", headers=admin, params={
            "mode": "count", "limit": 10, "shop_id": "shop_test", "shop_key": "shop_other",
        })

    assert canonical.status_code == 200 and [row["shop_key"] for row in canonical.json()] == ["shop_test"]
    assert legacy.status_code == 200 and [row["shop_key"] for row in legacy.json()] == ["shop_test"]
    assert dual.status_code == 200 and len(dual.json()) == 1
    assert conflict.status_code == 422
    assert raw_canonical.status_code == 200 and [row["shop_key"] for row in raw_canonical.json()] == ["shop_test"]
    assert detail.status_code == 200 and detail.json()["shop_id"] == "shop_test"
    assert detail_legacy.status_code == 200 and detail_legacy.json()["shop_id"] == "shop_test"
    assert detail_conflict.status_code == 422
    assert csv_export.status_code == 200 and "shop_test" in csv_export.text and "shop_other" not in csv_export.text
    assert zip_export.status_code == 200
    assert zip_legacy.status_code == 200
    assert zip_conflict.status_code == 422
    with zipfile.ZipFile(io.BytesIO(zip_export.content)) as archive:
        manifest = json.loads(archive.read("manifest.json"))
        assert manifest["package_count"] == 1
