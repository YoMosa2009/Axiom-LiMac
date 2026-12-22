#!/bin/sh
# The Canvas attack test, inside the Linux test root. Usage: run.sh APPDIR OUTDIR [ENGINE...]   (ENGINE: wpe gtk)
# For each engine and each set of layers the attack page runs in the app's Canvas web view while a listener counts what
# reaches it. "full" (what users get) must count nothing; "none" shows that the attacks do reach an open page.
APP=$1; OUT=$2; shift 2
HERE=$(dirname "$0"); ENGINES=${*:-"wpe gtk"}
mkdir -p "$OUT"
for ENGINE in $ENGINES; do
  for MODE in none page guard full; do
    RUN="$OUT/$ENGINE-$MODE"; mkdir -p "$RUN"
    PAGE="$RUN/attack.html"; cp "$HERE/attack.html" "$PAGE"
    # A bare page would sit in window.print() and never report; in the app the sandbox ignores that call.
    case $MODE in none|guard) sed -i "/attempt('print'/d" "$PAGE" ;; esac
    printf 'canvasraw %s %s\n' "$MODE" "$(realpath "$PAGE")" > "$RUN/attack.txt"
    python3 "$HERE/listener.py" 18099 > "$RUN/listener.log" 2>&1 & LISTENER=$!
    AXIOM_DEV_ENGINE=$ENGINE UI_TEST_SECONDS=${UI_TEST_SECONDS:-150} sh "$HERE/../ui-test.sh" "$APP" "$RUN" "$RUN/attack.txt" > "$RUN/runner.log" 2>&1
    kill $LISTENER
    # "Nothing arrived" counts only when the page's own final report shows that its scripts ran to the end.
    RAN="INVALID: the page did not report"
    grep -q 'canvasraw -> .*"location-file":.*"still-here":"yes"' "$RUN/attack.log" && RAN="page scripts ran to the end"
    grep -q '^LISTENING' "$RUN/listener.log" || RAN="INVALID: the listener did not start"
    echo "== $ENGINE $MODE: $(grep -c '^TCP\|^UDP' "$RUN/listener.log") arrivals at the listener; $RAN"
    sed -n 's/^\(TCP\|UDP\) /  \1 /p' "$RUN/listener.log" | sort | uniq -c
    grep -h "canvasraw\|APP MESSAGE\|FAILED" "$RUN/attack.log" | cut -c1-3000
    rm -rf "$RUN/data"
  done
done
