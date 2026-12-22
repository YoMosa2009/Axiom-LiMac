#!/bin/sh
# Runs a DevScript build in the owner's Linux VM, on its own desktop. Usage, inside the VM: vm-test.sh APPDIR OUTDIR SCRIPT...
# Like ui-test.sh, and also writes memory use to OUTDIR/memory.txt once a second (MB: app, web processes, free RAM, used swap).
APP=$1; OUT=$2; shift 2
WORK=$HOME/axiom-test; rm -rf "$WORK" "$OUT"; mkdir -p "$OUT" "$WORK/run" "$WORK/data" "$WORK/home"; chmod 700 "$WORK/run"
export DISPLAY=:1 HOME="$WORK/home" XDG_RUNTIME_DIR="$WORK/run" AXIOM_DATA_DIR="$WORK/data" LIBGL_ALWAYS_SOFTWARE=1 OUT WORK APP SCRIPTS="$*"
python3 "$(dirname "$0")/fake_server.py" 18080 > "$OUT/server.log" 2>&1 & SERVER=$!
while sleep 1; do
  ps -o rss,comm 2>/dev/null | awk -v free="$(awk '/MemAvailable/{a=$2} /SwapTotal/{t=$2} /SwapFree/{f=$2} END{print int(a/1024), int((t-f)/1024)}' /proc/meminfo)" '
    function mb(v){ return v ~ /m$/ ? v+0 : v ~ /g$/ ? (v+0)*1024 : v/1024 }
    $2 ~ /^Axiom/ {a+=mb($1)} $2 ~ /^WebKit/ {w+=mb($1)} END {printf "%d %d %s\n", a, w, free}'
done > "$OUT/memory.txt" & METER=$!
timeout "${UI_TEST_SECONDS:-100}" dbus-run-session -- sh -c '
  printf "\n" | gnome-keyring-daemon --unlock --components=secrets > /dev/null 2>&1
  for SCRIPT in $SCRIPTS; do
    NAME=$(basename "$SCRIPT" .txt)
    AXIOM_DEV_SCRIPT="$SCRIPT" "$APP/Axiom" > "$OUT/$NAME.log" 2>&1 & PID=$!
    while kill -0 $PID 2>/dev/null; do
      for WANT in "$OUT"/*.want; do [ -e "$WANT" ] && screenshot "${WANT%.want}" > /dev/null && rm "$WANT"; done
      sleep 0.2
    done
    wait $PID; echo "exit $?" >> "$OUT/$NAME.log"
  done'
echo "test ended with $?"
kill $SERVER $METER
echo "files holding the test key in plain text: $(grep -rla test-key-not-real "$WORK/data" "$WORK/home" | tr '\n' ' ')"
sort -n "$OUT/memory.txt" | awk '{if($1>a)a=$1; if($2>w)w=$2; if(min==""||$3<min)min=$3; if($4>s)s=$4} END{print "peak MB: app " a ", web " w "; least RAM available " min "; most swap used " s}'
