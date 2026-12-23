#!/bin/sh
# Computer Use and the agent's browser tool with real programs, on a plain X11 desktop without a screen, as an ordinary
# user inside the throwaway container of linux-test.sh:  programs-test.sh OUTDIR
OUT=$1; HERE=$(cd "$(dirname "$0")" && pwd); TESTS=$(cd "$HERE/../.." && pwd)/.cache/tests-linux
report() { echo "$1 $2: $3" | tee -a "$OUT/report.txt"; }
chmod +x "$TESTS/Axiom.Core.Tests"; cd "$TESTS" || exit 1
Xvfb :99 -screen 0 1280x800x24 -noreset > "$OUT/xvfb.txt" 2>&1 & export DISPLAY=:99 XDG_SESSION_TYPE=x11 LANG=C.UTF-8; unset WAYLAND_DISPLAY
sleep 2; openbox > "$OUT/openbox.txt" 2>&1 &
# Shadows, which programs that draw their own frame only have where windows can be see-through.
picom --backend xrender > "$OUT/picom.txt" 2>&1 & sleep 1
one() { # name class
  # A message bus of its own: the switch starts out off for each.
  (sleep "$3"; import -window root "$OUT/$1.png" 2> /dev/null) &
  timeout 170 dbus-run-session -- ./Axiom.Core.Tests -class "$2" -showLiveOutput > "$OUT/$1.txt" 2>&1; CODE=$?
  wait $!
  if [ $CODE = 0 ] && grep -q 'Skipped: 0' "$OUT/$1.txt"; then report PASS "$1" "$(grep -o 'Total: .*' "$OUT/$1.txt" | tail -1)"
  else report FAIL "$1" "exit $CODE: $(grep -aE -A2 '\[FAIL\]' "$OUT/$1.txt" | tr -s ' \n' ' ' | cut -c1-300)"; fi
}
for KIT in gtk3 gtk4 gtk4-own qt6; do
  AXIOM_TOOLKIT="python3 $HERE/toolkit-window.py $KIT" one $KIT RealToolkitTests 5
done
for B in firefox firefox-esr chromium chromium-browser; do
  command -v $B > /dev/null || continue
  P=$(mktemp -d)
  case $B in
    chromium*) ARGS="--no-first-run --no-default-browser-check --password-store=basic --disable-gpu --user-data-dir=$P" ;;
    *) ARGS="--no-remote --profile $P" ;;
  esac
  AXIOM_REAL_BROWSER="$B $ARGS" one $B RealBrowserTests 14
done
