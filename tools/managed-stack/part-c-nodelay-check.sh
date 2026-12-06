#!/usr/bin/env bash
# Sub-plan 11 Part C item 1: confirm the per-role TCP_NODELAY knob reaches the sockets. Runs the probe under
# `strace -f -e trace=setsockopt` for three variants and counts TCP_NODELAY writes of 1 and 0.
#   part-c-nodelay-check.sh PROBE
export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="$HOME/.dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1
P="${1:?usage: part-c-nodelay-check.sh PROBE}"
for v in "" "TWP_RPS_CLIENT_NODELAY=0" "TWP_RPS_ORIGIN_NODELAY=0"; do
  rm -f /tmp/nd.strace
  # shellcheck disable=SC2086
  env $v strace -f -qq -e trace=setsockopt -o /tmp/nd.strace "$P" --ramp --mode reverse-http1-tls \
    --concurrency 4 --warmup-sec 1 --duration-sec 2 --repeats 1 --no-stop-on-slo-fail \
    --results-dir /tmp/nd-csv --managed-stack > /tmp/nd.log 2>&1
  echo "variant=[$v] nodelay_1=$(grep -c 'TCP_NODELAY, \[1\]' /tmp/nd.strace) nodelay_0=$(grep -c 'TCP_NODELAY, \[0\]' /tmp/nd.strace)"
done
