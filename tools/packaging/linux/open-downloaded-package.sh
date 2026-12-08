#!/usr/bin/env bash
# Opens a downloaded .deb/.rpm. Titanium packages get an install or update prompt.
# Every other package is handed back to App Center so this handler can be the
# default double-click action without changing other installs.
set -euo pipefail

file="${1:-}"
if [[ -z "${file}" || ! -f "${file}" ]]; then
  exit 1
fi

# True when new is strictly newer than old. dpkg is the Debian comparison; Fedora
# has no dpkg, and calling it under set -e used to abort the whole double-click.
version_gt() {
  local new="$1" old="$2" top
  if [[ -z "${old}" ]]; then
    return 0
  fi
  if [[ "${new}" == "${old}" ]]; then
    return 1
  fi
  if command -v dpkg >/dev/null 2>&1; then
    dpkg --compare-versions "${new}" gt "${old}"
    return
  fi
  top="$(printf '%s\n%s\n' "${old}" "${new}" | sort -V | tail -n 1)"
  [[ "${top}" == "${new}" ]]
}

# A question dialog. zenity is the usual tool; Fedora's Xfce image does not ship it,
# so fall through to yad and then a GTK window before giving up silently.
ask_user() {
  local kind="$1" title="$2" text="$3"
  if command -v zenity >/dev/null 2>&1; then
    if [[ "${kind}" == "info" ]]; then
      zenity --info --title="${title}" --text="${text}"
    else
      zenity --question --title="${title}" --text="${text}" --ok-label="Continue" --cancel-label="Cancel"
    fi
    return
  fi
  if command -v yad >/dev/null 2>&1; then
    if [[ "${kind}" == "info" ]]; then
      yad --title="${title}" --text="${text}" --button=OK:0
    else
      yad --title="${title}" --text="${text}" --button=Cancel:1 --button=Continue:0
    fi
    return
  fi
  if python3 -c 'import gi' >/dev/null 2>&1; then
    python3 - "${kind}" "${title}" "${text}" <<'PY'
import sys
import gi
gi.require_version("Gtk", "3.0")
from gi.repository import Gtk
kind, title, text = sys.argv[1], sys.argv[2], sys.argv[3]
if kind == "info":
    dialog = Gtk.MessageDialog(message_type=Gtk.MessageType.INFO, buttons=Gtk.ButtonsType.OK, text=title)
else:
    dialog = Gtk.MessageDialog(message_type=Gtk.MessageType.QUESTION, buttons=Gtk.ButtonsType.NONE, text=title)
    dialog.add_button("Cancel", Gtk.ResponseType.CANCEL)
    dialog.add_button("Continue", Gtk.ResponseType.OK)
dialog.format_secondary_text(text)
response = dialog.run()
dialog.destroy()
raise SystemExit(0 if response == Gtk.ResponseType.OK else 1)
PY
    return
  fi
  printf '%s\n%s\n' "${title}" "${text}" >&2
  return 1
}

forward_to_app_center() {
  # Guard against xdg-open re-entering this script when it is the MIME default
  # for .deb/.rpm and neither Snap Store nor GNOME Software is installed.
  if [[ -n "${TITANIUM_PACKAGE_FORWARD:-}" ]]; then
    exit 1
  fi
  export TITANIUM_PACKAGE_FORWARD=1

  if [[ -x /snap/bin/snap-store ]]; then
    exec /snap/bin/snap-store "$file"
  fi
  if [[ -x /usr/bin/gnome-software ]]; then
    exec /usr/bin/gnome-software --local-filename="$file"
  fi
  # Do not xdg-open the same MIME: that loops back into this handler.
  exit 1
}

pkg=""
newver=""
if [[ "${file}" == *.deb ]] || dpkg-deb -I "${file}" >/dev/null 2>&1; then
  pkg="$(dpkg-deb -f "${file}" Package 2>/dev/null || true)"
  newver="$(dpkg-deb -f "${file}" Version 2>/dev/null || true)"
elif command -v rpm >/dev/null 2>&1; then
  pkg="$(rpm -qp --queryformat '%{NAME}' "${file}" 2>/dev/null || true)"
  newver="$(rpm -qp --queryformat '%{VERSION}' "${file}" 2>/dev/null || true)"
fi

case "${pkg}" in
  titanium-inspector|titanium-cli) ;;
  *) forward_to_app_center ;;
esac

oldver=""
if command -v dpkg-query >/dev/null 2>&1; then
  oldver="$(dpkg-query -W -f '${Version}' "${pkg}" 2>/dev/null || true)"
fi
if [[ -z "${oldver}" ]] && command -v rpm >/dev/null 2>&1; then
  oldver="$(rpm -q --queryformat '%{VERSION}' "${pkg}" 2>/dev/null || true)"
  [[ "${oldver}" == "package "* ]] && oldver=""
fi

if [[ -z "${oldver}" ]]; then
  title="Install ${pkg}"
  text="Install ${pkg} ${newver}?"
elif version_gt "${newver}" "${oldver}"; then
  title="Update ${pkg}"
  text="Update ${pkg} from ${oldver} to ${newver}?"
else
  # Same or older file. Match the Mac disk image: keep the installed copy.
  ask_user info "${pkg} is already installed" \
    "${pkg} ${oldver} is already installed. This file is ${newver}, so the installed copy was left in place." || true
  exit 0
fi

if ! ask_user question "${title}" "${text}"; then
  exit 0
fi

install_pkg() {
  # postinst also starts Inspector on a fresh install, and again after an
  # upgrade that stopped a running session. This script starts one window
  # below, so the package script must not start a second one.
  if [[ "${file}" == *.rpm ]]; then
    "$@" env TITANIUM_SKIP_POSTINSTALL_LAUNCH=1 rpm -Uvh "${file}"
  else
    "$@" env TITANIUM_SKIP_POSTINSTALL_LAUNCH=1 dpkg -i "${file}"
  fi
}

# sudo -n is the headless path (CI, an already-authorized shell). A desktop
# session falls through to the pkexec password dialog.
if sudo -n true >/dev/null 2>&1; then
  install_pkg sudo -n
elif [[ -x /usr/bin/pkexec ]]; then
  install_pkg pkexec
elif [[ -x /usr/bin/sudo ]]; then
  install_pkg sudo
else
  zenity --error --text="Need pkexec or sudo to install ${pkg}."
  exit 1
fi

if [[ "${pkg}" == "titanium-inspector" ]]; then
  gtk-launch titanium-inspector >/dev/null 2>&1 || true
fi
