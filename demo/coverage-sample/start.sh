#!/usr/bin/env bash
set -Eeuo pipefail

sidecar_pid=""
application_pid=""

stop_children() {
    local status="${1:-0}"

    trap - TERM INT EXIT

    if [[ -n "${application_pid}" ]] && kill -0 "${application_pid}" 2>/dev/null; then
        kill -TERM "${application_pid}" 2>/dev/null || true
    fi
    if [[ -n "${sidecar_pid}" ]] && kill -0 "${sidecar_pid}" 2>/dev/null; then
        kill -TERM "${sidecar_pid}" 2>/dev/null || true
    fi

    [[ -z "${application_pid}" ]] || wait "${application_pid}" 2>/dev/null || true
    [[ -z "${sidecar_pid}" ]] || wait "${sidecar_pid}" 2>/dev/null || true
    exit "${status}"
}

forward_signal() {
    [[ -z "${application_pid}" ]] || kill -TERM "${application_pid}" 2>/dev/null || true
    [[ -z "${sidecar_pid}" ]] || kill -TERM "${sidecar_pid}" 2>/dev/null || true
}

start_sidecar() {
    local port="6200"

    dotnet /opt/coverage-sidecar/Coverage.Sidecar.dll &
    sidecar_pid=$!

    for _ in {1..50}; do
        if ! kill -0 "${sidecar_pid}" 2>/dev/null; then
            echo "Coverage sidecar exited during startup." >&2
            wait "${sidecar_pid}" || true
            exit 70
        fi
        if (echo > "/dev/tcp/127.0.0.1/${port}") 2>/dev/null; then
            return 0
        fi
        sleep 0.1
    done

    echo "Coverage sidecar did not listen on port ${port}." >&2
    stop_children 70
}

run_application() {
    local coverage_enabled="${DOTNET_COVERAGE_ENABLED:-1}"

    if [[ "${coverage_enabled}" =~ ^(1|true|TRUE|yes|YES)$ ]]; then
        local service_uk="${SERVICEUK:?SERVICEUK is required}"
        local coverage_dir="${DOTNET_COVERAGE_DIR:-/coverage}"
        local coverage_format="${DOTNET_COVERAGE_FORMAT:-cobertura}"
        local output="${DOTNET_COVERAGE_OUTPUT:-${coverage_dir}/coverage.cobertura.xml}"
        local coverage_args=()

        mkdir -p "${coverage_dir}"
        if [[ -n "${DOTNET_COVERAGE_INCLUDE_FILES:-}" ]]; then
            coverage_args+=(--include-files "${DOTNET_COVERAGE_INCLUDE_FILES}")
        fi

        dotnet-coverage collect \
            --session-id "${service_uk}" \
            --output "${output}" \
            --output-format "${coverage_format}" \
            "${coverage_args[@]}" \
            -- dotnet CoverageSample.Api.dll &
    else
        dotnet CoverageSample.Api.dll &
    fi

    application_pid=$!
    local completed_pid=""
    local status=0

    if [[ -n "${sidecar_pid}" ]]; then
        if wait -n -p completed_pid "${application_pid}" "${sidecar_pid}"; then
            status=0
        else
            status=$?
        fi
        if [[ "${completed_pid}" == "${sidecar_pid}" && "${status}" -eq 0 ]]; then
            status=1
        fi
    elif wait "${application_pid}"; then
        status=0
    else
        status=$?
    fi

    stop_children "${status}"
}

trap forward_signal TERM INT

if [[ "${COVERAGE_SIDECAR_ENABLED:-1}" =~ ^(1|true|TRUE|yes|YES)$ ]]; then
    start_sidecar
fi

run_application
