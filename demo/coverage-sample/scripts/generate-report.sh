#!/usr/bin/env bash
set -Eeuo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
demo_dir="$(cd -- "${script_dir}/.." && pwd)"
cd "${demo_dir}"

service_name="${COMPOSE_SERVICE:-api}"

if ! docker compose exec -T "${service_name}" true >/dev/null 2>&1; then
    echo "Service '${service_name}' is not running. Start it first with: docker compose up -d" >&2
    exit 1
fi

container_env() {
    docker compose exec -T "${service_name}" printenv "$1" 2>/dev/null | tr -d '\r' || true
}

coverage_enabled="$(container_env DOTNET_COVERAGE_ENABLED)"
case "${coverage_enabled}" in
    1|true|TRUE|yes|YES)
        ;;
    *)
        echo "Runtime coverage is disabled in service '${service_name}'." >&2
        exit 1
        ;;
esac

session_id="$(container_env SERVICEUK)"
session_id="${session_id:-coverage-sample}"

coverage_dir="$(container_env DOTNET_COVERAGE_DIR)"
coverage_dir="${coverage_dir:-/coverage}"

snapshot_file="${coverage_dir}/coverage.snapshot.cobertura.xml"
report_dir="${coverage_dir}/report"

docker compose exec -T "${service_name}" \
    dotnet-coverage snapshot \
    --output "${snapshot_file}" \
    "${session_id}"

echo "Cobertura snapshot generated at: ${demo_dir}/coverage/coverage.snapshot.cobertura.xml"
echo "Configure COVERAGE_UPLOAD_URL and call the sidecar endpoint to upload it to Coverage.Dispatcher."
