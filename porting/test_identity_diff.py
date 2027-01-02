import contextlib
import base64
from datetime import datetime, timedelta, timezone
import hashlib
import hmac
import http.server
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import unittest
from urllib.parse import parse_qs, urlsplit

PORTING = Path(__file__).resolve().parent
ROOT = PORTING.parent
RUNNER = PORTING / "Invoke-IdentityDiff.ps1"


def lines(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]


def normalize_route_path(path):
    path = re.sub(
        r"@(?:id|conversation|message|config|knowledge-base|embedding-config):[\w-]+|no-id",
        "@id",
        path,
    )
    return re.sub(r"^/knowledge-bases/[^/]+", "/knowledge-bases/@id", path)


def self_comparison_summary(suites=None):
    lock = json.loads((PORTING / "reference-lock.json").read_text(encoding="utf-8"))
    groups = [("identityCases", lock["identityCases"])]
    if "chatCases" in lock:
        groups.append(("chatCases", lock["chatCases"]))
    if "aiCases" in lock:
        groups.append(("aiCases", lock["aiCases"]))
    if "knowledgeBaseCases" in lock:
        groups.append(("knowledgeBaseCases", lock["knowledgeBaseCases"]))
    cases = [case for _, group in groups for name, names in group.items()
             if suites is None or name in suites for case in names]
    routes = set()
    for _, group in groups:
        for name in group:
            if suites is not None and name not in suites:
                continue
            for scenario in lines(PORTING / "corpus" / name / "scenarios.jsonl"):
                path = normalize_route_path(scenario["path"])
                routes.add((scenario["method"], path))
    return (f"{2 * len(cases)} scenarios, {2 * len(routes)} method/path combinations, "
            "zero differences.")


@contextlib.contextmanager
def copied_corpus():
    directory = ROOT / (".identity-test-" + secrets.token_hex(8))
    shutil.copytree(PORTING / "corpus", directory)
    try:
        yield directory
    finally:
        shutil.rmtree(directory)


@contextlib.contextmanager
def stub(response):
    class Handler(http.server.BaseHTTPRequestHandler):
        def do_POST(self):
            self.rfile.read(int(self.headers.get("Content-Length", 0)))
            self.server.requests += 1
            if self.server.requests > 1:
                self.send_error(503)
                return
            self.send_response(400)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.end_headers()
            self.wfile.write(response)

        def log_message(self, *_):
            pass

    with http.server.HTTPServer(("127.0.0.1", 0), Handler) as server:
        server.requests = 0
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield server, f"http://127.0.0.1:{server.server_port}"
        finally:
            server.shutdown()
            worker.join(5)


@contextlib.contextmanager
def counting_stub(response):
    class Handler(http.server.BaseHTTPRequestHandler):
        def _reply(self):
            self.rfile.read(int(self.headers.get("Content-Length", 0)))
            self.server.requests += 1
            self.send_response(400)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.end_headers()
            self.wfile.write(response)

        do_GET = _reply
        do_POST = _reply
        do_PUT = _reply
        do_DELETE = _reply
        do_PATCH = _reply

        def log_message(self, *_):
            pass

    with http.server.HTTPServer(("127.0.0.1", 0), Handler) as server:
        server.requests = 0
        server.paths = []
        server.headers_seen = []
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield server, f"http://127.0.0.1:{server.server_port}"
        finally:
            server.shutdown()
            worker.join(5)


@contextlib.contextmanager
def recording_stub(respond):
    class Handler(http.server.BaseHTTPRequestHandler):
        def _reply(self):
            self.server.request_body = self.rfile.read(
                int(self.headers.get("Content-Length", 0))
            ).decode("utf-8")
            self.server.requests += 1
            self.server.paths.append(self.path)
            self.server.headers_seen.append(dict(self.headers.items()))
            response = self.server.respond(self.server.requests, self.path, self.headers, self.server)
            status, body = response[:2]
            content_type = response[2] if len(response) == 3 else "application/json; charset=utf-8"
            payload = b"" if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
            self.send_response(status)
            if content_type:
                self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            if payload:
                self.wfile.write(payload)

        do_GET = _reply
        do_POST = _reply
        do_PUT = _reply
        do_DELETE = _reply
        do_PATCH = _reply

        def log_message(self, *_):
            pass

    with http.server.HTTPServer(("127.0.0.1", 0), Handler) as server:
        server.requests = 0
        server.paths = []
        server.headers_seen = []
        server.respond = respond
        server.details = {}
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield server, f"http://127.0.0.1:{server.server_port}"
        finally:
            server.shutdown()
            worker.join(5)


def invoke(*args, encryption_key=None, timeout=30):
    env = dict(os.environ, IDENTITY_DIFF_DISPOSABLE="1",
               ENCRYPTION_KEY=encryption_key or secrets.token_hex(32))
    for name in ("ADMIN_PASSWORD", "IDENTITY_DIFF_AGENT_PASSWORD", "IDENTITY_DIFF_NEW_PASSWORD",
                 "IDENTITY_DIFF_WRONG_PASSWORD", "IDENTITY_DIFF_RESET1_PASSWORD",
                 "IDENTITY_DIFF_RESET2_PASSWORD"):
        env[name] = secrets.token_hex(18)
    return subprocess.run(
        ["pwsh", "-NoProfile", "-File", str(RUNNER), *map(str, args)],
        cwd=ROOT, env=env, encoding="utf-8", errors="replace", timeout=timeout,
        capture_output=True,
    )


class IdentityDiffTests(unittest.TestCase):
    def rejected(self, result, why):
        self.assertEqual(result.returncode, 1)
        self.assertIn(why, result.stderr)

    def test_record_rejects_operator_origin_without_contacting_it(self):
        with stub(b'{"error":"fixture"}') as (server, address):
            result = invoke("-Mode", "Record", "-BaseUri", address)
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Record does not accept")

    def test_record_rejects_suite_before_fixture_start(self):
        result = invoke("-Mode", "Record", "-Suite", "auth")
        self.rejected(result, "Record does not accept -Suite.")

    def test_verify_executes_only_selected_auth_scenarios_for_both_prefixes(self):
        with counting_stub(b'{"error":"fixture"}') as (server, address):
            result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", "auth")
        self.assertEqual(server.requests, 12)
        self.assertEqual(result.returncode, 1)
        self.assertIn("differences.", result.stderr)

    def test_unknown_suite_is_rejected_before_any_request(self):
        with counting_stub(b'{"error":"fixture"}') as (server, address):
            result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", "unknown")
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Unknown suite 'unknown'.")

    def test_duplicate_suite_is_rejected_before_any_request(self):
        with counting_stub(b'{"error":"fixture"}') as (server, address):
            result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", "auth,auth")
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Duplicate suite 'auth'.")

    def test_suite_dependencies_are_rejected_before_any_request(self):
        for suite, diagnostic in (
            ("users", "Suite 'users' requires 'auth'."),
            ("profile", "Suite 'profile' requires 'auth' and 'users'."),
        ):
            with self.subTest(suite=suite), counting_stub(b'{"error":"fixture"}') as (server, address):
                result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", suite)
                self.assertEqual(server.requests, 0)
            self.rejected(result, diagnostic)

    def test_chat_suites_require_auth_and_users_before_any_request(self):
        for suite in ("conversations", "messages"):
            with self.subTest(suite=suite), counting_stub(b'{"error":"fixture"}') as (server, address):
                result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", suite)
                self.assertEqual(server.requests, 0)
            self.rejected(result, f"Suite '{suite}' requires 'auth' and 'users'.")

    def test_users_suite_requires_profile_cleanup_before_any_request(self):
        with counting_stub(b'{"error":"fixture"}') as (server, address):
            result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", "auth,users")
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Suite verification with 'users' requires 'profile' cleanup.")

    def test_messages_suite_requires_conversations_before_any_request(self):
        suite = "auth,users,profile,health,messages"
        with counting_stub(b'{"error":"fixture"}') as (server, address):
            result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", suite)
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Suite 'messages' requires 'conversations'.")

    def test_ai_suite_dependencies_are_rejected_before_any_request(self):
        for suite, diagnostic in (
            ("ai-configs", "Suite 'ai-configs' requires 'auth'."),
            ("ai-prompts", "Suite 'ai-prompts' requires 'auth'."),
            ("ai-chat",
             "Suite 'ai-chat' requires 'auth', 'ai-configs', 'conversations' and 'messages'."),
            ("auth,ai-configs,ai-chat",
             "Suite 'ai-chat' requires 'auth', 'ai-configs', 'conversations' and 'messages'."),
        ):
            with self.subTest(suite=suite), counting_stub(b'{"error":"fixture"}') as (server, address):
                result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", suite)
                self.assertEqual(server.requests, 0)
            self.rejected(result, diagnostic)

    def test_knowledge_bases_suite_requires_auth_before_any_request(self):
        with counting_stub(b'{"error":"fixture"}') as (server, address):
            result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", "knowledge-bases")
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Suite 'knowledge-bases' requires 'auth'.")

    def test_knowledge_base_cases_and_routes_are_locked_for_both_prefixes(self):
        lock = json.loads((PORTING / "reference-lock.json").read_text(encoding="utf-8"))
        groups = lock.get("knowledgeBaseCases", {})
        self.assertEqual(set(groups), {"knowledge-bases"})
        cases = groups["knowledge-bases"]
        self.assertEqual(len(cases), 36)
        self.assertIn("kb-patch-rag-null", cases)
        self.assertTrue({
            "kb-c14-disable-agent-access",
            "kb-c14-agent-access-after-disable",
            "kb-c14-admin-access-after-disable",
            "kb-c14-restore-agent-access",
        }.issubset(cases))

        scenarios = lines(PORTING / "corpus" / "knowledge-bases" / "scenarios.jsonl")
        expected = lines(PORTING / "corpus" / "knowledge-bases" / "go.expected.jsonl")
        self.assertEqual([row["case"] for row in scenarios], cases)
        self.assertEqual(
            [row["case"] for row in expected],
            [f"/{case}" for case in cases] + [f"/api/{case}" for case in cases])
        routes = {
            (row["method"], normalize_route_path(row["path"]))
            for row in scenarios
        }
        self.assertTrue({
            ("GET", "/knowledge-bases"),
            ("POST", "/knowledge-bases"),
            ("GET", "/knowledge-bases/@id"),
            ("PUT", "/knowledge-bases/@id"),
            ("DELETE", "/knowledge-bases/@id"),
            ("PATCH", "/knowledge-bases/@id/rag-enabled"),
            ("GET", "/knowledge-bases/@id/documents"),
            ("PUT", "/agent/embedding-config"),
        }.issubset(routes))
        self.assertIn(
            f"{2 * len(cases)} scenarios, {2 * len(routes)} method/path combinations, zero differences.",
            self_comparison_summary({"knowledge-bases"}),
        )

    def test_knowledge_base_and_embedding_config_aliases_normalize_ids_and_timestamps(self):
        def timestamp():
            now = datetime.now(timezone(timedelta(hours=8)))
            return now.strftime("%Y-%m-%dT%H:%M:%S+08:00")

        with copied_corpus() as corpus:
            scenario_path = corpus / "health" / "scenarios.jsonl"
            scenarios = lines(scenario_path)
            scenarios[0].update(bindKnowledgeBase="main", idKind="knowledgeBase")
            scenarios[1].update(
                path="/knowledge-bases/@knowledge-base:main",
                idKind="knowledgeBase",
            )
            scenarios[2].update(
                bindEmbeddingConfig="singleton",
                touchEmbeddingConfig="singleton",
                idKind="embeddingConfig",
            )
            scenario_path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in scenarios),
                encoding="utf-8",
            )

            expected_path = corpus / "health" / "go.expected.jsonl"
            expected = lines(expected_path)
            knowledge_base = {
                "id": "@knowledge-base:main",
                "created_at": "@created",
                "updated_at": "@created",
            }
            for index in (0, 3):
                expected[index]["body"] = knowledge_base.copy()
            for index in (1, 4):
                expected[index].update(
                    path="/knowledge-bases/@knowledge-base:main",
                    body={"error": "fixture", **knowledge_base},
                )
            for index in (2, 5):
                expected[index]["body"] = {
                    "id": "@embedding-config:singleton",
                    "updated_at": "@updated",
                }
            expected_path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in expected),
                encoding="utf-8",
            )

            def respond(number, _path, _headers, _server):
                case_index = (number - 1) % 3
                if case_index < 2:
                    stamp = server_stamp(server, case_index, timestamp)
                    body = knowledge_base_raw(case_index, stamp)
                    if case_index == 1:
                        body["error"] = "fixture"
                    return (200 if case_index == 0 else 503), body
                return 200, {"id": 7, "updated_at": timestamp()}

            def server_stamp(server, case_index, create_timestamp):
                prefix_index = (server.requests - 1) // 3
                if case_index == 0:
                    server.details[prefix_index] = create_timestamp()
                return server.details[prefix_index]

            def knowledge_base_raw(_case_index, value):
                return {
                    "id": 11,
                    "created_at": value,
                    "updated_at": value,
                }

            with recording_stub(respond) as (server, address):
                result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                                "-BaseUri", address, "-Suite", "health")
            self.assertEqual(server.requests, 6, result.stderr)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("6 scenarios, 6 method/path combinations, zero differences.", result.stdout)
            self.assertEqual(server.paths[1], "/knowledge-bases/11")
            self.assertEqual(server.paths[4], "/api/knowledge-bases/11")

    def test_c14_empty_response_markers_are_restricted_to_the_pinned_config_scenario(self):
        cases = lines(PORTING / "corpus" / "knowledge-bases" / "scenarios.jsonl")
        scenarios = {row["case"]: row for row in cases}
        disable = scenarios["kb-c14-disable-agent-access"]
        self.assertEqual(disable["method"], "PUT")
        self.assertEqual(disable["path"], "/agent/embedding-config")
        self.assertIs(disable.get("allowEmpty404"), True)
        self.assertIs(disable.get("allowEmptyMaskedApiKey"), True)
        self.assertNotIn("api_key", disable.get("body", {}))
        restore = scenarios["kb-c14-restore-agent-access"]
        self.assertEqual(restore["method"], "PUT")
        self.assertEqual(restore["path"], "/agent/embedding-config")
        self.assertNotIn("allowEmpty404", restore)
        self.assertIs(restore.get("allowEmptyMaskedApiKey"), True)
        self.assertNotIn("api_key", restore.get("body", {}))

        expected = lines(PORTING / "corpus" / "knowledge-bases" / "go.expected.jsonl")
        for name in (
            "/kb-c14-disable-agent-access",
            "/api/kb-c14-disable-agent-access",
            "/kb-c14-restore-agent-access",
            "/api/kb-c14-restore-agent-access",
        ):
            row = next(item for item in expected if item["case"] == name)
            self.assertEqual(row["body"]["api_key_masked"], "@masked-api-key-empty")

        invalid_markers = (
            ("health", "health-ok", "allowEmpty404"),
            ("knowledge-bases", "kb-create-main", "allowEmptyMaskedApiKey"),
            ("knowledge-bases", "kb-c14-restore-agent-access", "allowEmpty404"),
        )
        for group, case_name, marker in invalid_markers:
            with self.subTest(marker=marker), copied_corpus() as corpus:
                path = corpus / group / "scenarios.jsonl"
                rows = lines(path)
                next(row for row in rows if row["case"] == case_name)[marker] = True
                path.write_text(
                    "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in rows),
                    encoding="utf-8",
                )
                with counting_stub(b'{"error":"fixture"}') as (server, address):
                    result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                                    "-BaseUri", address, "-Suite", "auth")
                    self.assertEqual(server.requests, 0)
                self.rejected(result, "Scenario-only response marker is not permitted")

        with copied_corpus() as corpus:
            path = corpus / "health" / "go.expected.jsonl"
            rows = lines(path)
            rows[0]["body"]["api_key_masked"] = "masked-fixture-value"
            path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in rows),
                encoding="utf-8",
            )
            with counting_stub(b'{"error":"fixture"}') as (server, address):
                result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                                "-BaseUri", address, "-Suite", "auth")
                self.assertEqual(server.requests, 0)
        self.rejected(result, "API-key value in expected output")

    def test_unmarked_later_empty_masked_api_key_is_rejected(self):
        with copied_corpus() as corpus:
            scenario_path = corpus / "knowledge-bases" / "scenarios.jsonl"
            scenarios = lines(scenario_path)
            restore = next(row for row in scenarios if row["case"] == "kb-c14-restore-agent-access")
            restore.pop("allowEmptyMaskedApiKey", None)
            scenario_path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in scenarios),
                encoding="utf-8",
            )

            expected_path = corpus / "knowledge-bases" / "go.expected.jsonl"
            expected = lines(expected_path)
            for row in expected:
                if row["case"] in (
                    "/kb-c14-restore-agent-access",
                    "/api/kb-c14-restore-agent-access",
                ):
                    row["body"].pop("api_key_masked", None)
            expected_path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in expected),
                encoding="utf-8",
            )

            auth_cases = lines(corpus / "auth" / "scenarios.jsonl")
            cases = auth_cases + scenarios
            key = secrets.token_hex(32)

            def timestamp_now():
                return datetime.now(timezone(timedelta(hours=8))).strftime(
                    "%Y-%m-%dT%H:%M:%S+08:00"
                )

            seen_cases = []

            def respond(number, _path, _headers, server):
                scenario = cases[(number - 1) % len(cases)]
                seen_cases.append(scenario["case"])
                if scenario["case"] == "login-admin" or scenario.get("token"):
                    body = json.loads(server.request_body)
                    user_id = server.user_ids[body["username"]]
                    expiry = int(time.time()) + 86400
                    payload = base64.urlsafe_b64encode(
                        f"{user_id}:{expiry}".encode("utf-8")
                    ).rstrip(b"=").decode("ascii")
                    signature = base64.urlsafe_b64encode(
                        hmac.new(key.encode("utf-8"), payload.encode("ascii"), hashlib.sha256).digest()
                    ).rstrip(b"=").decode("ascii")
                    return 200, {
                        "user_id": user_id,
                        "ws_token": f"{payload}.{signature}",
                        "ws_token_exp": expiry,
                    }
                if scenario.get("bind"):
                    user_id = 2 if scenario["bind"] == "kb-chat" else 3
                    server.user_ids[scenario["body"]["username"]] = user_id
                    return 200, {"user": {"id": user_id}}
                if scenario.get("bindKnowledgeBase"):
                    knowledge_base_id = 101 if scenario["bindKnowledgeBase"] == "main" else 102
                    return 200, {"id": knowledge_base_id}
                if scenario.get("bindEmbeddingConfig") or scenario["case"] == "kb-c14-restore-agent-access":
                    return 200, {
                        "id": 1,
                        "updated_at": timestamp_now(),
                        "embedding_type": "openai",
                        "api_url": "",
                        "api_key_masked": "",
                        "model": "text-embedding-3-small",
                        "customer_can_use_kb": scenario["body"]["customer_can_use_kb"],
                        "visitor_web_search_enabled": False,
                        "web_search_source": "custom",
                    }
                return scenario["status"], {"error": "fixture"}

            with recording_stub(respond) as (server, address):
                server.user_ids = {"identity-fixture-admin": 1}
                result = invoke(
                    "-Mode", "Verify",
                    "-CorpusPath", corpus,
                    "-BaseUri", address,
                    "-Suite", "auth,knowledge-bases",
                    encryption_key=key,
                    timeout=120,
                )
            self.assertEqual(seen_cases.count("kb-c14-restore-agent-access"), 1)
            self.assertIn("Credential-shaped response field at $.body", result.stderr)

    def test_only_marked_c14_route_accepts_an_empty_non_json_404(self):
        key = secrets.token_hex(32)

        def timestamp_now():
            return datetime.now(timezone(timedelta(hours=8))).strftime("%Y-%m-%dT%H:%M:%S+08:00")

        for empty_case, expected_count in (
            ("kb-c14-disable-agent-access", 84),
            ("kb-c14-restore-agent-access", 39),
        ):
            with self.subTest(case=empty_case), copied_corpus() as corpus:
                scenarios = (
                    lines(corpus / "auth" / "scenarios.jsonl")
                    + lines(corpus / "knowledge-bases" / "scenarios.jsonl")
                )
                if empty_case == "kb-c14-disable-agent-access":
                    scenario_path = corpus / "knowledge-bases" / "scenarios.jsonl"
                    scenario_rows = lines(scenario_path)
                    next(row for row in scenario_rows if row["case"] == "kb-c14-restore-agent-access").pop(
                        "allowEmptyMaskedApiKey", None
                    )
                    scenario_path.write_text(
                        "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in scenario_rows),
                        encoding="utf-8",
                    )
                    scenarios = (
                        lines(corpus / "auth" / "scenarios.jsonl")
                        + lines(scenario_path)
                    )
                    expected_path = corpus / "knowledge-bases" / "go.expected.jsonl"
                    expected_rows = lines(expected_path)
                    for row in expected_rows:
                        if row["case"] in (
                            "/kb-c14-restore-agent-access",
                            "/api/kb-c14-restore-agent-access",
                        ):
                            row["body"].pop("api_key_masked", None)
                    expected_path.write_text(
                        "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in expected_rows),
                        encoding="utf-8",
                    )

                def respond(number, _path, _headers, server):
                    scenario = scenarios[(number - 1) % len(scenarios)]
                    if scenario["case"] == empty_case:
                        return 404, None, ""
                    if scenario["case"] == "login-admin" or scenario.get("token"):
                        body = json.loads(server.request_body)
                        user_id = server.user_ids[body["username"]]
                        expiry = int(time.time()) + 86400
                        payload = base64.urlsafe_b64encode(
                            f"{user_id}:{expiry}".encode("utf-8")
                        ).rstrip(b"=").decode("ascii")
                        signature = base64.urlsafe_b64encode(
                            hmac.new(key.encode("utf-8"), payload.encode("ascii"), hashlib.sha256).digest()
                        ).rstrip(b"=").decode("ascii")
                        return 200, {
                            "user_id": user_id,
                            "ws_token": f"{payload}.{signature}",
                            "ws_token_exp": expiry,
                        }
                    if scenario.get("bind"):
                        user_id = 2 if scenario["bind"] == "kb-chat" else 3
                        server.user_ids[scenario["body"]["username"]] = user_id
                        return 200, {"user": {"id": user_id}}
                    if scenario.get("bindKnowledgeBase"):
                        knowledge_base_id = 101 if scenario["bindKnowledgeBase"] == "main" else 102
                        return 200, {"id": knowledge_base_id}
                    if scenario.get("bindEmbeddingConfig") or (
                        scenario["case"] == "kb-c14-restore-agent-access"
                        and empty_case != "kb-c14-disable-agent-access"
                    ):
                        return 200, {
                            "id": 1,
                            "updated_at": timestamp_now(),
                            "api_key_masked": "",
                        }
                    return scenario["status"], {"error": "fixture"}

                with recording_stub(respond) as (server, address):
                    server.user_ids = {"identity-fixture-admin": 1}
                    result = invoke(
                        "-Mode", "Verify",
                        "-CorpusPath", corpus,
                        "-BaseUri", address,
                        "-Suite", "auth,knowledge-bases",
                        encryption_key=key,
                        timeout=120,
                    )
            self.assertEqual(server.requests, expected_count, result.stderr)
            if empty_case == "kb-c14-disable-agent-access":
                self.assertEqual(result.returncode, 1)
                self.assertIn("differences.", result.stderr)
                self.assertNotIn("expected JSON response", result.stderr)
            else:
                self.assertEqual(result.returncode, 1)
                self.assertIn("expected JSON; actual non-JSON", result.stderr)

    def test_unselected_knowledge_base_scenario_and_expected_corruption_fail_preflight(self):
        for filename in ("scenarios.jsonl", "go.expected.jsonl"):
            with self.subTest(filename=filename), copied_corpus() as corpus:
                path = corpus / "knowledge-bases" / filename
                rows = lines(path)
                rows.pop()
                path.write_text(
                    "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in rows),
                    encoding="utf-8",
                )
                with counting_stub(b'{"error":"fixture"}') as (server, address):
                    result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                                    "-BaseUri", address, "-Suite", "auth")
                    self.assertEqual(server.requests, 0)
                diagnostic = (
                    "Required scenario case set differs: knowledge-bases."
                    if filename == "scenarios.jsonl"
                    else "Required expected case set differs: knowledge-bases ($.case)"
                )
                self.rejected(result, diagnostic)

    def test_ai_case_groups_are_locked_and_count_both_prefixes(self):
        lock = json.loads((PORTING / "reference-lock.json").read_text(encoding="utf-8"))
        groups = lock["aiCases"]
        self.assertEqual(set(groups), {"ai-configs", "ai-prompts", "ai-chat"})
        self.assertTrue(all(groups.values()))
        summary = self_comparison_summary(set(groups))
        cases = sum(len(names) for names in groups.values())
        routes = set()
        for group in groups:
            for scenario in lines(PORTING / "corpus" / group / "scenarios.jsonl"):
                path = normalize_route_path(scenario["path"])
                routes.add((scenario["method"], path))
        self.assertEqual(
            summary,
            f"{2 * cases} scenarios, {2 * len(routes)} method/path combinations, zero differences.")

    def test_ai_model_fixture_covers_inactive_config_filtering(self):
        config_scenarios = lines(PORTING / "corpus" / "ai-configs" / "scenarios.jsonl")
        deactivate = next(
            (row for row in config_scenarios
             if row["case"] == "ai-config-deactivate-inactive"),
            None)
        self.assertIsNotNone(deactivate)
        self.assertIs(deactivate["body"].get("is_active"), False)

        config_expected = lines(PORTING / "corpus" / "ai-configs" / "go.expected.jsonl")
        inactive_read = next(
            row for row in config_expected if row["case"] == "/ai-config-read-inactive")
        self.assertIs(inactive_read["body"]["is_active"], False)

        chat_expected = lines(PORTING / "corpus" / "ai-chat" / "go.expected.jsonl")
        for group, case in (
            (config_expected, "/ai-config-public-text"),
            (chat_expected, "/ai-chat-models-default-text"),
        ):
            model_list = next(row for row in group if row["case"] == case)["body"]["models"]
            self.assertNotIn("@config:inactive-text", [model["id"] for model in model_list])

    def test_malformed_or_missing_ai_case_sets_fail_before_any_request(self):
        suite = "auth,users,profile,health,conversations,messages,ai-configs,ai-prompts,ai-chat"
        for case_set in ("missing", "malformed"):
            with self.subTest(case_set=case_set), copied_corpus() as corpus:
                path = corpus / "ai-configs" / "scenarios.jsonl"
                rows = lines(path)
                if case_set == "missing":
                    rows.pop()
                else:
                    rows[0]["case"] = "not-in-the-reference-lock"
                path.write_text(
                    "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in rows),
                    encoding="utf-8")
                with counting_stub(b'{"error":"fixture"}') as (server, address):
                    result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                                    "-BaseUri", address, "-Suite", suite)
                    self.assertEqual(server.requests, 0)
                self.rejected(result, "Required scenario case set differs: ai-configs.")

    def test_api_key_values_are_rejected_from_expected_output_before_any_request(self):
        with copied_corpus() as corpus:
            path = corpus / "ai-configs" / "go.expected.jsonl"
            rows = (lines(path) if path.is_file() else [{
                "case": "/ai-config-create-public-text",
                "method": "POST",
                "path": "/agent/ai-config/1",
                "status": 200,
                "content_type": "application/json",
                "body": {},
            }])
            rows[0]["body"]["api_key"] = "synthetic-fixture-key-never-used"
            path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in rows),
                encoding="utf-8")
            with counting_stub(b'{"error":"fixture"}') as (server, address):
                result = invoke(
                    "-Mode", "Verify", "-CorpusPath", corpus, "-BaseUri", address,
                    "-Suite", "auth,users,profile,health,conversations,messages,ai-configs,ai-prompts,ai-chat")
                self.assertEqual(server.requests, 0)
        self.rejected(result, "API-key value in expected output")

    def test_unapproved_ai_route_fails_before_any_request(self):
        with copied_corpus() as corpus:
            path = corpus / "ai-configs" / "scenarios.jsonl"
            rows = lines(path)
            rows[0]["path"] = "/agent/not-an-ai-route"
            path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in rows),
                encoding="utf-8")
            with counting_stub(b'{"error":"fixture"}') as (server, address):
                result = invoke(
                    "-Mode", "Verify", "-CorpusPath", corpus, "-BaseUri", address,
                    "-Suite", "auth,users,profile,health,conversations,messages,ai-configs,ai-prompts,ai-chat")
                self.assertEqual(server.requests, 0)
        self.rejected(result, "Scenario uses a path outside the approved route manifest.")

    def test_conversation_resume_supplies_visitor_and_marks_updated_conversation(self):
        scenarios = lines(PORTING / "corpus" / "conversations" / "scenarios.jsonl")
        init = next(row for row in scenarios if row["case"] == "conversation-init")
        resume = next(row for row in scenarios if row["case"] == "conversation-resume")
        self.assertGreater(init["body"]["visitor_id"], 0)
        self.assertEqual(resume["body"]["visitor_id"], init["body"]["visitor_id"])
        self.assertEqual(resume["bindConversation"], init["bindConversation"])
        self.assertEqual(resume["touchConversation"], init["bindConversation"])

    def test_typed_chat_aliases_query_parameters_tokens_and_timestamps(self):
        token_by_prefix = {}

        def timestamp():
            now = datetime.now(timezone(timedelta(hours=8)))
            value = now.replace(microsecond=100_000)
            if value > now:
                value -= timedelta(seconds=1)
            return value.strftime("%Y-%m-%dT%H:%M:%S") + ".1+08:00"

        with copied_corpus() as corpus:
            scenario_path = corpus / "health" / "scenarios.jsonl"
            scenarios = lines(scenario_path)
            scenarios[0].update(
                bind="admin",
                bindConversation="visitor",
                bindAccessToken="visitor",
                idKind="conversation",
            )
            scenarios[1].update(
                status=200,
                idKind="conversation",
                headers={"X-Conversation-Token": "@access:visitor"},
                queryParameters={"probe": "a b&c", "conversation_id": "@conversation:visitor"},
            )
            scenario_path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in scenarios),
                encoding="utf-8",
            )

            expected_path = corpus / "health" / "go.expected.jsonl"
            expected = lines(expected_path)
            expected_body = {
                "id": "@conversation:visitor",
                "user_id": "@id:admin",
                "conversation_id": "@conversation:visitor",
                "status": "open",
                "created_at": "@created",
                "updated_at": "@created",
            }
            expected[0].update(status=200, body={**expected_body, "access_token": "@verified-access-token"})
            expected[1].update(status=200, body=expected_body.copy())
            expected[3].update(status=200, body={**expected_body, "access_token": "@verified-access-token"})
            expected[4].update(status=200, body=expected_body.copy())
            expected_path.write_text(
                "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in expected),
                encoding="utf-8",
            )

            def respond(number, _path, _headers, server):
                prefix_index, case_index = divmod(number - 1, 3)
                if case_index == 0:
                    token = secrets.token_hex(32)
                    token_by_prefix[prefix_index] = token
                    created = timestamp()
                    server.details[prefix_index] = {
                        "id": 1,
                        "user_id": 1,
                        "conversation_id": 1,
                        "status": "open",
                        "created_at": created,
                        "updated_at": created,
                        "access_token": token,
                    }
                    return 200, server.details[prefix_index]
                if case_index == 1:
                    body = dict(server.details[prefix_index])
                    body.pop("access_token")
                    for field in ("created_at", "updated_at"):
                        body[field] = body[field].split(".")[0] + "+08:00"
                    return 200, body
                return expected[prefix_index * 3 + case_index]["status"], expected[
                    prefix_index * 3 + case_index
                ]["body"]

            with recording_stub(respond) as (server, address):
                server.details = {}
                result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                                "-BaseUri", address, "-Suite", "health")
            self.assertEqual(server.requests, 6)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("6 scenarios, 4 method/path combinations, zero differences.", result.stdout)
            query = parse_qs(urlsplit(server.paths[1]).query)
            self.assertEqual(query, {"probe": ["a b&c"], "conversation_id": ["1"]})
            self.assertEqual(server.headers_seen[1]["X-Conversation-Token"], token_by_prefix[0])
            for token in token_by_prefix.values():
                self.assertNotIn(token, result.stdout + result.stderr)
                for path in corpus.rglob("*"):
                    if path.is_file():
                        self.assertNotIn(token, path.read_text(encoding="utf-8"))

    def test_selected_suite_still_rejects_unselected_scenario_corruption(self):
        with copied_corpus() as corpus, counting_stub(b'{"error":"fixture"}') as (server, address):
            path = corpus / "health" / "scenarios.jsonl"
            rows = path.read_text(encoding="utf-8").splitlines()
            path.write_text("\n".join(rows[1:]) + "\n", encoding="utf-8")
            result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                            "-BaseUri", address, "-Suite", "auth")
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Required scenario case set differs: health")

    def test_selected_suite_still_rejects_unselected_expected_corruption(self):
        with copied_corpus() as corpus, counting_stub(b'{"error":"fixture"}') as (server, address):
            path = corpus / "health" / "go.expected.jsonl"
            rows = path.read_text(encoding="utf-8").splitlines()
            path.write_text("\n".join(rows[1:]) + "\n", encoding="utf-8")
            result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                            "-BaseUri", address, "-Suite", "auth")
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Required expected case set differs: health")

    def test_cannot_remove_case_from_scenarios_and_both_expectations(self):
        with copied_corpus() as corpus, stub(b'{"error":"fixture"}') as (server, address):
            for name in ("scenarios.jsonl", "go.expected.jsonl"):
                path = corpus / "auth" / name
                rows = path.read_text(encoding="utf-8").splitlines()
                path.write_text("\n".join(row for row in rows if "login-unknown-user" not in row) + "\n",
                                encoding="utf-8")
            result = invoke("-Mode", "Verify", "-CorpusPath", corpus, "-BaseUri", address)
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Required scenario case set")

    def test_expected_nested_duplicate_rejected_before_request(self):
        with copied_corpus() as corpus, stub(b'{"error":"fixture"}') as (server, address):
            path = corpus / "auth" / "go.expected.jsonl"
            original = path.read_text(encoding="utf-8")
            value = json.dumps(lines(path)[0]["body"]["error"], ensure_ascii=False)
            original = original.replace('"body":{"error":', f'"body":{{"err\\u006fr":{value},"error":', 1)
            path.write_text(original, encoding="utf-8")
            result = invoke("-Mode", "Verify", "-CorpusPath", corpus, "-BaseUri", address)
            self.assertEqual(server.requests, 0)
        self.rejected(result, "Duplicate JSON object key")

    def test_wire_duplicate_rejected_even_with_matching_value(self):
        value = json.dumps(lines(PORTING / "corpus" / "auth" / "go.expected.jsonl")[0]["body"]["error"])
        response = ('{"err\\u006fr":' + value + ',"error":' + value + '}').encode()
        with stub(response) as (server, address):
            result = invoke("-Mode", "Verify", "-BaseUri", address)
            self.assertEqual(server.requests, 1)
        self.rejected(result, "Duplicate JSON object key")

    def test_decoded_secret_in_nested_value_or_key_is_rejected_without_disclosure(self):
        secret = secrets.token_hex(15) + '"\\'
        escaped = "".join(f"\\u{ord(char):04x}" for char in secret)
        for response in (f'{{"error":{{"details":["{escaped}"]}}}}',
                         f'{{"error":{{"{escaped}":null}}}}'):
            with self.subTest(location=response.index(escaped)), stub(response.encode()) as (server, address):
                result = invoke("-Mode", "Verify", "-BaseUri", address, encryption_key=secret)
                self.assertEqual(server.requests, 1)
                output = result.stdout + result.stderr
                self.assertTrue(all(value not in output for value in (secret, escaped, secret[:30])),
                                "Diagnostic exposed synthetic secret material")
                self.rejected(result, "Runtime secret in response")

    def test_both_resets_immediately_prove_new_and_reject_prior_password(self):
        rows = lines(PORTING / "corpus" / "users" / "scenarios.jsonl")
        previous = "@agentPassword"
        for name in ("password-admin-reset-without-old", "password-admin-reset-ignores-old"):
            index = next(i for i, row in enumerate(rows) if row["case"] == name)
            replacement = rows[index]["body"]["new_password"]
            self.assertNotEqual(replacement, previous)
            new_login, old_login = rows[index + 1:index + 3]
            self.assertEqual((new_login["path"], new_login["status"], new_login["body"]["password"]),
                             ("/login", 200, replacement))
            self.assertEqual((old_login["path"], old_login["status"], old_login["body"]["password"]),
                             ("/login", 401, previous))
            previous = replacement
        final = next(row for row in rows if row["case"] == "login-old-password")
        self.assertEqual(final["body"]["password"], previous)


@unittest.skipUnless(os.environ.get("AICS_CHAT_DIFFERENTIAL") == "1",
                     "requires Docker and the built differential host")
class ChatDifferentialHostTests(unittest.TestCase):
    host = (ROOT / "backend-dotnet" / "tests" / "AiCs.Api.DifferentialTestHost"
            / "bin" / "Release" / "net10.0" / "AiCs.Api.DifferentialTestHost.dll")

    def test_chat_self_compare(self):
        self.assertTrue(self.host.is_file(), "Build the differential host before this test.")
        result = subprocess.run(["dotnet", str(self.host), "--chat"], cwd=ROOT,
                                capture_output=True, encoding="utf-8", errors="replace", timeout=300)
        self.assertFalse(re.search(r"[a-fA-F0-9]{64}|Password=|Visitor opened the page",
                                   result.stdout + result.stderr), "Host leaked fixture data")
        self.assertEqual(result.returncode, 0, result.stderr)
        suites = {"auth", "users", "profile", "conversations", "messages"}
        self.assertIn(self_comparison_summary(suites), result.stdout)

    def test_failed_chat_run_redacts_child_output(self):
        with tempfile.TemporaryDirectory() as directory:
            runner = Path(directory) / "porting" / RUNNER.name
            runner.parent.mkdir()
            token = secrets.token_hex(32)
            runner.write_text(
                "Write-Output $env:ADMIN_PASSWORD\n"
                "Write-Output $env:ENCRYPTION_KEY\n"
                "Write-Output 'Host=fixture;Password=secret; visitor-marker message-marker'\n"
                f"[Console]::Error.WriteLine('{token}')\n"
                "exit 1\n", encoding="utf-8")
            result = subprocess.run(["dotnet", str(self.host), "--chat"], cwd=directory,
                                    capture_output=True, encoding="utf-8", errors="replace", timeout=300)
            output = result.stdout + result.stderr
            self.assertFalse(any(value in output for value in
                                 (token, "Host=fixture", "visitor-marker", "message-marker"))
                             or re.search(r"[a-fA-F0-9]{36,}", output),
                             "Failure diagnostics leaked fixture credentials")
            self.assertNotEqual(0, result.returncode)
            self.assertIn("replay failed", result.stderr)


@unittest.skipUnless(os.environ.get("AICS_KB_DIFFERENTIAL") == "1",
                     "requires Docker and the built differential host")
class KnowledgeBaseDifferentialHostTests(unittest.TestCase):
    def test_only_registered_c14_differences_are_reported(self):
        host = ChatDifferentialHostTests.host
        self.assertTrue(host.is_file(), "Build the differential host before this test.")
        result = subprocess.run(["dotnet", str(host), "--knowledge-bases"], cwd=ROOT,
                                capture_output=True, encoding="utf-8", errors="replace", timeout=300)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertNotIn("zero differences", result.stdout + result.stderr)
        issues = result.stderr.splitlines()
        self.assertTrue(issues)
        self.assertEqual(issues[-1], f"{len(issues) - 1} differences.", result.stderr)
        expected = {
            f"{prefix}/kb-c14-{case}": status
            for prefix in ("", "/api")
            for case, status in (
                ("disable-agent-access", "expected=200 actual=404"),
                ("agent-access-after-disable", "expected=403 actual=200"),
                ("restore-agent-access", "expected=200 actual=404"),
            )
        }
        self.assertEqual({line.partition(" ")[0] for line in issues[:-1]}, set(expected))
        statuses = {(line.partition(" ")[0], line.partition(" $.status ")[2])
                    for line in issues[:-1] if " $.status " in line}
        self.assertEqual(statuses, set(expected.items()))


@unittest.skipUnless(os.environ.get("AICS_HEALTH_HOST_INTEGRATION") == "1",
                 "requires the built loopback health host")
class DifferentialHealthHostTests(unittest.TestCase):
    def test_health_suite_matches_the_pinned_corpus(self):
        host_dll = (ROOT / "backend-dotnet" / "tests" / "AiCs.Api.DifferentialTestHost"
                    / "bin" / "Release" / "net10.0"
                    / "AiCs.Api.DifferentialTestHost.dll")
        self.assertTrue(host_dll.is_file(), "Build the differential host before this test.")
        process = subprocess.Popen(
            ["dotnet", str(host_dll)], cwd=ROOT,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
            encoding="utf-8", errors="replace")
        output = []

        def collect_output():
            output.extend(process.stdout)

        reader = threading.Thread(target=collect_output, daemon=True)
        reader.start()
        try:
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline:
                if process.poll() is not None:
                    reader.join(timeout=1)
                    self.fail("".join(output))
                try:
                    with socket.create_connection(("127.0.0.1", 18082), timeout=0.25):
                        break
                except OSError:
                    time.sleep(0.1)
            else:
                self.fail("The loopback health host did not start on port 18082.")
            self.assertIsNone(process.poll(), "The differential host exited during startup.")
            result = invoke(
                "-Mode", "Verify", "-BaseUri", "http://127.0.0.1:18082",
                "-Suite", "health", timeout=60)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn(
                "6 scenarios, 4 method/path combinations, zero differences.",
                result.stdout)
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=5)
            reader.join(timeout=5)
            process.stdout.close()


@unittest.skipUnless(os.environ.get("AICS_IDENTITY_INTEGRATION") == "1", "requires local disposable Docker fixture")
class GoFixtureTests(unittest.TestCase):
    def test_self_compare(self):
        result = invoke("-Mode", "Verify", timeout=360)
        self.assertEqual(result.returncode, 0)
        self.assertIn(self_comparison_summary(), result.stdout)

    def test_original_four_expected_corpus_mutations(self):
        mutations = (
            ("auth", 0, lambda row: row.update(status=418), "$.status expected=418 actual=400"),
            ("auth", 0, lambda row: row["body"].pop("error"), "$.body.error expected=<missing>"),
            ("health", 2, lambda row: row["body"].update(total_queries="0"), "$.body.total_queries expected=string"),
            ("auth", 0, None, "Required expected case set differs: auth ($.case)"),
        )
        for group, index, mutation, diagnostic in mutations:
            with self.subTest(diagnostic=diagnostic), copied_corpus() as corpus:
                target = corpus / group / "go.expected.jsonl"
                rows = lines(target)
                if mutation is None:
                    del rows[index]
                else:
                    mutation(rows[index])
                with target.open("w", encoding="utf-8") as file:
                    for row in rows:
                        file.write(json.dumps(row, ensure_ascii=False) + "\n")
                result = invoke("-Mode", "Verify", "-CorpusPath", corpus, timeout=360)
                self.assertEqual(result.returncode, 1)
                self.assertIn(diagnostic, result.stderr)


if __name__ == "__main__":
    unittest.main()
