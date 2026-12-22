#!/bin/bash
# A real run of the Wayland Computer Use code against the desktop portals of the session it is started in.
#   scripts/limac/portal-test.sh probe   what the portals offer; no dialog, nothing is captured
#   scripts/limac/portal-test.sh share   also asks for screen sharing, takes one picture, moves the pointer
# For a throwaway desktop (a CI runner with headless GNOME or KDE): "share" needs someone, or a permission given
# beforehand, to answer the dialog, and fails after a minute without. On KDE Plasma the permission can be given with
#   flatpak permission-set kde-authorized remote-desktop "" yes
# GNOME has no such switch that we know of.
# With AXIOM_LIVE_OUT=<folder> and AXIOM_LIVE_HELPER=<path of linux-computer.py>, "share" is the whole run against a window
# of its own: it answers the dialog itself (GNOME: through its accessibility tree; KDE: the permission above) and writes
# one line per check to checks.txt there. Only inside a throwaway container (linux-test.sh computer-gnome|computer-kde).
# Needs: a session D-Bus, WAYLAND_DISPLAY, xdg-desktop-portal with the desktop's backend, PipeWire, and the test build
# (dotnet build Axiom.Core.Tests, or AXIOM_TESTS=<path of a published Axiom.Core.Tests>).
set -eu
mode=${1:-probe}
case "$mode" in probe|share) ;; *) echo "usage: $0 [probe|share]" >&2; exit 2;; esac
root=$(cd "$(dirname "$0")/../.." && pwd)
tests=${AXIOM_TESTS:-$root/Axiom.Core.Tests/bin/Debug/net10.0/Axiom.Core.Tests}
[ -x "$tests" ] || { echo "No test build at $tests" >&2; exit 2; }
[ -n "${WAYLAND_DISPLAY:-}" ] || { echo "This is not a Wayland session." >&2; exit 2; }
[ -n "${DBUS_SESSION_BUS_ADDRESS:-}" ] || { echo "No session D-Bus." >&2; exit 2; }
limit=200; [ -z "${AXIOM_LIVE_OUT:-}" ] || limit=420
AXIOM_PORTAL_TEST=$mode timeout $limit "$tests" -class WaylandLiveTests -showLiveOutput
