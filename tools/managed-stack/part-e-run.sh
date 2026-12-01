#!/usr/bin/env bash
# Sub-plan 11 Part E: run one command in the linuxmini scratch tree with the usual dotnet environment.
#   part-e-run.sh [-e KEY=VALUE]... -- command...
set -uo pipefail
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH" DOTNET_ROOT="$HOME/.dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
while [ "${1:-}" = "-e" ]; do export "$2"; shift 2; done
[ "${1:-}" = "--" ] && shift
cd "${PART_E_TREE:-$HOME/p11-E/twp}" || exit 2
exec "$@"
