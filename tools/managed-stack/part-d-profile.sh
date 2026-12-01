#!/usr/bin/env bash
# Sub-plan 11 Part D: active-CPU profile of the managed arm with the Part A harness (profile-arm.sh).
#   part-d-profile.sh OUT     writes OUT/profile/twp-managed and OUT/profile.log
# READY_TO_RUN=0 also names the precompiled System.Private.CoreLib frames (diagnosis only, changes the code that runs).
# Analyse with part-d-active-cpu.py and part-d-parents.py.
set -uo pipefail
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH" DOTNET_ROOT="$HOME/.dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0
[ "${READY_TO_RUN:-1}" = 0 ] && export DOTNET_ReadyToRun=0
OUT="${1:?out dir}"
REPO="$HOME/work/twp"
bash "$REPO/tools/RpsLoadProbe/profile-arm.sh" --probe "$REPO/tools/RpsLoadProbe/bin/Release/net10.0/RpsLoadProbe" \
  --mode reverse-http1-tls --concurrency 32 --capture-sec 20 --warmup-sec 5 --out "$OUT/profile/twp-managed" \
  --probe-arg --managed-stack > "$OUT/profile.log" 2>&1
echo "rc=$?" >> "$OUT/profile.log"