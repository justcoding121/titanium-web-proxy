#!/usr/bin/env bash
# Resolve the directory the CLI keeps the Plus bundle in.
#
# Usage (source it):
#   . "$(dirname "$0")/plus-dir.sh"
#   dir="$(plus_dir_for "$cli_dir")"   # empty when Plus is not installed anywhere
#   dir="$(plus_dir_for "$cli_dir" "$HOME")"
#
# Why this exists: on Linux the CLI deliberately keeps Plus OUTSIDE the install directory
# (Titanium.Cli/Config/PlusPaths). The install directory is an AppImage mount or is owned by
# the package manager, so writing there either fails or leaves files dpkg/rpm do not track.
#   - root (a `titanium service`):  /var/lib/titanium/plus
#   - normal user:                  $XDG_DATA_HOME/TitaniumCli/plus
#   - Windows and macOS:            beside the executable
# The beside-the-binary layout is still accepted because it is the pre-8.0.11 location and
# the loader reads it as a fallback.

# Prints the Plus directory, or nothing when Titanium.Plus.dll is in none of them.
plus_dir_for() {
  local cli_dir="${1:?cli dir}"
  local home="${2:-$HOME}"
  local candidate

  if [[ -f "$cli_dir/Titanium.Plus.dll" ]]; then
    printf '%s\n' "$cli_dir"
    return 0
  fi

  for candidate in \
    "${XDG_DATA_HOME:-}/TitaniumCli/plus" \
    "$home/.local/share/TitaniumCli/plus" \
    /var/lib/titanium/plus; do
    [[ -n "$candidate" ]] || continue
    if [[ -f "$candidate/Titanium.Plus.dll" ]]; then
      printf '%s\n' "$candidate"
      return 0
    fi
  done

  return 0
}

# The list of directories plus_dir_for checks, for a useful failure message.
plus_dir_candidates() {
  local cli_dir="${1:?cli dir}"
  local home="${2:-$HOME}"
  printf '%s\n' \
    "$cli_dir" \
    "${XDG_DATA_HOME:-}/TitaniumCli/plus" \
    "$home/.local/share/TitaniumCli/plus" \
    /var/lib/titanium/plus
}
