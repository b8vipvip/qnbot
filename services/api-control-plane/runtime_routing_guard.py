from __future__ import annotations

from contextvars import ContextVar
import json
import os
import time
from typing import Any, Dict, List, Sequence, Tuple


RUNTIME_TOTAL_BUDGET_SECONDS = max(15, min(120, int(os.getenv("RUNTIME_TOTAL_BUDGET_SECONDS", "45"))))
RUNTIME_ATTEMPT_TIMEOUT_SECONDS = max(5, min(20, int(os.getenv("RUNTIME_ATTEMPT_TIMEOUT_SECONDS", "6"))))
RUNTIME_MAX_URLS_PER_ROUTE = max(1, min(3, int(os.getenv("RUNTIME_MAX_URLS_PER_ROUTE", "1"))))

# Heavy structured jobs such as knowledge-base optimization legitimately need much longer than
# realtime buyer chat. Keep these budgets separate so a 6-second realtime failover threshold does
# not abort healthy 20-60 second model generations and then fan out duplicate paid requests.
BACKGROUND_MIN_MAX_TOKENS = max(1000, min(16000, int(os.getenv("BACKGROUND_MIN_MAX_TOKENS", "4000"))))
BACKGROUND_TOTAL_BUDGET_SECONDS = max(60, min(300, int(os.getenv("BACKGROUND_TOTAL_BUDGET_SECONDS", "240"))))
BACKGROUND_ATTEMPT_TIMEOUT_SECONDS = max(20, min(150, int(os.getenv("BACKGROUND_ATTEMPT_TIMEOUT_SECONDS", "90"))))

REQUEST_ALLOWED_PROTOCOLS_HEADER = "X-QN-Allowed-Protocols"
_VALID_PROTOCOLS = frozenset({"chat", "responses", "legacy"})
_REQUEST_ALLOWED_PROTOCOLS: ContextVar[frozenset[str] | None] = ContextVar(
    "qn_request_allowed_protocols",
    default=None,
)


def _parse_request_protocol_scope(raw_value: Any) -> frozenset[str] | None:
    """Parse the internal request routing scope.

    Missing/blank means the caller did not request a scope and keeps existing routing behavior.
    A non-blank but invalid value intentionally becomes an empty set so malformed internal intent
    fails closed instead of silently broadening a buyer request to Responses/legacy.
    """

    raw = str(raw_value or "").strip()
    if not raw:
        return None
    return frozenset(
        protocol
        for protocol in (part.strip().lower() for part in raw.split(","))
        if protocol in _VALID_PROTOCOLS
    )


def install(control_plane: Any) -> None:
    """Replace app.dispatch_chat with the bounded failover dispatcher and request scope bridge.

    FastAPI route functions resolve the module global ``dispatch_chat`` at request time,
    so installing here keeps the main app file stable while fixing runtime routing. An internal
    request header can narrow the canonical dispatcher for a specific caller without changing
    default/background routing behavior.
    """

    app = getattr(control_plane, "app", None)
    state = getattr(app, "state", None)
    if app is not None and state is not None and not getattr(state, "_qn_runtime_protocol_scope_installed", False):
        @app.middleware("http")
        async def runtime_protocol_scope_middleware(request: Any, call_next: Any) -> Any:
            scope = _parse_request_protocol_scope(request.headers.get(REQUEST_ALLOWED_PROTOCOLS_HEADER))
            token = _REQUEST_ALLOWED_PROTOCOLS.set(scope)
            try:
                return await call_next(request)
            finally:
                _REQUEST_ALLOWED_PROTOCOLS.reset(token)

        setattr(state, "_qn_runtime_protocol_scope_installed", True)

    def guarded_dispatch_chat(
        client_name: str,
        requested_model: str,
        messages: Sequence[Dict[str, Any]],
        max_tokens: int,
        temperature: float,
        timeout: int,
        client_id: int = 0,
        shop_key: str = "",
        endpoint: str = "/v1/chat/completions",
    ) -> Dict[str, Any]:
        # A logical client call may attempt multiple providers. Save exactly one
        # request/response record after the canonical bounded router finishes.
        started = time.monotonic()
        outcome = None
        error = ""
        try:
            outcome = dispatch_chat(
                control_plane,
                client_name,
                requested_model,
                messages,
                max_tokens,
                temperature,
                timeout,
                allowed_protocols=_REQUEST_ALLOWED_PROTOCOLS.get(),
            )
            return outcome
        except Exception as exc:
            error = type(exc).__name__ + ": " + str(exc)
            raise
        finally:
            if client_id:
                try:
                    import ai_request_records
                    ai_request_records.record(
                        client_id=client_id, client_name=client_name, shop_key=shop_key,
                        endpoint=endpoint, requested_model=requested_model,
                        messages=messages, dispatched=outcome or {"success": False, "attempts": []},
                        duration_ms=int((time.monotonic() - started) * 1000),
                        internal_error=error,
                    )
                except Exception:
                    # Audit storage must never change the production AI response.
                    pass

    control_plane.dispatch_chat = guarded_dispatch_chat


def _payload(control_plane: Any, protocol: str, model: str, messages: Sequence[Dict[str, Any]], max_tokens: int, temperature: float) -> Dict[str, Any]:
    if protocol == "responses":
        payload: Dict[str, Any] = {
            "model": model,
            "input": control_plane.convert_chat_to_responses_input(messages),
            "max_output_tokens": max_tokens,
        }
        if temperature is not None:
            payload["temperature"] = temperature
        return payload
    if protocol == "legacy":
        return {
            "model": model,
            "prompt": control_plane.flatten_prompt(messages),
            "max_tokens": max_tokens,
            "temperature": temperature,
        }
    return {
        "model": model,
        "messages": list(messages),
        "max_tokens": max_tokens,
        "temperature": temperature,
        "stream": False,
    }


def _extract_answer(control_plane: Any, protocol: str, data: Any) -> str:
    if protocol == "responses":
        return control_plane.extract_responses_text(data)
    if protocol == "legacy":
        try:
            return str(data["choices"][0]["text"]).strip()
        except Exception:
            return ""
    return control_plane.extract_chat_text(data)


def fast_upstream_call(
    control_plane: Any,
    provider: Dict[str, Any],
    model: str,
    protocol: str,
    messages: Sequence[Dict[str, Any]],
    max_tokens: int,
    temperature: float,
    timeout: int,
) -> Dict[str, Any]:
    payload = _payload(control_plane, protocol, model, messages, max_tokens, temperature)
    vision = control_plane.messages_have_image(messages)
    urls = control_plane.upstream_url_candidates(provider, model, protocol, vision)[:RUNTIME_MAX_URLS_PER_ROUTE]
    attempts: List[Dict[str, Any]] = []
    final: Dict[str, Any] | None = None

    for url in urls:
        result = control_plane.do_request("POST", url, provider["api_key"], payload, timeout=timeout)
        attempt: Dict[str, Any] = {
            "provider_id": provider["id"],
            "provider_name": provider["name"],
            "model": model,
            "protocol": protocol,
            "url": url,
            "latency_ms": int(result["elapsed"] * 1000),
            "success": False,
        }
        if not result["network_success"]:
            attempt["error"] = result["error"]
            attempts.append(dict(attempt))
            final = attempt
            continue

        response = result["response"]
        attempt["status_code"] = response.status_code
        if not (200 <= response.status_code < 300):
            attempt["error"] = control_plane.response_error(response)
            # Invalid credentials cannot be repaired by trying another model or protocol
            # against the same provider. Stop this provider's route fan-out immediately;
            # the dispatcher may still try a different configured provider.
            if response.status_code in (401, 403):
                attempt["terminal_provider_failure"] = True
                attempt["terminal_provider_failure_reason"] = (
                    "provider_authentication_failed" if response.status_code == 401
                    else "provider_access_forbidden"
                )
            attempts.append(dict(attempt))
            final = attempt
            if response.status_code in (401, 403):
                break
            continue

        data = control_plane.safe_json(response)
        if data is None:
            attempt["error"] = "HTTP成功但返回内容不是JSON"
            attempt["response_preview"] = control_plane.body_preview(response)
            attempts.append(dict(attempt))
            final = attempt
            continue

        answer = _extract_answer(control_plane, protocol, data)
        if not answer:
            attempt["error"] = "未解析到模型回复文本"
            attempt["response_preview"] = control_plane.safe_text(
                json.dumps(data, ensure_ascii=False, default=str),
                500,
            )
            attempts.append(dict(attempt))
            final = attempt
            continue

        attempt["success"] = True
        attempt["answer"] = answer
        attempt["raw"] = data
        attempt["url_attempts"] = attempts + [
            {k: v for k, v in attempt.items() if k not in {"raw", "answer", "url_attempts"}}
        ]
        return attempt

    if final is None:
        final = {
            "provider_id": provider["id"],
            "provider_name": provider["name"],
            "model": model,
            "protocol": protocol,
            "url": "",
            "latency_ms": 0,
            "success": False,
            "error": "没有可用的请求地址",
        }
    final["url_attempts"] = attempts
    return final


def _build_routes(control_plane: Any, requested_model: str, messages: Sequence[Dict[str, Any]]) -> List[Tuple[Dict[str, Any], str, str]]:
    vision = control_plane.messages_have_image(messages)
    providers = control_plane.list_providers(include_secret=True, enabled_only=True)
    prepared: List[Tuple[Dict[str, Any], List[str], Dict[str, List[str]]]] = []

    for provider in providers:
        models = control_plane.model_candidates(provider, requested_model, vision)
        protocols_by_model = {
            model: control_plane.protocol_candidates(provider, model, vision)
            for model in models
        }
        prepared.append((provider, models, protocols_by_model))

    max_model_count = max([len(models) for _, models, _ in prepared] or [0])
    max_protocol_count = max(
        [len(protocols) for _, _, mapping in prepared for protocols in mapping.values()] or [0]
    )
    routes: List[Tuple[Dict[str, Any], str, str]] = []

    # Interleave providers, models and protocols. This ensures another relay/provider and every
    # backup model receive a preferred-protocol chance before a single broken relay/model can
    # consume the request budget on secondary protocols.
    for protocol_index in range(max_protocol_count):
        for model_index in range(max_model_count):
            for provider, models, protocols_by_model in prepared:
                if model_index >= len(models):
                    continue
                model = models[model_index]
                protocols = protocols_by_model.get(model, [])
                if protocol_index < len(protocols):
                    routes.append((provider, model, protocols[protocol_index]))
    return routes


def _routing_policy(max_tokens: int) -> Tuple[str, int, int]:
    if int(max_tokens or 0) >= BACKGROUND_MIN_MAX_TOKENS:
        return "background", BACKGROUND_TOTAL_BUDGET_SECONDS, BACKGROUND_ATTEMPT_TIMEOUT_SECONDS
    return "realtime", RUNTIME_TOTAL_BUDGET_SECONDS, RUNTIME_ATTEMPT_TIMEOUT_SECONDS


def dispatch_chat(
    control_plane: Any,
    client_name: str,
    requested_model: str,
    messages: Sequence[Dict[str, Any]],
    max_tokens: int,
    temperature: float,
    timeout: int,
    *,
    allowed_protocols: set[str] | frozenset[str] | None = None,
) -> Dict[str, Any]:
    vision = control_plane.messages_have_image(messages)
    attempts: List[Dict[str, Any]] = []
    profile, budget_cap, attempt_cap = _routing_policy(max_tokens)
    routes = _build_routes(control_plane, requested_model, messages)
    if allowed_protocols is not None:
        allowed = {str(protocol).strip().lower() for protocol in allowed_protocols if str(protocol).strip()}
        routes = [route for route in routes if str(route[2]).strip().lower() in allowed]
    if profile == "realtime":
        budget_resolver = globals().get("_realtime_total_budget_resolver")
        if callable(budget_resolver):
            try:
                budget_cap = max(budget_cap, int(budget_resolver(routes, budget_cap)))
            except Exception:
                pass
    requested_budget = max(5, int(timeout or budget_cap))
    total_budget = min(requested_budget, budget_cap)
    deadline = time.monotonic() + total_budget

    blocked_provider_ids = set()
    for provider, model, protocol in routes:
        provider_id = provider.get("id")
        if provider_id in blocked_provider_ids:
            continue
        remaining = deadline - time.monotonic()
        minimum_remaining = 10 if profile == "background" else 5
        if remaining < minimum_remaining:
            break
        attempt_timeout = min(attempt_cap, max(minimum_remaining, int(remaining)))
        attempt = fast_upstream_call(
            control_plane,
            provider,
            model,
            protocol,
            messages,
            max_tokens,
            temperature,
            attempt_timeout,
        )
        attempt["routing_profile"] = profile
        attempts.append({k: v for k, v in attempt.items() if k != "raw"})
        control_plane.log_request(
            client_name,
            "vision" if vision else ("text-background" if profile == "background" else "text"),
            requested_model,
            attempt,
        )
        if attempt.get("success"):
            return {
                "success": True,
                "attempt": attempt,
                "attempts": attempts,
                "vision": vision,
                "routing_profile": profile,
            }
        if attempt.get("terminal_provider_failure") and provider_id is not None:
            blocked_provider_ids.add(provider_id)

    if routes and time.monotonic() >= deadline - 1:
        attempts.append(
            {
                "provider_name": "runtime-router",
                "model": requested_model,
                "protocol": "budget",
                "routing_profile": profile,
                "success": False,
                "latency_ms": total_budget * 1000,
                "error": f"{profile} 路由总预算 {total_budget} 秒已耗尽；未继续等待剩余低优先级候选。",
            }
        )
    return {
        "success": False,
        "attempts": attempts,
        "vision": vision,
        "routing_profile": profile,
    }


def classify_upstream_failure(attempts: Sequence[Dict[str, Any]]) -> Tuple[str, str]:
    """Return a specific public error when every attempted route failed auth."""
    provider_attempts = [
        item for item in attempts
        if isinstance(item, dict) and item.get("provider_id") is not None
    ]
    if provider_attempts and all(item.get("status_code") in (401, 403) for item in provider_attempts):
        return (
            "upstream_auth_failed",
            "AI供应商鉴权失败：请在服务端检查并更新供应商API Key或访问权限。",
        )
    return "upstream_exhausted", "所有供应商、模型和请求协议均调用失败"
