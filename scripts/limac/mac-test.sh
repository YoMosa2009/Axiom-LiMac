#!/bin/sh
# Builds the Mac app and tries it on a Mac that belongs to nobody, such as GitHub's: tests, signature, chat with the fake
# server, keychain, both kinds of update and going back from a broken one. Results go to the folder given.
OUT=$1; mkdir -p "$OUT"; cd "$(dirname "$0")/../.." || exit 1
export DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
python3 -m pip install --quiet --break-system-packages pillow 2>&1 | tail -1
sw_vers; uname -m

dotnet run --project Axiom.Core.Tests > "$OUT/core-tests.txt" 2>&1; grep -E 'FAIL|Total:' "$OUT/core-tests.txt"
python3 scripts/limac/package.py --version 1.18.0.1 --test --dev-script osx-arm64 > "$OUT/packages.txt" 2>&1 || { tail -30 "$OUT/packages.txt"; exit 1; }
python3 scripts/limac/package.py --version 1.18.0.2 --from 1.18.0.1 --test --dev-script osx-arm64 >> "$OUT/packages.txt" 2>&1
cat "$OUT/packages.txt"

TOP=$(mktemp -d); TOP=$(cd "$TOP" && pwd -P)
for V in 1 2; do mkdir "$TOP/v$V"; tar xzf .out/Axiom-v1.18.0.$V-osx-arm64.tar.gz -C "$TOP/v$V"; done
{ codesign --verify --deep --strict --verbose=2 "$TOP/v1/Axiom.app"; codesign -dvvv -r- "$TOP/v1/Axiom.app"; spctl -a -vv "$TOP/v1/Axiom.app"; } > "$OUT/signature.txt" 2>&1; cat "$OUT/signature.txt"

python3 scripts/limac/fake_server.py 18080 > "$OUT/server.txt" 2>&1 &
sums() { (cd "$1" && find . -type f -exec shasum -a 256 {} + | sort -k2; find . -type f -perm +111 | sort); }

# start APP DATA SCRIPT: as the Finder would, then waits until it has closed and takes the pictures it asks for.
start() {
  open -n --env "AXIOM_DATA_DIR=$2" --env "AXIOM_DEV_SCRIPT=$3" --env "AXIOM_UPDATE_FEED=$FEED" --stdout "$2/output" --stderr "$2/output" "$1"
}
watch_until() { # DATA TEXT SECONDS
  n=0
  while [ $n -lt "$3" ] && ! grep -q "$2" "$1/dev.log" 2> /dev/null; do
    for WANT in "$OUT"/*.want; do [ -e "$WANT" ] && screencapture -x "${WANT%.want}" && rm "$WANT"; done
    sleep 1; n=$((n + 1))
  done
}

DATA=$TOP/chat; mkdir "$DATA"; printf 'one\ntwo\n' > "$TOP/notes.md"
cat > "$TOP/chat.txt" <<END
ready
shot $OUT/1-greeting.png
server http://127.0.0.1:18080/v1 llava-test test-key-not-real-123
attach $PWD/Malx_AI/Assets/AxiomAppIcon.png $TOP/notes.md
wait 500
shot $OUT/2-attached.png
send What is in the first attached image?
wait 1500
idle
wait 800
shot $OUT/3-reply.png
script document.querySelectorAll('article').length + ' messages, ' + navigator.userAgent
settings open
shot $OUT/4-settings.png
settings close
wait 300
END
echo "== chat"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/chat.txt"; watch_until "$DATA" "wait -> 300" 75; sleep 2
cat "$DATA/dev.log"; head -c 3000 "$DATA/output"
printf 'haskey\nwait 301\n' > "$TOP/again.txt"
echo "== the key after a restart"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/again.txt"; watch_until "$DATA" "wait -> 301" 30; tail -2 "$DATA/dev.log"
echo "files holding the key: $(grep -rl test-key-not-real "$DATA" | tr '\n' ' ')"
cp -r "$DATA/logs" "$OUT/chat-logs"; sleep 2

PORT=18100
update() { # NAME FAULTS
  PORT=$((PORT + 1)); echo "== update: $1"; WORK=$TOP/$1; mkdir -p "$WORK/apps" "$WORK/data" "$WORK/releases"
  cp -R "$TOP/v1/Axiom.app" "$WORK/apps/"; echo "$2" > "$WORK/releases/faults"
  if [ "$1" = broken ]; then
    cp -R "$TOP/v2/Axiom.app" "$WORK/"; (cd "$WORK" && printf '#!/bin/sh\nexit 3\n' > Axiom.app/Contents/MacOS/Axiom
      sed -i '' 's/^# version .*/# version 1.18.0.3/' Axiom.app/Contents/Resources/AXIOM_UPDATE_MANIFEST.txt
      codesign --force -s - Axiom.app; tar czf releases/Axiom-v1.18.0.3-osx-arm64.tar.gz Axiom.app)
  else cp .out/Axiom-v1.18.0.2-osx-arm64* "$WORK/releases/"; fi
  python3 scripts/limac/fake_releases.py $PORT "$WORK/releases" > "$OUT/$1-server.txt" 2>&1 &
  SERVER=$!; FEED=http://127.0.0.1:$PORT/releases
  printf 'version\nsaveserver http://127.0.0.1:18080/v1 test-model test-key-not-real-123\nwait 1500\nupdate\nversion\n' > "$WORK/first"
  printf 'version\nwait 1500\nstatus\nhaskey\nwait 17000\n' > "$WORK/second"
  launchctl setenv AXIOM_DEV_SCRIPT "$WORK/second"; launchctl setenv AXIOM_UPDATE_FEED "$FEED"
  start "$WORK/apps/Axiom.app" "$WORK/data" "$WORK/first"; watch_until "$WORK/data" "wait -> 17000" "$3"
  screencapture -x "$OUT/update-$1.png"
  cat "$WORK/data/dev.log" "$WORK/data/Updates/swap/log"; sleep 2; kill $SERVER
  sums "$WORK/apps/Axiom.app" > "$WORK/now"
  for V in 1 2; do sums "$TOP/v$V/Axiom.app" | cmp -s - "$WORK/now" && echo "exactly version 1.18.0.$V"; done
  codesign --verify --deep --strict "$WORK/apps/Axiom.app" && echo "signature valid"
  ls -A "$WORK/apps"; echo "attributes: $(xattr -lr "$WORK/apps/Axiom.app" | cut -d: -f2 | sort | uniq -c | tr '\n' ' ')"
  cp -r "$WORK/data/logs" "$OUT/$1-logs"
}
update delta "" 75
update full nodelta 75
update broken "" 150
launchctl unsetenv AXIOM_DEV_SCRIPT; launchctl unsetenv AXIOM_UPDATE_FEED
ls ~/Library/Logs/DiagnosticReports 2> /dev/null | grep -i axiom; cp ~/Library/Logs/DiagnosticReports/Axiom* "$OUT/" 2> /dev/null
kill %1 2> /dev/null; exit 0
