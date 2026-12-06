#!/usr/bin/env bash
# Retry read-only GitHub REST requests on transient service/network failures.
# Do not use these helpers for POST/PATCH/PUT/DELETE operations.
_gh_api_get_is_transient() {
  local error="$1"
  [[ "$error" =~ HTTP[[:space:]]+(408|425|429|5[0-9][0-9]) ]] ||
    [[ "$error" =~ [Aa][Pp][Ii][[:space:]]rate[[:space:]]limit[[:space:]]exceeded ]] ||
    [[ "$error" =~ secondary[[:space:]]rate[[:space:]]limit ]] ||
    [[ "$error" =~ (timed[[:space:]]out|timeout|connection[[:space:]]reset|connection[[:space:]]refused|TLS[[:space:]]handshake|unexpected[[:space:]]EOF|server[[:space:]]misbehaving|temporarily[[:space:]]unavailable|temporary[[:space:]]failure) ]]
}

_gh_api_get_retry_max_attempts() {
  local value
  if [[ -v GH_API_RETRY_MAX_ATTEMPTS ]]; then value="$GH_API_RETRY_MAX_ATTEMPTS"; else value=6; fi
  if [[ ! "$value" =~ ^[1-9][0-9]*$ ]]; then value=6; fi
  printf '%s' "$value"
}

_gh_api_get_retry_base_delay() {
  local value
  if [[ -v GH_API_RETRY_BASE_DELAY ]]; then value="$GH_API_RETRY_BASE_DELAY"; else value=2; fi
  if [[ ! "$value" =~ ^[0-9]+$ ]]; then value=2; fi
  printf '%s' "$value"
}

gh_api_get_retry() {
  local max_attempts delay attempt output error_file error rc
  max_attempts="$(_gh_api_get_retry_max_attempts)"
  delay="$(_gh_api_get_retry_base_delay)"
  error_file="$(mktemp)" || return 1

  for ((attempt = 1; attempt <= max_attempts; attempt++)); do
    if output="$(gh api "$@" 2>"$error_file")"; then
      if [[ -s "$error_file" ]]; then cat "$error_file" >&2; fi
      rm -f "$error_file"
      printf '%s' "$output"
      return 0
    else
      rc=$?
      error="$(cat "$error_file" 2>/dev/null || true)"
    fi

    if _gh_api_get_is_transient "$error"; then
      if (( attempt < max_attempts )); then
        printf 'GitHub API GET transient failure (attempt %s/%s); retrying after %ss.\n' "$attempt" "$max_attempts" "$delay" >&2
        sleep "$delay"
        if (( delay < 30 )); then
          delay=$((delay * 2))
          if (( delay > 30 )); then delay=30; fi
        fi
        continue
      fi
      printf 'GitHub API GET still unavailable after %s attempts; refusing to bypass the release gate.\n' "$max_attempts" >&2
      rm -f "$error_file"
      return 75
    fi

    if [[ "$error" =~ HTTP[[:space:]]+404 ]]; then
      rm -f "$error_file"
      return 44
    fi
    if [[ -n "$error" ]]; then printf '%s\n' "$error" >&2; fi
    rm -f "$error_file"
    return "$rc"
  done

  rm -f "$error_file"
  return 75
}

gh_api_get_retry_to_file() {
  local output_path="$1"
  shift
  local max_attempts delay attempt error_file error rc
  max_attempts="$(_gh_api_get_retry_max_attempts)"
  delay="$(_gh_api_get_retry_base_delay)"
  error_file="$(mktemp)" || return 1

  for ((attempt = 1; attempt <= max_attempts; attempt++)); do
    rm -f "$output_path"
    if gh api "$@" >"$output_path" 2>"$error_file"; then
      if [[ -s "$error_file" ]]; then cat "$error_file" >&2; fi
      rm -f "$error_file"
      return 0
    else
      rc=$?
      error="$(cat "$error_file" 2>/dev/null || true)"
    fi

    if _gh_api_get_is_transient "$error"; then
      if (( attempt < max_attempts )); then
        printf 'GitHub API artifact download transient failure (attempt %s/%s); retrying after %ss.\n' "$attempt" "$max_attempts" "$delay" >&2
        sleep "$delay"
        if (( delay < 30 )); then
          delay=$((delay * 2))
          if (( delay > 30 )); then delay=30; fi
        fi
        continue
      fi
      printf 'GitHub API artifact download still unavailable after %s attempts; failing closed.\n' "$max_attempts" >&2
      rm -f "$output_path" "$error_file"
      return 75
    fi

    if [[ "$error" =~ HTTP[[:space:]]+404 ]]; then
      rm -f "$output_path" "$error_file"
      return 44
    fi
    if [[ -n "$error" ]]; then printf '%s\n' "$error" >&2; fi
    rm -f "$output_path" "$error_file"
    return "$rc"
  done

  rm -f "$output_path" "$error_file"
  return 75
}
