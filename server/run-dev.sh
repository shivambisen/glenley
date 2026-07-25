#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")"
if [[ -f .env ]]; then
  set -a
  source ./.env
  set +a
fi

export CODEX_HOME="${CODEX_HOME:-$HOME/.codex}"
export CODEX_WORKDIR="${CODEX_WORKDIR:-$PWD/.codex-workspace}"
export CARSON_DATA_DIR="${CARSON_DATA_DIR:-$PWD/data}"
mkdir -p "$CODEX_WORKDIR" "$CARSON_DATA_DIR"

command -v codex >/dev/null || { echo "Codex CLI is not installed on this host." >&2; exit 1; }
[[ -f "$CODEX_HOME/auth.json" ]] || { echo "Codex is not logged in. Run: codex login" >&2; exit 1; }

exec dotnet run --project CarsonGateway/CarsonGateway.csproj -c Release --no-launch-profile \
  --urls http://0.0.0.0:8080
