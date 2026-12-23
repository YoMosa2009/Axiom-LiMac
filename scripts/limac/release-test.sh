#!/bin/sh
# Tries a published test build on a Mac that belongs to nobody, such as GitHub's: OUT VERSION [NEXT].
# Downloads it as any visitor would, installs and starts it as a person does, and with NEXT presses the update button and
# checks that the app has become exactly the published NEXT. No test build of its own, no key, no local server.
OUT=$1 V=$2 NEXT=$3; mkdir -p "$OUT"; TOP=$(cd "$(mktemp -d)" && pwd -P); cd "$TOP" || exit 1
PAGE=https://github.com/YoMosa2009/Axiom-LiMac/releases/download; APP=/Applications/Axiom.app; LOGS="$HOME/Library/Application Support/Axiom/logs"
sums() { (cd "$1" && find . -type f -exec shasum -a 256 {} + | sort -k2; find . -type f -perm +111 | sort); }
version() { grep '^# version' "$APP/Contents/Resources/AXIOM_UPDATE_MANIFEST.txt"; }
fetch() { # VERSION: the package, checked against the SHA-256 that GitHub shows to visitors
  FILE=Axiom-v$1-osx-arm64.tar.gz; curl -sSfL -o "$FILE" "$PAGE/v$1/$FILE" || exit 1
  # From the page a visitor sees: the API answers only 60 times an hour for one address, and these Macs share theirs.
  SAYS=$(curl -sSfL "https://github.com/YoMosa2009/Axiom-LiMac/releases/expanded_assets/v$1" | grep -oE 'Axiom-v[^"/<]*\.(tar\.gz|axdelta)|sha256:[0-9a-f]{64}' | awk -v f="$FILE" '/^sha256/ { if (n == f) { print; exit } next } { n = $0 }')
  IS=sha256:$(shasum -a 256 "$FILE" | cut -d' ' -f1); echo "$FILE $IS"; [ "$SAYS" = "$IS" ] && echo "same as on the page" || { echo "DIFFERS from the page: $SAYS"; exit 1; }
}
sw_vers; uname -m; fetch "$V"
xattr -w com.apple.quarantine "0083;$(printf %x "$(date +%s)");Safari;$(uuidgen)" "$FILE"; open -g "$FILE"
n=0; while [ $n -lt 90 ] && ! { [ -d Axiom.app ] && ! pgrep -x "Archive Utility" > /dev/null; }; do sleep 1; n=$((n + 1)); [ $n = 60 ] && pkill -x "Archive Utility"; done
mv Axiom.app "$APP"; echo "mark: $(xattr -p com.apple.quarantine "$APP")"; version; codesign --verify --deep --strict "$APP" && echo "signature valid"
sums "$APP" > before
# What "Open Anyway" and a move in the Finder leave behind.
find "$APP" -exec sh -c 'for F; do Q=$(xattr -p com.apple.quarantine "$F" 2> /dev/null) && xattr -w com.apple.quarantine "01c3;${Q#*;}" "$F"; done' _ {} +
open "$APP" & sleep 25; screencapture -x "$OUT/1-started.png"; ps -axo pid,command | grep "[A]xiom.app/Contents/MacOS/Axiom" || echo "NOT RUNNING"
if [ -n "$NEXT" ]; then
  pick() { osascript - "$1" <<'END'
on run {act}
  tell application "System Events" to tell process "Axiom"
    set found to ""
    repeat with w in windows
      repeat with e in (entire contents of w)
        try
          if role of e is "AXButton" then
            set t to (name of e) & "|" & (description of e)
            set found to found & t & linefeed
            if act is not "" and t contains act then
              perform action "AXPress" of e
              return "pressed " & t
            end if
          end if
        end try
      end repeat
    end repeat
    return found
  end tell
end run
END
  }
  curl -s https://api.github.com/rate_limit | python3 -c "import json,sys; print('update checks left for this address:', json.load(sys.stdin)['rate']['remaining'])"
  pick "Skip for now"; sleep 3; screencapture -x "$OUT/1-offered.png" # the guide of a first start
  pick "" > "$OUT/buttons.txt" 2>&1; head -40 "$OUT/buttons.txt"
  pick "Update" ; sleep 5; screencapture -x "$OUT/2-updating.png"
  n=0; while [ $n -lt 150 ] && ! version | grep -q " $NEXT\$"; do sleep 1; n=$((n + 1)); [ $n = 40 ] && screencapture -x "$OUT/3-later.png"; done
  echo "after $n seconds:"; version; sleep 25; screencapture -x "$OUT/4-updated.png"; ps -axo pid,command | grep "[A]xiom.app/Contents/MacOS/Axiom" || echo "NOT RUNNING"
  fetch "$NEXT"; mkdir next; tar xzf "$FILE" -C next; sums next/Axiom.app > wanted; sums "$APP" > now
  cmp wanted now && echo "exactly the published $NEXT"; codesign --verify --deep --strict "$APP" && echo "signature valid"; ls -A /Applications | grep -i axiom
fi
cat "$LOGS/backend-events.log" | tail -60; cp -r "$LOGS" "$OUT/logs"; ls ~/Library/Logs/DiagnosticReports | grep -i axiom; exit 0
