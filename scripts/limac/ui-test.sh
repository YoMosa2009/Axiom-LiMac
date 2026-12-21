#!/bin/sh
# Runs a DevScript build on a virtual screen inside the Linux test root. Usage: ui-test.sh APPDIR OUTDIR SCRIPT...
# Every SCRIPT is one start of the app, on the same data folder. Needs: xvfb, imagemagick, python3, gnome-keyring.
APP=$1; OUT=$2; shift 2
WORK=$(mktemp -d); mkdir -p "$OUT" "$WORK/run" "$WORK/data"; cp -r "$APP" "$WORK/app"; chmod +x "$WORK/app/Axiom"
export HOME="$WORK/home" XDG_RUNTIME_DIR="$WORK/run" AXIOM_DATA_DIR="$WORK/data" LIBGL_ALWAYS_SOFTWARE=1 OUT WORK
mkdir -p "$HOME"; chmod 700 "$WORK/run"
python3 "$(dirname "$0")/fake_server.py" 18080 > "$OUT/server.log" 2>&1 & SERVER=$!
export SCRIPTS="$*"
timeout "${UI_TEST_SECONDS:-100}" xvfb-run -a -s "-screen 0 1600x900x24" dbus-run-session -- sh -c '
  [ -n "$NO_KEYRING" ] || printf "\n" | gnome-keyring-daemon --unlock --components=secrets > /dev/null 2>&1
  for SCRIPT in $SCRIPTS; do
    NAME=$(basename "$SCRIPT" .txt)
    AXIOM_DEV_SCRIPT="$SCRIPT" "$WORK/app/Axiom" > "$OUT/$NAME.log" 2>&1 & APP=$!
    while kill -0 $APP 2>/dev/null; do
      for WANT in "$OUT"/*.want; do [ -e "$WANT" ] && import -window root "${WANT%.want}" && rm "$WANT"; done
      sleep 0.2
    done
    wait $APP; echo "exit $?" >> "$OUT/$NAME.log"
  done'
kill $SERVER
echo "files holding the test key in plain text: $(grep -rla test-key-not-real "$WORK/data" "$HOME" | sed "s#$WORK##" | tr '\n' ' ')"
cp -r "$WORK/data" "$OUT/data"; rm -rf "$WORK"
