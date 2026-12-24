#!/bin/sh
# Tests real updates between real packages, on a virtual screen in the Linux test root. Usage: update-test.sh PACKAGES OUTDIR RUNTIME [CASE...]
# PACKAGES holds Axiom-v1.18.0.1 and .2 for RUNTIME (DevScript builds) and the delta between them. For the case "final" also
# Axiom-v1.19.0, built without --test: a finished version, which the test copy finds on the other page.
PACKAGES=$1; OUT=$2; RUNTIME=$3; shift 3
CASES=${*:-delta full bad-delta bad-full cut broken final}
START=$(date +%s); rm -rf "$OUT"; mkdir -p "$OUT"
# In memory, on virtual screens and three at a time; or with REAL_SCREEN=:1 on that screen, on disk, one after another.
if [ -n "$REAL_SCREEN" ]; then export DISPLAY=$REAL_SCREEN; TOP=$(mktemp -d -p "$HOME"); AT_ONCE=1
else
  TOP=$(mktemp -d -p /dev/shm); AT_ONCE=3
  # Containers often forbid programs to run from there.
  printf '#!/bin/sh\n' > "$TOP/runs"; chmod +x "$TOP/runs"; "$TOP/runs" 2> /dev/null || { rm -rf "$TOP"; TOP=$(mktemp -d); }
fi
on_screen() { if [ -n "$REAL_SCREEN" ]; then timeout 280 "$@"; else timeout 280 xvfb-run -a -s "-screen 0 1280x800x24" "$@"; fi; }; HERE=$(cd "$(dirname "$0")" && pwd)
mkdir "$TOP/packages"; cp "$PACKAGES"/Axiom-v1.18.0.[12]-"$RUNTIME"* "$TOP/packages/"
[ ! -e "$PACKAGES/Axiom-v1.19.0-$RUNTIME.tar.gz" ] || cp "$PACKAGES/Axiom-v1.19.0-$RUNTIME.tar.gz" "$TOP/packages/"; PACKAGES=$TOP/packages
export LIBGL_ALWAYS_SOFTWARE=1 HERE OUT PACKAGES RUNTIME
tar xzf "$PACKAGES/Axiom-v1.18.0.1-$RUNTIME.tar.gz" -C "$TOP"; mkdir "$TOP/two"; tar xzf "$PACKAGES/Axiom-v1.18.0.2-$RUNTIME.tar.gz" -C "$TOP/two"
sums() { (cd "$1" && find . -type f ! -name own-notes.txt -exec sha256sum {} + | sort -k2; find . -type f -perm -u+x | sort); }
run_case() {
  CASE=$1; PORT=$2; WORK=$TOP/$CASE; mkdir -p "$WORK/releases" "$WORK/home" "$WORK/run" "$WORK/data"; chmod 700 "$WORK/run"
  export HOME="$WORK/home" XDG_RUNTIME_DIR="$WORK/run" AXIOM_DATA_DIR="$WORK/data" AXIOM_UPDATE_FEED="http://127.0.0.1:$PORT/releases"; NEW=$TOP/two/Axiom WANT=1.18.0.2
  exec > "$OUT/$CASE.txt" 2>&1
  ln "$PACKAGES"/Axiom-v1.18.0.2-"$RUNTIME"* "$WORK/releases/"
  case $CASE in
    full) echo nodelta > "$WORK/releases/faults" ;;
    bad-delta) echo bad-delta > "$WORK/releases/faults" ;;
    bad-full) echo nodelta bad-full > "$WORK/releases/faults" ;;
    cut) echo cut > "$WORK/releases/faults" ;;
    final) # Nothing newer among the test builds.
      rm "$WORK/releases/"*; mkdir "$WORK/releases/final" "$WORK/last"; ln "$PACKAGES/Axiom-v1.19.0-$RUNTIME.tar.gz" "$WORK/releases/final/"
      tar xzf "$PACKAGES/Axiom-v1.19.0-$RUNTIME.tar.gz" -C "$WORK/last"; NEW=$WORK/last/Axiom WANT=1.19.0
      export AXIOM_FINAL_FEED="http://127.0.0.1:$PORT/final" ;;
    broken) # A version 3 whose program ends at once.
      cp -r "$TOP/two" "$WORK/three"; rm "$WORK/releases/"*
      printf '#!/bin/sh\necho "this version is broken"; exit 3\n' > "$WORK/three/Axiom/Axiom"
      sed -i 's/^# version .*/# version 1.18.0.3/' "$WORK/three/Axiom/AXIOM_UPDATE_MANIFEST.txt"
      tar czf "$WORK/releases/Axiom-v1.18.0.3-$RUNTIME.tar.gz" -C "$WORK/three" Axiom ;;
  esac
  sh "$TOP/Axiom/install.sh"
  APP=$HOME/.local/opt/Axiom; echo mine > "$APP/own-notes.txt"; sums "$APP" > "$WORK/before"
  python3 "$HERE/fake_releases.py" "$PORT" "$WORK/releases" > "$OUT/$CASE-server.txt" 2>&1 & SERVER=$!
  n=0; until grep -q ready "$OUT/$CASE-server.txt" || [ $n -ge 40 ]; do sleep 0.5; n=$((n + 1)); done
  printf 'version\nedition\nnext %s\nupdate\nversion\n' "$WORK/second" > "$WORK/first"
  printf 'version\nedition\nwait 1500\nstatus\nwait 17000\n' > "$WORK/second"
  export AXIOM_DEV_SCRIPT="$WORK/first"
  [ -z "$REAL_SCREEN" ] || (n=0; until grep -q works "$AXIOM_DATA_DIR/Updates/swap/log" 2> /dev/null || [ $n -ge 250 ]; do sleep 1; n=$((n + 1)); done; sleep 8; screenshot "$OUT/$CASE.png") &
  on_screen dbus-run-session -- sh -c '
    "$0/Axiom" > "$1" 2> /dev/null
    n=0; while [ $n -lt 90 ] && [ -e "$AXIOM_DATA_DIR/Updates/swap" ] && ! grep -aq "wait -> 17000" "$AXIOM_DATA_DIR/Updates/swap/output"; do sleep 1; n=$((n+1)); done; sleep 1' "$APP" "$WORK/app.log"
  grep -a "^DEV" "$WORK/app.log"
  kill $SERVER
  echo "--- the swap script"; cat "$AXIOM_DATA_DIR/Updates/swap/log"; echo "--- the copy it started"; grep -a "^DEV" "$AXIOM_DATA_DIR/Updates/swap/output"
  echo "--- the installed files"; sums "$APP" > "$WORK/after"; sums "$NEW" > "$WORK/new"
  if cmp -s "$WORK/after" "$WORK/new"; then echo "exactly version $WANT"; elif cmp -s "$WORK/after" "$WORK/before"; then echo "unchanged"; else echo "MIXED"; fi
  cat "$APP/own-notes.txt"; ls -A "$HOME/.local/opt"
  find "$AXIOM_DATA_DIR/Updates" -type f | sed "s#$AXIOM_DATA_DIR/##"
  cp -r "$AXIOM_DATA_DIR/logs" "$OUT/$CASE-logs"; rm -rf "$WORK"
}
PORT=18100
echo "prepared after $(($(date +%s) - START)) s"
for CASE in $CASES; do # More at once slow each other down until requests time out.
  PORT=$((PORT + 1)); (run_case "$CASE" $PORT) &
  [ $(((PORT - 18100) % AT_ONCE)) -ne 0 ] || wait
done; wait; echo "finished after $(($(date +%s) - START)) s"
rm -rf "$TOP"
