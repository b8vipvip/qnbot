from __future__ import annotations

import contextlib
import hashlib
import sqlite3

import pytest
from fastapi import HTTPException

import bot_shop_authorization as auth
import bot_web_console as core


class FakeControlPlane:
    def __init__(self, path):
        self.path = str(path)

    @contextlib.contextmanager
    def db(self):
        conn = sqlite3.connect(self.path)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        try:
            yield conn
            conn.commit()
        finally:
            conn.close()

    @staticmethod
    def iso_now():
        return "2026-12-19T00:00:00+00:00"

    @staticmethod
    def hash_token(token):
        return hashlib.sha256(token.encode("utf-8")).hexdigest()

    @staticmethod
    def encrypt_secret(token):
        return "test-encrypted:" + token


def setup(tmp_path):
    cp = FakeControlPlane(tmp_path / "shop-auth.db")
    auth._cp = cp
    core._cp = cp
    with cp.db() as conn:
        conn.executescript("""
            CREATE TABLE client_tokens(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                token_hash TEXT NOT NULL UNIQUE,
                token_prefix TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL,
                is_internal INTEGER NOT NULL DEFAULT 0,
                last_used_at TEXT,
                token_cipher TEXT
            );
            INSERT INTO client_tokens(name,token_hash,token_prefix,enabled,created_at,is_internal)
            VALUES('legacy shop','legacy-hash','legacy',1,'2026-12-01',1);
            CREATE TABLE bot_client_shop_binding(
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                runtime_client_id INTEGER,
                is_runtime_alias INTEGER NOT NULL DEFAULT 0,
                bound_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(client_id,shop_key)
            );
            INSERT INTO bot_client_shop_binding
            (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
            VALUES(1,'qn_deterministic12','Seller A',1,0,'2026-12-01','2026-12-01');
        """)
    auth.init_db()
    return cp


def provision(cp, secret="qns_" + "A" * 48):
    with cp.db() as conn:
        conn.execute("""
            INSERT INTO bot_shop_authorizations
            (shop_key_hash,key_prefix,shop_identity_key,runtime_client_id,shop_name,seller,
             enabled,source,created_at,updated_at)
            VALUES(?,?,?,?,?,?,1,'admin','2026-12-01','2026-12-01')
        """, (
            auth._shop_access_key_hash(secret), secret[:12], "qn_deterministic12",
            1, "Seller A", "Seller A",
        ))
    return secret


def test_migrates_legacy_identity_as_candidate_without_treating_it_as_secret(tmp_path):
    cp = setup(tmp_path)
    with cp.db() as conn:
        candidate = conn.execute(
            "SELECT runtime_client_id,shop_identity_key FROM bot_shop_authorization_candidates"
        ).fetchone()
        auth_count = conn.execute("SELECT COUNT(*) FROM bot_shop_authorizations").fetchone()[0]
    assert candidate["runtime_client_id"] == 1
    assert candidate["shop_identity_key"] == "qn_deterministic12"
    assert auth_count == 0
    with pytest.raises(HTTPException) as caught:
        auth.resolve_shop_access_key("qn_deterministic12")
    assert caught.value.status_code == 403


def test_server_issued_shopkey_resolves_to_legacy_data_identity(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    resolved = auth.resolve_shop_access_key(secret)
    assert resolved["id"] == 1
    assert resolved["shop_key"] == "qn_deterministic12"
    assert resolved["auth_mode"] == "shop_key"  # legacy compatibility value
    assert resolved["auth_scheme"] == "shop_access_key"


def test_unknown_and_disabled_shopkeys_are_rejected(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    with pytest.raises(HTTPException) as missing:
        auth.resolve_shop_access_key("")
    assert missing.value.status_code == 401
    with pytest.raises(HTTPException) as unknown:
        auth.resolve_shop_access_key("not-issued-by-server")
    assert unknown.value.status_code == 403
    with cp.db() as conn:
        conn.execute("UPDATE bot_shop_authorizations SET enabled=0")
    with pytest.raises(HTTPException) as disabled:
        auth.resolve_shop_access_key(secret)
    assert disabled.value.status_code == 403


def test_shopkey_maps_to_one_shop_and_one_runtime_principal(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    with cp.db() as conn:
        with pytest.raises(sqlite3.IntegrityError):
            conn.execute("""
                INSERT INTO bot_shop_authorizations
                (shop_key_hash,key_prefix,shop_identity_key,runtime_client_id,shop_name,seller,
                 enabled,source,created_at,updated_at)
                VALUES(?,?,?,?,?,?,1,'admin','2026-12-01','2026-12-01')
            """, (auth._shop_access_key_hash("qns_" + "B" * 48), "qns_BBBBBBB",
                  "qn_anotherid12", 1, "Other", "Other"))
    assert auth.resolve_shop_access_key(secret)["shop_key"] == "qn_deterministic12"


def test_ambiguous_legacy_shop_identity_is_quarantined_instead_of_guessing_owner(tmp_path):
    cp = setup(tmp_path)
    with cp.db() as conn:
        conn.execute("""
            INSERT INTO client_tokens(name,token_hash,token_prefix,enabled,created_at,is_internal)
            VALUES('other','other-hash','other',1,'2026-12-02',1)
        """)
        conn.execute("""
            INSERT INTO bot_client_shop_binding
            (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
            VALUES(2,'qn_conflicted12','Seller B',2,0,'2026-12-02','2026-12-02')
        """)
        conn.execute("""
            INSERT INTO bot_client_shop_binding
            (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
            VALUES(1,'qn_conflicted12','Seller A',1,0,'2026-12-01','2026-12-01')
        """)
    auth.init_db()
    with cp.db() as conn:
        assert conn.execute(
            "SELECT COUNT(*) FROM bot_shop_authorization_candidates WHERE shop_identity_key='qn_conflicted12'"
        ).fetchone()[0] == 0
        assert conn.execute(
            "SELECT COUNT(*) FROM bot_shop_authorization_candidates WHERE shop_identity_key='qn_deterministic12'"
        ).fetchone()[0] == 0
        conflict = conn.execute(
            "SELECT candidate_runtime_ids_json FROM bot_shop_authorization_migration_conflicts WHERE shop_identity_key='qn_conflicted12'"
        ).fetchone()
        shared_conflict = conn.execute(
            "SELECT 1 FROM bot_shop_authorization_migration_conflicts WHERE shop_identity_key='qn_deterministic12'"
        ).fetchone()
    assert conflict is not None
    assert shared_conflict is not None



def test_admin_issues_one_time_shopkey_for_existing_candidate_and_never_stores_plaintext(tmp_path):
    cp = setup(tmp_path)
    data = auth.ShopAuthorizationInput(
        shop_identity_key="qn_deterministic12",
        name="Seller A",
        seller="Seller A",
    )
    result = auth.admin_create_shop(data, "admin")
    assert result["shop"]["shop_id"] == "qn_deterministic12"
    assert result["shop"]["shop_identity_key"] == result["shop"]["shop_id"]
    assert result["shop_key"].startswith("qns_")
    assert len(result["shop_key"]) >= 40
    resolved = auth.resolve_shop_access_key(result["shop_key"])
    assert resolved["shop_key"] == "qn_deterministic12"
    with cp.db() as conn:
        row = conn.execute(
            "SELECT shop_key_hash,key_prefix FROM bot_shop_authorizations"
        ).fetchone()
    assert row["shop_key_hash"] == auth._shop_access_key_hash(result["shop_key"])
    assert result["shop_key"] not in row["shop_key_hash"]
    assert row["key_prefix"] == result["shop_key"][:12]


def test_unauthenticated_registration_cannot_preclaim_shop_identity(tmp_path):
    cp = setup(tmp_path)
    request = type("Request", (), {
        "headers": {"x-shop-key": "qn_newshopid12", "x-shop-seller": "Spoofed Seller"}
    })()
    with pytest.raises(HTTPException) as caught:
        auth.runtime_register_shop(request)
    assert caught.value.status_code == 403
    assert caught.value.detail["code"] == "shop_enrollment_requires_admin_provisioning"
    with cp.db() as conn:
        assert conn.execute(
            "SELECT COUNT(*) FROM bot_shop_authorization_candidates WHERE shop_identity_key=?",
            ("qn_newshopid12",),
        ).fetchone()[0] == 0
        assert conn.execute(
            "SELECT COUNT(*) FROM client_tokens WHERE name='Spoofed Seller'"
        ).fetchone()[0] == 0


def test_admin_can_provision_new_identity_without_public_preclaim(tmp_path):
    cp = setup(tmp_path)
    result = auth.admin_create_shop(auth.ShopAuthorizationInput(
        shop_identity_key="qn_admincreated12", name="Verified Seller", seller="Verified Seller"
    ), "admin")
    resolved = auth.resolve_shop_access_key(result["shop_key"])
    assert resolved["shop_key"] == "qn_admincreated12"
    assert resolved["id"] > 1


def test_admin_toggle_disables_and_restores_only_shop_authorization(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    runtime_id = auth.resolve_shop_access_key(secret)["id"]
    version_before = auth.resolve_shop_access_key(secret)["auth_version"]
    disabled = auth.admin_toggle_shop(runtime_id, "admin")
    assert disabled["enabled"] is False
    with pytest.raises(HTTPException):
        auth.resolve_shop_access_key(secret)
    enabled = auth.admin_toggle_shop(runtime_id, "admin")
    assert enabled["enabled"] is True
    restored = auth.resolve_shop_access_key(secret)
    assert restored["id"] == runtime_id
    assert restored["auth_version"] == version_before + 2
    assert enabled["data_preserved"] is True



def test_web_console_resolves_runtime_shop_identity_from_authorization_registry(tmp_path):
    cp = setup(tmp_path)
    provision(cp)
    with cp.db() as conn:
        assert core._shop_identity_for_runtime_client(conn, 1) == "qn_deterministic12"
        conn.execute("UPDATE bot_shop_authorizations SET enabled=0 WHERE runtime_client_id=1")
        assert core._shop_identity_for_runtime_client(conn, 1) == ""



def test_multiple_legacy_devices_sharing_one_runtime_principal_migrate_as_one_shop(tmp_path):
    cp = setup(tmp_path)
    with cp.db() as conn:
        conn.execute(
            """INSERT INTO bot_client_shop_binding
               (client_id,shop_key,seller,bound_at,updated_at,runtime_client_id,is_runtime_alias)
               VALUES(2,'qn_deterministic12','Seller A','2026-12-19','2026-12-19',1,0)"""
        )
    auth.init_db()
    with cp.db() as conn:
        candidate = conn.execute(
            "SELECT runtime_client_id FROM bot_shop_authorization_candidates WHERE shop_identity_key=?",
            ("qn_deterministic12",),
        ).fetchone()
        conflict = conn.execute(
            "SELECT 1 FROM bot_shop_authorization_migration_conflicts WHERE shop_identity_key=?",
            ("qn_deterministic12",),
        ).fetchone()
    assert candidate is not None
    assert int(candidate["runtime_client_id"]) == 1
    assert conflict is None



def test_unauthenticated_registration_does_not_disclose_existing_shop_authorization_state(tmp_path):
    cp = setup(tmp_path)
    provision(cp)
    request = type("Request", (), {
        "headers": {"x-shop-key": "qn_deterministic12", "x-shop-seller": "Seller A"}
    })()
    with pytest.raises(HTTPException) as caught:
        auth.runtime_register_shop(request)
    assert caught.value.status_code == 403
    assert caught.value.detail["code"] == "shop_enrollment_requires_admin_provisioning"



def test_rotating_shopkey_invalidates_old_key_and_increments_session_version(tmp_path):
    cp = setup(tmp_path)
    old_key = provision(cp)
    runtime_id = auth.resolve_shop_access_key(old_key)["id"]
    old_version = auth.resolve_shop_access_key(old_key)["auth_version"]
    rotated = auth.admin_rotate_shop_key(runtime_id, "admin")
    assert rotated["shop_access_key"].startswith("qns_")
    assert rotated["shop_id"] == "qn_deterministic12"
    assert rotated["shop_identity_key"] == rotated["shop_id"]
    assert rotated["shop_key"] == rotated["shop_access_key"]  # legacy response alias
    assert rotated["shop_access_key"] != old_key
    assert rotated["warning"].startswith("旧服务端授权密钥已立即失效")
    with pytest.raises(HTTPException):
        auth.resolve_shop_access_key(old_key)
    current = auth.resolve_shop_access_key(rotated["shop_access_key"])
    assert current["id"] == runtime_id
    assert current["auth_version"] == old_version + 1


def test_registration_rate_limits_are_persistent_and_global_across_source_addresses(tmp_path):
    cp = setup(tmp_path)
    for index in range(auth._REGISTRATION_GLOBAL_LIMIT):
        request = type("Request", (), {
            "client": type("Client", (), {"host": "198.51.100." + str(index % 250 + 1)})(),
        })()
        # Use unique valid hosts to demonstrate that the global bucket is independent
        # of the per-host bucket.
        request.client.host = "198.18.%d.%d" % (index // 250, index % 250 + 1)
        auth._rate_limit_registration(request)
    request = type("Request", (), {
        "client": type("Client", (), {"host": "203.0.113.99"})(),
    })()
    with pytest.raises(HTTPException) as caught:
        auth._rate_limit_registration(request)
    assert caught.value.status_code == 429
    with cp.db() as conn:
        assert conn.execute(
            "SELECT attempts FROM bot_shop_registration_rate_limits WHERE scope='global'"
        ).fetchone()[0] == auth._REGISTRATION_GLOBAL_LIMIT


def test_registration_rate_limit_rejects_one_source_after_configured_window_quota(tmp_path):
    setup(tmp_path)
    request = type("Request", (), {
        "client": type("Client", (), {"host": "192.0.2.77"})(),
    })()
    for _ in range(auth._REGISTRATION_PER_HOST_LIMIT):
        auth._rate_limit_registration(request)
    with pytest.raises(HTTPException) as caught:
        auth._rate_limit_registration(request)
    assert caught.value.status_code == 429


def test_last_used_write_coalescing_cache_is_bounded(tmp_path):
    setup(tmp_path)
    auth._LAST_USED_TOUCH.clear()
    for index in range(auth._LAST_USED_TOUCH_MAX + 100):
        auth._touch_last_used("identity:" + str(index), "shop_identity_key", "missing-" + str(index))
    assert len(auth._LAST_USED_TOUCH) == auth._LAST_USED_TOUCH_MAX


def test_public_registration_fails_closed_without_creating_candidate_or_principal(tmp_path):
    cp = setup(tmp_path)
    def enrollment_state():
        with cp.db() as conn:
            return (
                [tuple(row) for row in conn.execute(
                    "SELECT * FROM bot_shop_authorization_candidates ORDER BY shop_identity_key"
                )],
                [tuple(row) for row in conn.execute("SELECT * FROM client_tokens ORDER BY id")],
                conn.execute("SELECT COUNT(*) FROM bot_shop_authorizations").fetchone()[0],
            )

    # setup() seeds a legacy binding that init_db() migrates into a candidate.
    # A denied registration must leave that existing state untouched.
    initial_state = enrollment_state()
    assert len(initial_state[0]) == 1
    assert len(initial_state[1]) == 1
    assert initial_state[2] == 0
    request = type("Request", (), {
        "headers": {"x-shop-key": "", "x-shop-seller": "Invalid"},
        "client": type("Client", (), {"host": "192.0.2.88"})(),
    })()
    with pytest.raises(HTTPException) as caught:
        auth.runtime_register_shop(request)
    assert caught.value.status_code == 403
    assert caught.value.detail["code"] == "shop_enrollment_requires_admin_provisioning"
    assert enrollment_state() == initial_state


def test_legacy_bridge_allows_only_preexisting_unmigrated_binding(tmp_path):
    cp = setup(tmp_path)
    legacy = auth.sync_legacy_binding(1, "qn_deterministic12")
    assert legacy["auth_mode"] == "legacy_client_token"
    assert legacy["auth_scheme"] == "legacy_client_token"
    assert legacy["id"] == 1
    with pytest.raises(HTTPException) as caught:
        auth.sync_legacy_binding(1, "qn_unclaimedshop12")
    assert caught.value.status_code == 403


def test_legacy_bridge_rejects_shopkey_migrated_or_revoked_identity(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    with cp.db() as conn:
        conn.execute(
            "UPDATE bot_shop_authorizations SET enabled=0 WHERE shop_identity_key=?",
            ("qn_deterministic12",),
        )
    with pytest.raises(HTTPException) as caught:
        auth.sync_legacy_binding(1, "qn_deterministic12")
    assert caught.value.status_code == 403
    assert "不能回退访问" in str(caught.value.detail)


def test_concurrent_unauthenticated_registration_never_creates_candidates(tmp_path):
    from concurrent.futures import ThreadPoolExecutor
    from threading import Barrier

    cp = setup(tmp_path)
    workers = 8
    barrier = Barrier(workers)

    def register(index):
        request = type("Request", (), {
            "headers": {
                "x-shop-key": "qn_concurrent_shop_01",
                "x-shop-seller": "Spoofed Seller",
            },
            "client": type("Client", (), {"host": f"198.18.0.{index + 1}"})(),
        })()
        barrier.wait(timeout=5)
        with pytest.raises(HTTPException) as caught:
            auth.runtime_register_shop(request)
        return caught.value.status_code

    with ThreadPoolExecutor(max_workers=workers) as pool:
        statuses = list(pool.map(register, range(workers)))

    assert statuses == [403] * workers
    with cp.db() as conn:
        candidates = conn.execute(
            "SELECT COUNT(*) FROM bot_shop_authorization_candidates WHERE shop_identity_key=?",
            ("qn_concurrent_shop_01",),
        ).fetchone()[0]
        principals = conn.execute(
            "SELECT COUNT(*) FROM client_tokens WHERE name='Spoofed Seller' AND is_internal=1"
        ).fetchone()[0]
    assert candidates == 0
    assert principals == 0


def test_concurrent_shopkey_issuance_has_exactly_one_winner(tmp_path):
    from concurrent.futures import ThreadPoolExecutor
    from threading import Barrier

    cp = setup(tmp_path)
    workers = 8
    barrier = Barrier(workers)
    data = auth.ShopAuthorizationInput(
        shop_identity_key="qn_deterministic12",
        name="Seller A",
        seller="Seller A",
    )

    def issue(_):
        barrier.wait(timeout=5)
        try:
            return auth.admin_create_shop(data, "admin")
        except HTTPException as exc:
            return exc

    with ThreadPoolExecutor(max_workers=workers) as pool:
        results = list(pool.map(issue, range(workers)))

    successes = [item for item in results if isinstance(item, dict)]
    failures = [item for item in results if isinstance(item, HTTPException)]
    assert len(successes) == 1
    assert len(failures) == workers - 1
    assert all(item.status_code == 409 for item in failures)
    assert auth.resolve_shop_access_key(successes[0]["shop_key"])["shop_key"] == "qn_deterministic12"
    with cp.db() as conn:
        assert conn.execute("SELECT COUNT(*) FROM bot_shop_authorizations").fetchone()[0] == 1


def test_concurrent_shopkey_rotation_leaves_exactly_one_credential_active(tmp_path):
    from concurrent.futures import ThreadPoolExecutor
    from threading import Barrier

    cp = setup(tmp_path)
    old_key = provision(cp)
    runtime_id = auth.resolve_shop_access_key(old_key)["id"]
    workers = 6
    barrier = Barrier(workers)

    def rotate(_):
        barrier.wait(timeout=5)
        return auth.admin_rotate_shop_key(runtime_id, "admin")["shop_key"]

    with ThreadPoolExecutor(max_workers=workers) as pool:
        issued = list(pool.map(rotate, range(workers)))

    assert len(set(issued)) == workers
    valid = []
    for key in issued:
        try:
            auth.resolve_shop_access_key(key)
            valid.append(key)
        except HTTPException as exc:
            assert exc.status_code == 403
    assert len(valid) == 1
    with cp.db() as conn:
        row = conn.execute(
            "SELECT shop_key_hash,auth_version FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (runtime_id,),
        ).fetchone()
    assert row["shop_key_hash"] == auth._shop_access_key_hash(valid[0])
    assert row["auth_version"] == workers + 1


def test_all_identities_sharing_one_runtime_principal_are_quarantined(tmp_path):
    cp = setup(tmp_path)
    with cp.db() as conn:
        conn.executemany("""
            INSERT INTO bot_client_shop_binding
            (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
            VALUES(?,?,?,1,0,'2026-12-02','2026-12-02')
        """, [
            (2, "qn_shared_shop_b", "Seller B"),
            (3, "qn_shared_shop_c", "Seller C"),
        ])
    auth.init_db()
    with cp.db() as conn:
        for identity in ("qn_deterministic12", "qn_shared_shop_b", "qn_shared_shop_c"):
            assert conn.execute(
                "SELECT 1 FROM bot_shop_authorization_candidates WHERE shop_identity_key=?",
                (identity,),
            ).fetchone() is None
            conflict = conn.execute(
                "SELECT candidate_runtime_ids_json FROM bot_shop_authorization_migration_conflicts WHERE shop_identity_key=?",
                (identity,),
            ).fetchone()
            assert conflict is not None
            assert conflict["candidate_runtime_ids_json"] == "[1]"


def test_admin_can_rename_shop_without_changing_identity_or_credential(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    runtime_id = auth.resolve_shop_access_key(secret)["id"]
    result = auth.admin_rename_shop(runtime_id, auth.ShopAuthorizationRenameInput(name="New Shop Name"), "admin")
    assert result["name"] == "New Shop Name"
    assert auth.resolve_shop_access_key(secret)["shop_key"] == "qn_deterministic12"
    with cp.db() as conn:
        row = conn.execute("SELECT shop_name FROM bot_shop_authorizations WHERE runtime_client_id=?", (runtime_id,)).fetchone()
        candidate = conn.execute("SELECT shop_name FROM bot_shop_authorization_candidates WHERE shop_identity_key='qn_deterministic12'").fetchone()
    assert row["shop_name"] == "New Shop Name"
    assert candidate["shop_name"] == "New Shop Name"


def test_admin_delete_revokes_shop_access_key_with_tombstone_and_preserves_shop_data_principal(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    runtime_id = auth.resolve_shop_access_key(secret)["id"]
    result = auth.admin_delete_shop_authorization(runtime_id, "admin")
    assert result["deleted"] is True
    assert result["shop_id"] == "qn_deterministic12"
    assert result["shop_identity_key"] == result["shop_id"]
    assert result["data_preserved"] is True
    with pytest.raises(HTTPException):
        auth.resolve_shop_access_key(secret)
    with pytest.raises(HTTPException) as legacy:
        auth.sync_legacy_binding(1, "qn_deterministic12")
    assert legacy.value.status_code == 403
    with cp.db() as conn:
        assert conn.execute("SELECT 1 FROM client_tokens WHERE id=?", (runtime_id,)).fetchone() is not None
        assert conn.execute("SELECT 1 FROM bot_shop_authorization_candidates WHERE shop_identity_key='qn_deterministic12'").fetchone() is not None
        tombstone = conn.execute(
            "SELECT shop_key_hash,key_prefix,enabled,auth_version,revoked_at FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (runtime_id,),
        ).fetchone()
    assert tombstone is not None
    assert tombstone["shop_key_hash"] != auth._shop_access_key_hash(secret)
    assert tombstone["key_prefix"] == ""
    assert tombstone["enabled"] == 0
    assert tombstone["auth_version"] == 2
    assert tombstone["revoked_at"]

    # A revoked tombstone has no displayable/usable key. Toggling it must not
    # produce enabled=true with an empty key prefix; explicit reissue is required.
    with pytest.raises(HTTPException) as cannot_enable:
        auth.admin_toggle_shop(runtime_id, "admin")
    assert cannot_enable.value.status_code == 409
    with cp.db() as conn:
        unchanged = conn.execute(
            "SELECT enabled,key_prefix FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (runtime_id,),
        ).fetchone()
    assert unchanged["enabled"] == 0
    assert unchanged["key_prefix"] == ""

    reissued = auth.admin_create_shop(auth.ShopAuthorizationInput(
        shop_identity_key="qn_deterministic12", name="Seller A", seller="Seller A"
    ), "admin")
    assert reissued["shop_access_key"] != secret
    assert auth.resolve_shop_access_key(reissued["shop_access_key"])["id"] == runtime_id
    assert auth.resolve_shop_access_key(reissued["shop_access_key"])["shop_id"] == "qn_deterministic12"
    with pytest.raises(HTTPException):
        auth.resolve_shop_access_key(secret)


def test_admin_can_create_new_shop_with_exact_client_reported_internal_identity(tmp_path):
    cp = setup(tmp_path)
    identity = "qn_clientidentity12"
    result = auth.admin_create_shop(auth.ShopAuthorizationInput(
        shop_identity_key=identity, name="Brand New Shop", seller="Seller C"
    ), "admin")
    assert result["shop_access_key"].startswith("qns_")
    assert result["shop_key"] == result["shop_access_key"]  # legacy response alias
    assert result["shop"]["shop_identity_key"] == identity
    resolved = auth.resolve_shop_access_key(result["shop_access_key"])
    assert resolved["shop_key"] == identity


def test_shop_id_is_the_only_public_business_identity_and_credentials_are_separate(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    resolved = auth.resolve_shop_access_key(secret)
    assert resolved["shop_id"] == "qn_deterministic12"
    assert resolved["shop_key"] == resolved["shop_id"]  # compatibility alias only
    assert secret != resolved["shop_id"]
    assert "runtime_client_id" not in resolved
    session = auth.resolve_shop_identity("qn_deterministic12")
    assert session["shop_id"] == resolved["shop_id"]
    assert session["shop_key"] == resolved["shop_id"]
    assert session["auth_scheme"] == "shop_web_session"
    assert "runtime_client_id" not in session


def test_one_canonical_shop_id_has_one_authorization_and_one_runtime_principal(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    with cp.db() as conn:
        row = conn.execute(
            "SELECT shop_identity_key,runtime_client_id FROM bot_shop_authorizations WHERE shop_key_hash=?",
            (auth._shop_access_key_hash(secret),),
        ).fetchone()
        assert row["shop_identity_key"] == "qn_deterministic12"
        with pytest.raises(sqlite3.IntegrityError):
            conn.execute("""
                INSERT INTO bot_shop_authorizations
                (shop_key_hash,key_prefix,shop_identity_key,runtime_client_id,shop_name,seller,
                 enabled,source,created_at,updated_at)
                VALUES(?,?,?,?,?,?,1,'admin','2026-12-01','2026-12-01')
            """, (auth._shop_access_key_hash("qns_" + "C" * 48), "qns_CCCCCCC",
                  "qn_deterministic12", 99, "Duplicate shop", "Seller A"))
        with pytest.raises(sqlite3.IntegrityError):
            conn.execute("""
                INSERT INTO bot_shop_authorizations
                (shop_key_hash,key_prefix,shop_identity_key,runtime_client_id,shop_name,seller,
                 enabled,source,created_at,updated_at)
                VALUES(?,?,?,?,?,?,1,'admin','2026-12-01','2026-12-01')
            """, (auth._shop_access_key_hash("qns_" + "D" * 48), "qns_DDDDDDD",
                  "qn_otheridentity12", row["runtime_client_id"], "Other shop", "Seller B"))

def test_admin_identity_audit_is_read_only_and_reports_shop_and_runtime_principal_rows(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    with cp.db() as conn:
        conn.executescript("""
            CREATE TABLE bot_audit_shop_rows(
                id INTEGER PRIMARY KEY, shop_key TEXT NOT NULL, payload TEXT
            );
            CREATE TABLE bot_audit_canonical_shop_rows(
                id INTEGER PRIMARY KEY, shop_id TEXT NOT NULL, payload TEXT
            );
            CREATE TABLE bot_audit_principal_rows(
                id INTEGER PRIMARY KEY, client_id INTEGER NOT NULL, payload TEXT
            );
            CREATE INDEX ix_bot_audit_shop_rows_shop_key ON bot_audit_shop_rows(shop_key);
            CREATE INDEX ix_bot_audit_canonical_shop_rows_shop_id ON bot_audit_canonical_shop_rows(shop_id);
            CREATE INDEX ix_bot_audit_principal_rows_client_id ON bot_audit_principal_rows(client_id);
            CREATE TABLE bot_audit_composite_rows(
                id INTEGER PRIMARY KEY, payload TEXT, client_id INTEGER NOT NULL
            );
            CREATE INDEX ix_bot_audit_composite_payload_client
                ON bot_audit_composite_rows(payload,client_id);
            INSERT INTO bot_audit_shop_rows(shop_key,payload)
            VALUES('qn_deterministic12','knowledge');
            INSERT INTO bot_audit_canonical_shop_rows(shop_id,payload)
            VALUES('qn_deterministic12','canonical-shop-id');
            INSERT INTO bot_audit_principal_rows(client_id,payload)
            VALUES(1,'legacy-runtime-state');
        """)
    before = open(cp.path, "rb").read()
    result = auth.admin_shop_identity_audit("qn_deterministic12", "admin")
    after = open(cp.path, "rb").read()
    assert result["ok"] is True
    assert result["scope"] == "qn_deterministic12"
    assert result["read_only"] is True
    assert result["mutated"] is False
    assert result["tables_scanned"] >= 2
    shop = result["shops"][0]
    assert shop["shop_id"] == "qn_deterministic12"
    assert shop["authorized"] is True
    counts = {item["table"]: item for item in shop["data_counts"]}
    assert counts["bot_audit_shop_rows"]["shop_key_rows"] == 1
    assert counts["bot_audit_canonical_shop_rows"]["shop_id_rows"] == 1
    assert counts["bot_audit_principal_rows"]["client_id_rows"] == 1
    assert counts["bot_audit_composite_rows"]["count_skipped_unindexed_dimensions"] == ["client_id"]
    assert before == after
    assert secret != shop["shop_id"]


def test_admin_identity_audit_reports_conflicts_without_attempting_to_merge(tmp_path):
    cp = setup(tmp_path)
    with cp.db() as conn:
        conn.execute("""
            INSERT INTO bot_shop_authorization_migration_conflicts
            (shop_identity_key,candidate_runtime_ids_json,detected_at)
            VALUES('qn_conflicted123','[1,2]','2026-12-20')
        """)
    result = auth.admin_shop_identity_audit("qn_conflicted123", "admin")
    assert result["shops"] == []
    assert result["conflicts"] == [{
        "shop_id": "qn_conflicted123",
        "candidate_runtime_principal_ids": [1, 2],
        "detected_at": "2026-12-20",
    }]
    assert result["mutated"] is False


def test_admin_identity_audit_requires_one_shop_id_to_avoid_unbounded_scans(tmp_path):
    setup(tmp_path)
    with pytest.raises(HTTPException) as caught:
        auth.admin_shop_identity_audit("", "admin")
    assert caught.value.status_code == 422


def test_legacy_resolver_name_remains_a_shop_access_key_compatibility_alias(monkeypatch):
    called = {}
    def resolve(value):
        called["value"] = value
        return {"shop_id": "qn_compat"}
    monkeypatch.setattr(auth, "resolve_shop_access_key", resolve)
    assert auth.resolve_shop_key("qns_compat_secret") == {"shop_id": "qn_compat"}
    assert called["value"] == "qns_compat_secret"


def test_request_shop_id_supports_new_and_legacy_headers_and_rejects_conflict():
    from starlette.requests import Request
    import bot_shop_authorization as auth

    def request(headers):
        raw = [(k.lower().encode(), v.encode()) for k, v in headers.items()]
        return Request({"type": "http", "method": "GET", "path": "/", "headers": raw})

    assert auth.request_shop_id(request({"x-shop-id": "qn_shop123"})) == "qn_shop123"
    assert auth.request_shop_id(request({"x-shop-key": "qn_shop123"})) == "qn_shop123"
    assert auth.request_shop_id(request({"x-shop-id": "qn_shop123", "x-shop-key": "qn_shop123"})) == "qn_shop123"
    with pytest.raises(HTTPException) as conflict:
        auth.request_shop_id(request({"x-shop-id": "qn_shop123", "x-shop-key": "qn_other123"}))
    assert conflict.value.status_code == 400


def test_legacy_bridge_returns_canonical_shop_id(tmp_path):
    setup(tmp_path)
    resolved = auth.sync_legacy_binding(1, "qn_deterministic12")
    assert resolved["shop_id"] == resolved["shop_key"] == "qn_deterministic12"


def test_session_identity_rejects_missing_runtime_principal(tmp_path):
    cp = setup(tmp_path)
    provision(cp)
    with sqlite3.connect(cp.path) as conn:
        conn.execute("PRAGMA foreign_keys=OFF")
        conn.execute("DELETE FROM client_tokens WHERE id=1")
    with pytest.raises(HTTPException) as caught:
        auth.resolve_shop_identity("qn_deterministic12")
    assert caught.value.status_code == 503


def test_knowledge_sync_header_uses_canonical_identity_and_rejects_conflict():
    from starlette.requests import Request
    from knowledge_v2_sync import _runtime_shop_header

    def request(headers):
        return Request({"type": "http", "method": "POST", "path": "/", "headers": [(k.encode(), v.encode()) for k, v in headers.items()]})

    assert _runtime_shop_header(request({"x-shop-id": "shop-a"}), None) == "shop-a"
    assert _runtime_shop_header(request({"x-shop-key": "shop-a"}), "shop-a") == "shop-a"
    with pytest.raises(HTTPException) as caught:
        _runtime_shop_header(request({"x-shop-id": "shop-a", "x-shop-key": "shop-b"}), "shop-b")
    assert caught.value.status_code == 400


@pytest.mark.parametrize("module_name", ["image_knowledge_chunk_transfer", "bot_web_conversation_knowledge"])
def test_image_routes_use_canonical_shop_header(module_name):
    import importlib
    from starlette.requests import Request
    parse = importlib.import_module(module_name)._request_shop_id
    def request(headers):
        return Request({"type": "http", "headers": [(k.encode(), v.encode()) for k, v in headers.items()]})
    assert parse(request({"x-shop-id": "shop-a"})) == "shop-a"
    assert parse(request({"x-shop-key": "shop-a"})) == "shop-a"
    with pytest.raises(HTTPException) as caught:
        parse(request({"x-shop-id": "shop-a", "x-shop-key": "shop-b"}))
    assert caught.value.status_code == 400


def test_runtime_client_enforces_shop_access_key_and_shop_id_pair_without_cross_shop_fallback(tmp_path):
    cp = setup(tmp_path)
    secret_a = provision(cp)
    identity_a = "qn_deterministic12"
    issued_b = auth.admin_create_shop(auth.ShopAuthorizationInput(
        shop_identity_key="qn_secondshopid12",
        name="Seller B",
        seller="Seller B",
    ), "admin")
    secret_b = issued_b["shop_access_key"]
    identity_b = "qn_secondshopid12"

    def request(secret, identity):
        return type("Request", (), {
            "headers": {
                "authorization": "Bearer " + secret,
                "x-shop-id": identity,
            },
            "url": type("Url", (), {"path": "/api/runtime/v1/knowledge/sync"})(),
        })()

    client_a = core._runtime_client(request(secret_a, identity_a))
    client_b = core._runtime_client(request(secret_b, identity_b))
    assert client_a["shop_id"] == identity_a
    assert client_a["auth_scheme"] == "shop_access_key"
    assert client_b["shop_id"] == identity_b
    assert client_b["auth_scheme"] == "shop_access_key"
    assert client_a["id"] != client_b["id"]

    # A valid credential for one shop cannot be paired with another shop's
    # canonical identity header. No legacy-token or nickname fallback may help.
    for secret, wrong_identity in ((secret_a, identity_b), (secret_b, identity_a)):
        with pytest.raises(HTTPException) as mismatch:
            core._runtime_client(request(secret, wrong_identity))
        assert mismatch.value.status_code == 403
        assert mismatch.value.detail == "ShopId 与当前店铺身份不匹配"

    # Revoking one shop must not revoke or grant access to the other shop.
    with cp.db() as conn:
        conn.execute(
            "UPDATE bot_shop_authorizations SET enabled=0 WHERE shop_identity_key=?",
            (identity_a,),
        )
    with pytest.raises(HTTPException) as revoked:
        core._runtime_client(request(secret_a, identity_a))
    assert revoked.value.status_code == 403
    still_valid_b = core._runtime_client(request(secret_b, identity_b))
    assert still_valid_b["shop_id"] == identity_b


def test_runtime_client_uses_legacy_token_only_for_preexisting_unmigrated_binding(tmp_path):
    cp = setup(tmp_path)
    legacy_token = "legacy-client-token-for-migration"
    with cp.db() as conn:
        conn.execute(
            "UPDATE client_tokens SET token_hash=? WHERE id=1",
            (cp.hash_token(legacy_token),),
        )

    request = type("Request", (), {
        "headers": {
            "authorization": "Bearer " + legacy_token,
            "x-shop-id": "qn_deterministic12",
        },
        "url": type("Url", (), {"path": "/api/runtime/v1/knowledge/sync"})(),
    })()
    client = core._runtime_client(request)
    assert client["auth_mode"] == "legacy_client_token"
    assert client["auth_scheme"] == "legacy_client_token"
    assert client["id"] == 1
    assert client["shop_id"] == "qn_deterministic12"

    # Once the ShopId has a registry row, even a disabled/revoked row blocks
    # the legacy-token bridge; only a fresh ShopAccessKey reissue can restore it.
    secret = provision(cp)
    with cp.db() as conn:
        conn.execute(
            "UPDATE bot_shop_authorizations SET enabled=0 WHERE shop_identity_key=?",
            ("qn_deterministic12",),
        )
    with pytest.raises(HTTPException) as revoked:
        core._runtime_client(request)
    assert revoked.value.status_code == 403
    assert revoked.value.detail == "该店铺已迁移到 ShopAccessKey 授权，旧客户端令牌不能回退访问"


def test_admin_shop_identity_audit_compares_client_token_fingerprint_without_exposing_hash(tmp_path):
    cp = setup(tmp_path)
    secret = provision(cp)
    matching = hashlib.sha256(secret.encode("utf-8")).hexdigest()[:12]
    wrong = ("0" if matching[0] != "0" else "1") + matching[1:]

    result = auth.admin_shop_identity_audit(
        "qn_deterministic12", "admin", client_token_fingerprint=matching
    )
    shop = result["shops"][0]
    assert shop["credential_fingerprint_matches"] is True
    assert "shop_key_hash" not in shop
    assert secret not in str(result)

    mismatch = auth.admin_shop_identity_audit(
        "qn_deterministic12", "admin", client_token_fingerprint=wrong
    )
    assert mismatch["shops"][0]["credential_fingerprint_matches"] is False

    without_fingerprint = auth.admin_shop_identity_audit("qn_deterministic12", "admin")
    assert without_fingerprint["shops"][0]["credential_fingerprint_matches"] is None

    with pytest.raises(HTTPException) as invalid:
        auth.admin_shop_identity_audit(
            "qn_deterministic12", "admin", client_token_fingerprint="not-a-fingerprint"
        )
    assert invalid.value.status_code == 422


def test_admin_shop_list_exposes_canonical_shop_id_for_authorizations_and_conflicts(tmp_path):
    cp = setup(tmp_path)
    provision(cp)
    with cp.db() as conn:
        conn.execute(
            """INSERT INTO bot_shop_authorization_migration_conflicts
               (shop_identity_key,candidate_runtime_ids_json,detected_at)
               VALUES('qn_conflicted123','[1,2]','2026-12-20')"""
        )
    rows = auth.admin_list_shops("admin")
    authorized = next(row for row in rows if row.get("shop_identity_key") == "qn_deterministic12")
    conflict = next(row for row in rows if row.get("shop_identity_key") == "qn_conflicted123")
    assert authorized["shop_id"] == authorized["shop_identity_key"] == "qn_deterministic12"
    assert conflict["shop_id"] == conflict["shop_identity_key"] == "qn_conflicted123"
    assert conflict["migration_conflict"] is True


def test_admin_identity_audit_prefers_canonical_shop_id_and_rejects_conflicting_legacy_alias(tmp_path):
    setup(tmp_path)
    provision(auth._cp)
    canonical = auth.admin_shop_identity_audit("",
        "admin", shop_id="qn_deterministic12")
    legacy = auth.admin_shop_identity_audit(
        "qn_deterministic12", "admin")
    matching = auth.admin_shop_identity_audit(
        "qn_deterministic12", "admin", shop_id="qn_deterministic12")
    assert canonical["scope"] == "qn_deterministic12"
    assert legacy["scope"] == canonical["scope"]
    assert matching["scope"] == canonical["scope"]
    with pytest.raises(HTTPException) as conflict:
        auth.admin_shop_identity_audit(
            "qn_otheridentity12", "admin", shop_id="qn_deterministic12")
    assert conflict.value.status_code == 422


def test_admin_shop_provisioning_accepts_canonical_shop_id_and_legacy_alias(tmp_path):
    cp = setup(tmp_path)
    canonical = auth.admin_create_shop(auth.ShopAuthorizationInput(
        shop_id="qn_canonical123", name="Canonical Shop", seller="Seller Canonical"
    ), "admin")
    assert canonical["shop"]["shop_id"] == "qn_canonical123"
    assert auth.resolve_shop_access_key(canonical["shop_access_key"])["shop_id"] == "qn_canonical123"

    legacy = auth.admin_create_shop(auth.ShopAuthorizationInput(
        shop_identity_key="qn_legacyinput12", name="Legacy Shop", seller="Seller Legacy"
    ), "admin")
    assert legacy["shop"]["shop_id"] == "qn_legacyinput12"
    assert auth.resolve_shop_access_key(legacy["shop_access_key"])["shop_id"] == "qn_legacyinput12"


def test_admin_shop_provisioning_rejects_conflicting_canonical_and_legacy_shop_ids(tmp_path):
    cp = setup(tmp_path)
    with pytest.raises(HTTPException) as caught:
        auth.admin_create_shop(auth.ShopAuthorizationInput(
            shop_id="qn_canonical123",
            shop_identity_key="qn_otheridentity12",
            name="Conflicting Shop",
            seller="Seller",
        ), "admin")
    assert caught.value.status_code == 422
    with cp.db() as conn:
        assert conn.execute(
            "SELECT COUNT(*) FROM bot_shop_authorization_candidates WHERE shop_identity_key IN (?,?)",
            ("qn_canonical123", "qn_otheridentity12"),
        ).fetchone()[0] == 0

def test_rotating_disabled_shop_authorization_keeps_it_disabled_until_explicit_enable(tmp_path):
    cp = setup(tmp_path)
    old_key = provision(cp)
    original = auth.resolve_shop_access_key(old_key)
    runtime_id = original["id"]

    disabled = auth.admin_toggle_shop(runtime_id, "admin")
    assert disabled["enabled"] is False
    rotated = auth.admin_rotate_shop_key(runtime_id, "admin")

    assert rotated["enabled"] is False
    assert rotated["shop_id"] == original["shop_id"]
    assert rotated["shop_access_key"] != old_key
    with pytest.raises(HTTPException) as old_rejected:
        auth.resolve_shop_access_key(old_key)
    assert old_rejected.value.status_code == 403
    with pytest.raises(HTTPException) as new_still_disabled:
        auth.resolve_shop_access_key(rotated["shop_access_key"])
    assert new_still_disabled.value.status_code == 403

    enabled = auth.admin_toggle_shop(runtime_id, "admin")
    assert enabled["enabled"] is True
    restored = auth.resolve_shop_access_key(rotated["shop_access_key"])
    assert restored["id"] == runtime_id
    assert restored["shop_id"] == original["shop_id"]
    assert restored["auth_version"] == original["auth_version"] + 3

@pytest.mark.parametrize(
    ("auth_mode", "auth_scheme"),
    [
        ("shop_key", "shop_access_key"),
        ("legacy_client_token", "legacy_client_token"),
    ],
)
def test_runtime_verify_preserves_canonical_auth_scheme_without_exposing_principal_or_secret(
    monkeypatch, tmp_path, auth_mode, auth_scheme
):
    setup(tmp_path)
    identity = "qn_verify_scheme_123"
    runtime = {
        "id": 71,
        "runtime_client_id": 71,
        "shop_id": identity,
        "shop_key": identity,
        "auth_mode": auth_mode,
        "auth_scheme": auth_scheme,
        "auth_version": 4,
    }
    monkeypatch.setattr(auth, "request_shop_id", lambda request: identity)
    monkeypatch.setattr(auth.core, "_runtime_client", lambda request: runtime)

    result = auth.runtime_verify_shop_key(object())

    assert result["ok"] is True
    assert result["shop"]["shop_id"] == identity
    assert result["shop"]["shop_key"] == identity
    assert result["shop"]["auth_mode"] == auth_mode
    assert result["shop"]["auth_scheme"] == auth_scheme
    assert result["shop"]["auth_version"] == 4
    assert "id" not in result["shop"]
    assert "runtime_client_id" not in result["shop"]
    assert "shop_access_key" not in result["shop"]


def test_runtime_verify_rejects_identity_header_mismatch_before_returning_auth_scheme(monkeypatch, tmp_path):
    setup(tmp_path)
    runtime = {
        "id": 71,
        "shop_id": "qn_verify_scheme_123",
        "shop_key": "qn_verify_scheme_123",
        "auth_mode": "shop_key",
        "auth_scheme": "shop_access_key",
    }
    monkeypatch.setattr(auth, "request_shop_id", lambda request: "qn_other_shop_456")
    monkeypatch.setattr(auth.core, "_runtime_client", lambda request: runtime)

    with pytest.raises(HTTPException) as caught:
        auth.runtime_verify_shop_key(object())
    assert caught.value.status_code == 403

