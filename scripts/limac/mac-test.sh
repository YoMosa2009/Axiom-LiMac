#!/bin/sh
# Builds the Mac app and tries it on a Mac that belongs to nobody, such as GitHub's: tests, signature, chat with the fake
# server, keychain, both kinds of update and going back from a broken one. Results go to the folder given.
# computer: Computer Use with a window of its own, Chrome and Safari;
# PART sandbox and tests: the two halves of the tests, apart since a Mac was lost twice during them and said nothing;
# app: the app itself; details and more: menus and small things in it; cloud: the Axiom Cloud account against the fake server; install: the Canvas attack and updates; download: a downloaded copy;
# handover: a test copy that moves over to a finished version by itself;
# signin: which pages the connectors of the published test build VERSION open, without signing in;
# dmg: the disk image, made here, or with VERSION from that published test build, whose image is then left in the results.
OUT=$1 PART=$2; mkdir -p "$OUT"; cd "$(dirname "$0")/../.." || exit 1
export NUGET_PACKAGES="$HOME/.nuget/packages" DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
python3 -m pip install --quiet --break-system-packages pillow 2>&1 | tail -1
sw_vers; uname -m
# app-intel, install-intel: the package for Intel Macs, run by an Apple chip's translator, Rosetta.
RUNTIME=osx-arm64
case $PART in *-intel) RUNTIME=osx-x64 PART=${PART%-intel}
  arch -x86_64 /usr/bin/true || softwareupdate --install-rosetta --agree-to-license; arch -x86_64 uname -m ;;
esac

# Chrome alone, without Axiom: does the Mac survive what the agent's background browser starts?
case $PART in chrome-*)
CHROME="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"; "$CHROME" --version
WORK=$(mktemp -d); echo '<h1>Hello</h1>' > "$WORK/index.html"; vm_stat | head -4
set -- --headless=new --no-first-run --no-default-browser-check --disable-extensions --disable-background-networking --hide-scrollbars \
  --window-size=1280,900 --password-store=basic --use-mock-keychain --disable-breakpad --disable-crash-reporter "--user-data-dir=$WORK/profile"
case $PART in
chrome-shot) "$CHROME" "$@" --virtual-time-budget=2000 "--screenshot=$WORK/page.png" "file://$WORK/index.html" > "$OUT/chrome.txt" 2>&1 & ;;
chrome-session) "$CHROME" "$@" --remote-debugging-port=0 about:blank > "$OUT/chrome.txt" 2>&1 & ;;
esac
PID=$!; sleep 10; ps -axo pid,ppid,%cpu,rss,command | grep "$WORK" | cut -c1-200; ls -la "$WORK"; vm_stat | head -4
kill -STOP $PID; pkill -KILL -P $PID; kill -KILL $PID; sleep 5; ps -axo pid,ppid,command | grep -c "$WORK"; cat "$OUT/chrome.txt"; exit 0 ;;
esac

MODELS=$(mktemp -d); export AXIOM_TINY_GGUF_OUT=$MODELS # The tests write small models there for the runs below.
# SECONDS COMMAND: macOS has no timeout command. In a session of its own, as a hang-up sent to the group would end GitHub's
# runner with it (see ProcessTree.cs).
limit() { perl -e 'use POSIX; POSIX::setsid(); alarm shift; exec @ARGV or die' "$@"; }

if [ "$PART" = dmg ]; then
WORK=$(cd "$(mktemp -d)" && pwd -P); APP=/Applications/Axiom.app
if [ -n "$VERSION" ]; then
  PAGE=https://github.com/YoMosa2009/Axiom-LiMac/releases
  for R in osx-arm64 osx-x64; do
    FILE=Axiom-v$VERSION-$R.tar.gz; curl -sSfL -o "$WORK/$FILE" "$PAGE/download/v$VERSION/$FILE" || continue
    IS=$(shasum -a 256 "$WORK/$FILE" | cut -d' ' -f1); curl -sSfL "$PAGE/expanded_assets/v$VERSION" | grep -q "$IS" || { echo "FAIL $FILE differs from the page"; exit 1; }
    sh scripts/limac/make-dmg.sh "$WORK/$FILE" "$OUT" || exit 1
  done
else
  python3 scripts/limac/package.py --version 1.18.0.1 --test --dev-script osx-arm64 > "$OUT/packages.txt" 2>&1 || { tail -30 "$OUT/packages.txt"; exit 1; }
  VERSION=1.18.0.1; cp .out/Axiom-v1.18.0.1-osx-arm64.tar.gz "$WORK/"; sh scripts/limac/make-dmg.sh "$WORK/Axiom-v1.18.0.1-osx-arm64.tar.gz" "$WORK" || exit 1
fi
IMAGE=$(ls "$OUT"/Axiom-Setup-v"$VERSION"-osx-arm64.dmg "$WORK"/Axiom-Setup-v"$VERSION"-osx-arm64.dmg 2> /dev/null | head -1)
# As from a browser: the mark goes from the image to the app. Finder shows the window; the copy is what dragging does.
xattr -w com.apple.quarantine "0083;$(printf %x "$(date +%s)");Safari;$(uuidgen)" "$IMAGE"
open "$IMAGE"; n=0; while [ $n -lt 60 ] && [ ! -d /Volumes/Axiom/Axiom.app ]; do sleep 1; n=$((n + 1)); done
ls -la /Volumes/Axiom; sleep 4; screencapture -x "$OUT/1-image.png"
ditto /Volumes/Axiom/Axiom.app "$APP"; echo "mark: $(xattr -p com.apple.quarantine "$APP")"
sums() { (cd "$1" && find . -type f -exec shasum -a 256 {} + | sort -k2; find . -type f -perm +111 | sort); }
mkdir "$WORK/tar"; tar xzf "$WORK/Axiom-v$VERSION-osx-arm64.tar.gz" -C "$WORK/tar"; sums "$WORK/tar/Axiom.app" > "$WORK/a"; sums "$APP" > "$WORK/b"
if [ -s "$WORK/a" ] && cmp "$WORK/a" "$WORK/b" && codesign --verify --deep --strict "$APP"; then echo "PASS the installed app is exactly the package's"; else echo "FAIL the installed app differs"; fi
hdiutil detach -quiet /Volumes/Axiom
# What "Open Anyway" and a move in the Finder leave behind.
find "$APP" -exec sh -c 'for F; do Q=$(xattr -p com.apple.quarantine "$F" 2> /dev/null) && xattr -w com.apple.quarantine "01c3;${Q#*;}" "$F"; done' _ {} +
open "$APP" & sleep 25; screencapture -x "$OUT/2-started.png"
if pgrep -fl "Axiom.app/Contents/MacOS/Axiom"; then echo "PASS it runs"; else echo "FAIL it does not run"; fi
pkill -x Axiom; exit 0
fi
if [ "$PART" = signin ]; then
WORK=$(mktemp -d); PAGE=https://github.com/YoMosa2009/Axiom-LiMac/releases
dotnet build Axiom.Core.Tests -v quiet > "$OUT/build.txt" 2>&1 || { tail -30 "$OUT/build.txt"; exit 1; }
TESTS=$(ls "$PWD"/Axiom.Core.Tests/bin/Debug/net*/Axiom.Core.Tests.dll | head -1)
for R in osx-arm64 osx-x64; do
  FILE=Axiom-v$VERSION-$R.tar.gz; curl -sSfL -o "$WORK/$FILE" "$PAGE/download/v$VERSION/$FILE" || exit 1
  IS=$(shasum -a 256 "$WORK/$FILE" | cut -d' ' -f1); curl -sSfL "$PAGE/expanded_assets/v$VERSION" | grep -q "$IS" || { echo "FAIL $FILE differs from the page"; exit 1; }
  mkdir "$WORK/$R"; tar xzf "$WORK/$FILE" -C "$WORK/$R"; echo "== $R"
  AXIOM_PACKAGE_DIR="$WORK/$R/Axiom.app/Contents/Resources/app" limit 200 dotnet "$TESTS" -class Axiom.Core.Tests.PackagedSignInCheck -showLiveOutput 2>&1 | sed 's/.*\[OUTPUT\] //' | grep -vE '^ +at '
done
exit 0
fi
if [ "$PART" = computer ]; then # Computer Use with real programs, as far as this Mac's permissions go.
dotnet build Axiom.Core.Tests -v quiet > "$OUT/build.txt" 2>&1 || { tail -30 "$OUT/build.txt"; exit 1; }
TESTS=$(ls "$PWD"/Axiom.Core.Tests/bin/Debug/net*/Axiom.Core.Tests.dll | head -1); WORK=$(mktemp -d)
swiftc -o "$WORK/toolkit-window" scripts/limac/toolkit-window.swift || exit 1
one() { # name class seconds
  (sleep "$3"; screencapture -x "$OUT/$1.png") &
  limit 200 dotnet "$TESTS" -class "$2" -showLiveOutput > "$OUT/$1.txt" 2>&1; CODE=$?; wait $!
  echo "== $1: exit $CODE"; grep -E "OUTPUT|FAIL|Total:|Failure|Expected|Actual" "$OUT/$1.txt" | cut -c1-600
}
AXIOM_TOOLKIT="$WORK/toolkit-window mac" one mac RealToolkitTests 7
printf '#!/bin/sh\nexec "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" --no-first-run --no-default-browser-check --use-mock-keychain --user-data-dir="%s/profile" "$@"\n' "$WORK" > "$WORK/chrome"
printf '#!/bin/sh\nopen -a Safari "$@"; sleep 300\n' > "$WORK/safari"; chmod +x "$WORK/chrome" "$WORK/safari"
AXIOM_REAL_BROWSER="$WORK/chrome" one chrome RealBrowserTests 20
AXIOM_REAL_BROWSER="$WORK/safari" one safari RealBrowserTests 20; pkill -x Safari
exit 0
fi
case $PART in sandbox | tests* | app | details) # tests-Class or tests-Class.Method: only that; tests-not-Name: all but that one
dotnet build Axiom.Core.Tests -v quiet > "$OUT/build.txt" 2>&1 || { tail -30 "$OUT/build.txt"; exit 1; }
TESTS=$(ls Axiom.Core.Tests/bin/Debug/net*/Axiom.Core.Tests.dll | head -1)
# First only the question whether the clean-up after a command would find the right process. When it would not, the tests
# that really kill stay out: they could end every program of the user, this script's parents included.
limit 60 dotnet "$TESTS" -class Axiom.Core.Tests.MacSandboxProbeTests -showLiveOutput > "$OUT/probe.txt" 2>&1; PROBE=$?
cat "$OUT/probe.txt"
case $PART in
sandbox) WHICH="-class Axiom.Core.Tests.SandboxTests"; [ $PROBE = 0 ] || { echo "== PROBE FAILED: sandbox tests left out"; exit 1; } ;;
tests) WHICH="-class- Axiom.Core.Tests.SandboxTests" ;;
tests-not-*) WHICH="-class- Axiom.Core.Tests.SandboxTests -class- Axiom.Core.Tests.${PART#tests-not-}" ;;
tests-*.*) WHICH="-method Axiom.Core.Tests.${PART#tests-}" ;;
tests-*) WHICH="-class Axiom.Core.Tests.${PART#tests-}" ;;
app | details) WHICH="-method *.WriteModelsForUiRuns" ;;
esac
set -f; echo "== core tests"; limit 480 dotnet "$TESTS" $WHICH > "$OUT/core-tests.txt" 2>&1; echo "core tests ended with $?"; set +f
grep -E 'FAIL|Total:' "$OUT/core-tests.txt"
grep -qE 'Total: [1-9]' "$OUT/core-tests.txt" || { echo "FAIL no test ran to its end"; exit 1; }
case $PART in app | details) ;; *) exit 0 ;; esac ;;
esac
python3 scripts/limac/package.py --version 1.18.0.1 --test --dev-script $RUNTIME > "$OUT/packages.txt" 2>&1 || { tail -30 "$OUT/packages.txt"; exit 1; }
case $PART in download | cloud | details | more | handover) false ;; esac && python3 scripts/limac/package.py --version 1.18.0.2 --from 1.18.0.1 --test --dev-script $RUNTIME >> "$OUT/packages.txt" 2>&1
[ "$PART" != handover ] || python3 scripts/limac/package.py --version 1.19.0 --dev-script $RUNTIME >> "$OUT/packages.txt" 2>&1 # without --test: a finished version
cat "$OUT/packages.txt"

TOP=$(mktemp -d); TOP=$(cd "$TOP" && pwd -P)
for V in 1 2; do [ -e .out/Axiom-v1.18.0.$V-$RUNTIME.tar.gz ] || continue; mkdir "$TOP/v$V"; tar xzf .out/Axiom-v1.18.0.$V-$RUNTIME.tar.gz -C "$TOP/v$V"; done
{ codesign --verify --deep --strict --verbose=2 "$TOP/v1/Axiom.app"; codesign -dvvv -r- "$TOP/v1/Axiom.app"; spctl -a -vv "$TOP/v1/Axiom.app"; } > "$OUT/signature.txt" 2>&1; cat "$OUT/signature.txt"

python3 scripts/limac/fake_server.py 18080 > "$OUT/server.txt" 2>&1 &
sums() { (cd "$1" && find . -type f -exec shasum -a 256 {} + | sort -k2; find . -type f -perm +111 | sort); }

# start APP DATA SCRIPT: as the Finder would, then waits until it has closed and takes the pictures it asks for.
start() {
  open -n --env "AXIOM_DATA_DIR=$2" --env "AXIOM_DEV_SCRIPT=$3" --env "AXIOM_UPDATE_FEED=$FEED" ${FINAL:+--env "AXIOM_FINAL_FEED=$FINAL"} --env "AXIOM_MANAGED_GATEWAY_URL=$GATEWAY" --stdout "$2/output" --stderr "$2/output" "$1"
}
watch_until() { # DATA TEXT SECONDS
  n=0
  while [ $n -lt "$3" ] && ! grep -q "$2" "$1/dev.log" 2> /dev/null; do
    for WANT in "$OUT"/*.want "$1"/*.want; do [ -e "$WANT" ] && screencapture -x "${WANT%.want}" && rm "$WANT"; done
    sleep 1; n=$((n + 1))
  done
}

if [ "$PART" = app ]; then
DATA=$TOP/chat; mkdir "$DATA"; printf 'one\ntwo\n' > "$TOP/notes.md"
FEED=http://127.0.0.1:9/none
cat > "$TOP/chat.txt" <<END
wait 4000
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
background on
wait 1500
shot $OUT/4-menu-bar.png
background hide
wait 1500
shot $OUT/4-hidden.png
background back
wait 1000
background off
wait 300
END
echo "== chat"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/chat.txt"; watch_until "$DATA" "wait -> 300" 75; sleep 2
cat "$DATA/dev.log"; head -c 3000 "$DATA/output"
printf 'haskey\nwait 301\n' > "$TOP/again.txt"
echo "== the key after a restart"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/again.txt"; watch_until "$DATA" "wait -> 301" 30; tail -2 "$DATA/dev.log"
echo "files holding the key: $(grep -rl test-key-not-real "$DATA" | tr '\n' ' ')"
cp -r "$DATA/logs" "$OUT/chat-logs"; sleep 2

DATA=$TOP/tools; mkdir "$DATA"
cat > "$TOP/tools.txt" <<END
server http://127.0.0.1:18080/v1 test-model test-key-not-real-123
send What is 17 times 23? CALL calculate {"expression":"17*23"}
idle
last
send Run it. CALL run_python {"code":"import sys, platform; print(sum(range(5)), platform.system())"}
idle
last
websearch Fredville is the capital of Freedonia.
web on
send What is the capital of Freedonia? CALL web_search {"query":"capital of Freedonia"}
idle
last
meter
wait 1500
shot $OUT/5-tools.png
wait 302
END
echo "== chat tools"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/tools.txt"; watch_until "$DATA" "wait -> 302" 90; sleep 2; cat "$DATA/dev.log"

DATA=$TOP/local; mkdir "$DATA"
cat > "$TOP/local.txt" <<END
firstrun
wait 1500
shot $OUT/6-guide.png
press ChooseLocalButton
wait 5000
read CpuText
read RamText
read GpuText
shot $OUT/7-models.png
press CancelButton
mode cpu
import $MODELS/tiny-test.gguf
send Say hello
idle
last
import $MODELS/tiny-endless.gguf
send Go on for ever
wait 1500
stop
idle
notice
import $MODELS/tiny-test.gguf
send Say hello again
idle
last
shot $OUT/8-local.png
settings open
wait 1000
shot $OUT/9-inference.png
wait 303
END
echo "== local model on the processor"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/local.txt"; watch_until "$DATA" "wait -> 303" 100; sleep 2; cat "$DATA/dev.log"
printf 'mode gpu\nimport %s\nsend Say hello\nidle\nlast\nmode gpu\nwait 304\n' "$MODELS/tiny-test.gguf" > "$TOP/metal.txt"
echo "== local model with Metal"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/metal.txt"; watch_until "$DATA" "wait -> 304" 60; sleep 2; tail -7 "$DATA/dev.log"
cp -r "$DATA/logs" "$OUT/local-logs"

DATA=$TOP/pages; mkdir "$DATA"; WHERE=$TOP/project/demo
cat > "$TOP/pages.txt" <<END
server http://127.0.0.1:18080/v1 test-model test-key-not-real-123
compose @
wait 500
shot $OUT/10-mention.png
send @ProjectCanvas make a test page
idle
wait 3000
canvas state
shot $OUT/11-canvas.png
canvassave $OUT/page.pdf
send @ProjectCanvas RUNBROKEN page
idle
wait 5000
canvas state
canvasshow $PWD/scripts/limac/canvas-samples/three.html
wait 4000
shot $OUT/12-three.png
canvas close
page persona
persona type I like short answers.
persona save
shot $OUT/13-persona.png
settings Connectors
wait 700
shot $OUT/14-connectors.png
settings Profile
wait 700
shot $OUT/15-profile.png
settings close
page workplace
wait 2500
work folder $WHERE
work send Make a greeting page.\nCALL update_plan {"plan":[{"step":"Write the page","status":"in_progress"}]}\nCALL write_file {"path":"index.html","content":"<h1>Hello</h1>\u000a<p>One</p>\u000a"}\nCALL edit_file {"path":"index.html","old_string":"<p>One</p>","new_string":"<p>First</p>"}\nCALL read_file {"path":"../../secret.txt"}\nCALL run_command {"command":"echo hello"}\nCALL update_plan {"plan":[{"step":"Write the page","status":"completed"}]}
work until idle
wait 1500
work cards
work script document.querySelectorAll('details.steps summary').forEach(s => s.click()); 'ok'
wait 800
shot $OUT/16-workplace.png
work review Please keep the old wording.
shot $OUT/17-review.png
work send Run the script.\nCALL write_file {"path":"escape.sh","content":"cat \"\$HOME/axiom-outside.txt\" > stolen.txt\u000atouch \"\$HOME/axiom-escaped\"\u000aecho ran > ran.txt\u000a"}\nCALL run_command {"command":"sh escape.sh; echo made > made.txt; cat made.txt"}
work until idle
wait 1000
work cards
shot $OUT/17-commands.png
wait 305
END
echo "from outside the project" > "$HOME/axiom-outside.txt"; rm -f "$HOME/axiom-escaped"
echo "== Canvas, Persona, settings, Workplace"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/pages.txt"; watch_until "$DATA" "wait -> 305" 120; sleep 2; cat "$DATA/dev.log"
head -c 2000 "$DATA/output"; cat "$WHERE/index.html"; cp -r "$DATA/logs" "$OUT/pages-logs"
if [ "$(cat "$WHERE/made.txt")" = made ] && [ "$(cat "$WHERE/ran.txt")" = ran ]; then echo "PASS the agent's command worked in the project"; else echo "FAIL the agent's command did not work"; fi
if [ ! -s "$WHERE/stolen.txt" ] && [ ! -e "$HOME/axiom-escaped" ]; then echo "PASS its script got nothing from outside and left nothing there"; else echo "FAIL its script reached outside the project"; fi
rm -f "$HOME/axiom-outside.txt" "$HOME/axiom-escaped"
echo "files holding the key: $(grep -rl test-key-not-real "$DATA" | tr '\n' ' ')"

# Computer Use needs two permissions that only a person can give, so on a clean Mac it has to say so and stop. Where the
# runner has them, it opens TextEdit and types.
DATA=$TOP/desktop; mkdir "$DATA"
cat > "$TOP/desktop.txt" <<END
server http://127.0.0.1:18080/v1 test-vision test-key-not-real-123
page workplace
wait 1500
work compose @comp
shot $OUT/18-workplace-mention.png
work key Enter
work send @ComputerUse write a note\nACT {"type":"open","text":"TextEdit"}\nACT {"type":"type","text":"Milk and café"}\nACT {"type":"key","keys":"Alt+F4"}
wait 9000
shot $OUT/19-computer-use.png
work until idle
wait 500
shot $OUT/20-computer-use-done.png
work cards
wait 307
END
echo "== Computer Use"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/desktop.txt"; watch_until "$DATA" "wait -> 307" 100; sleep 2; cat "$DATA/dev.log"
head -c 2000 "$DATA/output"; cp -r "$DATA/logs" "$OUT/desktop-logs"; pkill -x TextEdit

# The same, started by this shell instead of the Finder: macOS then asks for the shell's permissions, which GitHub's Macs have.
pkill -f "$TOP/v1/Axiom.app"; sleep 2
DATA=$TOP/desktop2; mkdir "$DATA"; echo "Milk list" > "$TOP/list.txt"; open -a TextEdit "$TOP/list.txt"; sleep 3
cat > "$TOP/desktop2.txt" <<END
server http://127.0.0.1:18080/v1 test-vision test-key-not-real-123
page workplace
wait 1500
work send @ComputerUse write a note\nACT {"type":"open","text":"TextEdit"}\nACT {"type":"click","x":400,"y":300}\nACT {"type":"type","text":"Milk and café"}\nACT {"type":"key","keys":"Alt+F4"}
$(for N in 1 2 3 4 5 6; do printf 'wait 2500\nshot %s\n' "$OUT/21-allowed-$N.png"; done)
work until idle
wait 500
shot $OUT/22-allowed-done.png
work cards
wait 309
END
echo "== Computer Use, allowed"
AXIOM_DEV_SHOW_OVERLAYS=1 AXIOM_DATA_DIR=$DATA AXIOM_DEV_SCRIPT=$TOP/desktop2.txt AXIOM_UPDATE_FEED=$FEED "$TOP/v1/Axiom.app/Contents/MacOS/Axiom" > "$DATA/output" 2>&1 &
watch_until "$DATA" "wait -> 309" 100; sleep 2; cat "$DATA/dev.log"
head -c 2000 "$DATA/output"; cp -r "$DATA/logs" "$OUT/desktop2-logs"
osascript -e 'tell application "TextEdit" to get text of documents' 2>&1 | head -5; pkill -x TextEdit

fi
if [ "$PART" = details ]; then
# The small things a user clicks: menus, search, branches, quotes, questions, goals, files and themes.
FEED=http://127.0.0.1:9/none
DATA=$TOP/details; mkdir "$DATA"
cat > "$TOP/chat-details.txt" <<END
wait 4000
server http://127.0.0.1:18080/v1 test-model test-key-not-real-123
wait 800
send First question about boats
idle
wait 600
status
new
send Second question about trains
idle
action regenerate 1
wait 1500
idle
branch 0
wait 500
shot $OUT/1-branches.png
new
send Third question about planes
idle
row ChatList 1 pin
row ChatList 0 menu
shot $OUT/2-row-menu.png
wait 200
menu ModelButton
wait 500
shot $OUT/3-models.png
row ChatList 0 rename
wait 700
shot $OUT/4-rename.png
type - Trains and more trains
answer Rename
wait 500
search trains
wait 1500
shot $OUT/5-search.png
found trains
search
shortcut ShowShortcuts
wait 900
shot $OUT/6-shortcuts.png
shortcut ShowShortcuts
wait 500
copy some copied words
paste
wait 800
compose
capability skills
shot $OUT/7-skills.png
capability plugins
shot $OUT/8-plugins.png
page persona
wait 900
shot $OUT/9-persona.png
page chat
theme nord
wait 700
shot $OUT/10-light.png
theme axiom-dark
settings General
background look
background on
wait 500
shot $OUT/11-general.png
settings close
background hide
wait 1500
shot $OUT/12-hidden.png
background back
wait 1500
background look
background off
wait 308
END
echo "== Chat details"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/chat-details.txt"; watch_until "$DATA" "wait -> 308" 120; sleep 2; cat "$DATA/dev.log"
head -c 6000 "$DATA/output"; cp -r "$DATA/logs" "$OUT/details-logs"
grep -q "wait -> 308" "$DATA/dev.log" || echo "FAIL the Chat details stopped half-way"

WHERE=$TOP/project/details
cat > "$TOP/work-details.txt" <<END
wait 2500
page workplace
wait 2500
work folder $WHERE
work send Make a page.\nCALL write_file {"path":"index.html","content":"<h1>Hello canvas</h1>"}\nCALL write_file {"path":"sum.py","content":"print(sum(range(5)))"}
work until idle
wait 1500
work canvas state
work canvas open index.html
shot $OUT/20-canvas.png
work canvas open sum.py
work canvas run
shot $OUT/21-run.png
work canvas toggle
work script [...document.querySelectorAll('article')].pop().dispatchEvent(new MouseEvent('contextmenu', {bubbles:true, clientX:300, clientY:200})); document.querySelector('#menu').innerText
wait 400
shot $OUT/22-right-click.png
work script document.querySelectorAll('#menu button')[1].click(); 'attach'
wait 600
shot $OUT/23-quote.png
work send What does it mean?
work until idle
work cards
copy some copied words
work paste
work input
work compose
work tap ModelButton
wait 500
shot $OUT/24-models.png
work panel Context
shot $OUT/25-context.png
work panel Diff
shot $OUT/26-diff.png
work panel Diff
work send Which look?\nCALL ask_user {"questions":[{"header":"Style","question":"Which look should the page have?","options":[{"label":"Dark"},{"label":"Light"}]},{"header":"Parts","question":"Which parts do you want?","multiSelect":true,"options":[{"label":"Header"},{"label":"Footer"}]}]}
work until question
wait 500
work key D2
work question
work key NumPad1
wait 300
shot $OUT/27-question.png
work tap QuestionNext
work until idle
work cards
work mode ManualReview
work new
work send Change the page.\nCALL read_file {"path":"index.html"}\nCALL edit_file {"path":"index.html","old_string":"Hello canvas","new_string":"Hello again"}
work until approval
wait 500
shot $OUT/28-approval.png
work tap ApproveButton
work until idle
work script [...document.querySelectorAll('button')].filter(b => b.textContent.startsWith('Undo')).pop()?.click(); 'undo'
wait 2500
work cards
work mode AutoReview
work script document.querySelector('.message.user [data-action=rewind]').click(); 'menu'
wait 500
shot $OUT/29-rewind.png
work script document.querySelector('#menu button').click(); 'rewind'
wait 1500
dialog
answer Rewind
wait 1500
work input
work compose
work new
work send /goal write a greeting file, done when hello.txt exists
wait 1200
shot $OUT/30-goal.png
work until idle
wait 6000
work goal
work tap GoalRemove
work knowledge $WHERE/index.html $WHERE/sum.py
wait 3000
shot $OUT/31-knowledge.png
work knowledge close
work compact
work list
wait 309
END
echo "== Workplace details"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/work-details.txt"; watch_until "$DATA" "wait -> 309" 170; sleep 2; cat "$DATA/dev.log"
grep -q "wait -> 309" "$DATA/dev.log" || echo "FAIL the Workplace details stopped half-way"

DATA=$TOP/long; mkdir "$DATA"
{ echo "wait 2500"; echo "mode cpu"; echo "import $MODELS/tiny-test.gguf"
  for N in $(seq 1 50); do echo "send $N The harbour ferry carries passengers between island villages every morning, and the harbour ferry captain greets passengers from the island villages again in the evening."; echo idle; [ $((N % 5)) = 0 ] && echo meter; done
  echo "script window.scrollTo(0, document.body.scrollHeight)"; echo "wait 500"; echo "shot $OUT/40-long-chat.png"; echo "wait 310"; } > "$TOP/long.txt"
echo "== a long chat with a local model"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/long.txt"; watch_until "$DATA" "wait -> 310" 150; sleep 2; grep "meter\|import\|FAILED\|wait" "$DATA/dev.log"
cp -r "$DATA/logs" "$OUT/long-logs"

fi
if [ "$PART" = more ]; then
# What the other parts leave out: the agent's own browser, its pictures and pens, speaking to it while it works, stopping
# it, failures, the log, feedback, the tool line, a restart, and deleting everything.
FEED=http://127.0.0.1:9/none
DATA=$TOP/more; mkdir "$DATA"; WHERE=$TOP/project/more
cat > "$TOP/more.txt" <<END
wait 3000
server http://127.0.0.1:18080/v1 llava-test test-key-not-real-123
new
new
status
websearch The ferry leaves at nine.
web on
send When does the ferry leave?
wait 3000
activity
shot $OUT/50-activity.png
idle
web off
page workplace
wait 2000
work folder $WHERE
work send Make a counter page and try it.\nCALL write_file {"path":"index.html","content":"<!doctype html><title>Counter</title><style>body{font:28px sans-serif;margin:60px;background:#eef}button{font-size:26px;padding:12px 30px}</style><h1>Counter</h1><p id=n>0</p><button onclick=\"n.textContent=Number(n.textContent)+1\">Add one</button> <input placeholder=Name>\u000a"}\nCALL browser_control {"action":"open","url":"$WHERE/index.html"}\nCALL browser_control {"action":"click","target_id":"b1"}\nCALL browser_control {"action":"fill","target_id":"b2","text":"Ada"}\nCALL take_screenshot {}\nCALL browser_control {"action":"open","url":"/etc/passwd"}
work until idle
work cards
shot $OUT/51-browser.png
work viewer
work draw
shot $OUT/52-pens.png
work undo
work redo
work done
shot $OUT/53-marked.png
work new
work send LONG text please
wait 1500
work send Also mention the harbour.
wait 700
shot $OUT/54-during.png
work until idle
work cards
work new
work send LONG text please
wait 1500
work tap StopButton
work until idle
work cards
shot $OUT/55-stopped.png
work new
work send Say NOCREDIT now
work until idle
wait 800
work cards
shot $OUT/56-failure.png
work tap LogButton
wait 800
shot $OUT/57-log.png
work tap LogButton
page chat
settings General
wait 900
show General ProfilePath
tap General FeedbackButton
wait 800
type MessageInput The sidebar flickers when I scroll. My key is sk-or-v1-$(printf 0123456789abcdef%.0s 1 2)
answer See exactly what will be sent
wait 500
shot $OUT/58-feedback.png
answer Cancel
wait 500
settings close
status
wait 311
END
echo "== the rest, on a Mac"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/more.txt"; watch_until "$DATA" "wait -> 311" 200; sleep 2; cat "$DATA/dev.log"
grep -q "wait -> 311" "$DATA/dev.log" || echo "FAIL the script stopped half-way"
head -c 3000 "$DATA/output"; cp -r "$DATA/logs" "$OUT/more-logs"
# Which program made macOS ask whether Axiom may find devices on the local network, and how.
sudo -n log show --last 6m --info --debug --predicate 'eventMessage CONTAINS[c] "local network" OR eventMessage CONTAINS[c] "LocalNetwork" OR process == "nehelper" OR (process == "mDNSResponder" AND eventMessage CONTAINS[c] "START")' > "$OUT/network-log.txt" 2>&1; wc -l "$OUT/network-log.txt"

pkill -f "$TOP/v1/Axiom.app"; sleep 3; mv "$DATA/dev.log" "$DATA/dev1.log"
cat > "$TOP/again.txt" <<END
wait 3000
status
page workplace
wait 1500
work list
shot $OUT/59-restarted.png
page chat
settings General
wait 900
tap General ResetButton
wait 800
dialog
answer Yes
wait 312
END
echo "== after a restart, then reset"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/again.txt"; watch_until "$DATA" "wait -> 312" 40; sleep 6; cat "$DATA/dev.log" 2> /dev/null
echo "still running: $(pgrep -f "$TOP/v1/Axiom.app" | wc -l)"; echo "left in the folder:"; find "$DATA" -type f | head -20
fi
if [ "$PART" = cloud ]; then
# Everything here goes to the fake server on this machine. No real account, trial or payment.
DATA=$TOP/cloud; mkdir "$DATA"; FEED=http://127.0.0.1:9/none GATEWAY=http://127.0.0.1:18080/v1
cat > "$TOP/cloud.txt" <<END
wait 2500
settings Cloud
wait 700
shot $OUT/1-signed-out.png
fill Cloud EmailBox test@example.com
tap Cloud SendCodeButton
wait 1000
show Cloud Message
fill Cloud CodeBox 000000
tap Cloud ConfirmButton
wait 1000
show Cloud Message
fill Cloud CodeBox 123456
tap Cloud ConfirmButton
wait 1500
show Cloud SubscriptionText
shot $OUT/2-signed-in.png
tap Cloud SubscribeButton
wait 1000
show Cloud Message
tap Cloud TrialButton
wait 1500
show Cloud SubscriptionText
shot $OUT/3-trial.png
settings close
send Hello from the trial
idle
last
settings Usage
wait 1000
show Usage SessionPercent
show Usage SessionReset
show Usage WeekPercent
show Usage Footer
shot $OUT/4-usage.png
settings close
wait 309
END
printf 'wait 2500\nsettings Cloud\nwait 1000\nshow Cloud SubscriptionText\nshot %s\ntap Cloud SignOutButton\nwait 1000\nshow Cloud Message\nshot %s\nwait 310\n' "$OUT/5-after-restart.png" "$OUT/6-signed-out-again.png" > "$TOP/cloud2.txt"
echo "== Axiom Cloud"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/cloud.txt"; watch_until "$DATA" "wait -> 309" 90; sleep 3; cat "$DATA/dev.log"
echo "files holding the session: $(grep -rl ffffffffffffffffffffffffffffffff "$DATA" | tr '\n' ' ')"
echo "== after a restart"; rm "$DATA/dev.log"; start "$TOP/v1/Axiom.app" "$DATA" "$TOP/cloud2.txt"; watch_until "$DATA" "wait -> 310" 45; cat "$DATA/dev.log"
head -c 2000 "$DATA/output"; grep GATEWAY "$OUT/server.txt"
fi
update() { # NAME FAULTS
  PORT=$((PORT + 1)); echo "== update: $1"; WORK=$TOP/$1; mkdir -p "$WORK/apps" "$WORK/data" "$WORK/releases"
  cp -R "$TOP/v1/Axiom.app" "$WORK/apps/"; echo "$2" > "$WORK/releases/faults"
  if [ "$1" = broken ]; then
    cp -R "$TOP/v2/Axiom.app" "$WORK/"; (cd "$WORK" && cp /usr/bin/false Axiom.app/Contents/MacOS/Axiom
      sed -i '' 's/^# version .*/# version 1.18.0.3/' Axiom.app/Contents/Resources/AXIOM_UPDATE_MANIFEST.txt
      codesign --force -s - Axiom.app; tar czf releases/Axiom-v1.18.0.3-$RUNTIME.tar.gz Axiom.app)
  elif [ "$1" = final ]; then mkdir "$WORK/releases/final"; cp .out/Axiom-v1.19.0-$RUNTIME* "$WORK/releases/final/"
  else cp .out/Axiom-v1.18.0.2-$RUNTIME* "$WORK/releases/"; fi
  python3 scripts/limac/fake_releases.py $PORT "$WORK/releases" > "$OUT/$1-server.txt" 2>&1 &
  SERVER=$!; FEED=http://127.0.0.1:$PORT/releases FINAL=; [ "$1" != final ] || FINAL=http://127.0.0.1:$PORT/final
  printf 'version\nsaveserver http://127.0.0.1:18080/v1 test-model test-key-not-real-123\nwait 1500\nnext %s\nupdate\nversion\n' "$WORK/second" > "$WORK/first"
  printf 'version\nedition\nwait 1500\nstatus\nhaskey\nwait 17000\n' > "$WORK/second"
  start "$WORK/apps/Axiom.app" "$WORK/data" "$WORK/first"; watch_until "$WORK/data" "haskey ->" "$3"; sleep 1
  screencapture -x "$OUT/update-$1.png"; watch_until "$WORK/data" "wait -> 17000" 30
  cat "$WORK/data/dev.log" "$WORK/data/Updates/swap/log"; sleep 2; kill $SERVER
  sums "$WORK/apps/Axiom.app" > "$WORK/now"
  for V in 1 2; do [ -d "$TOP/v$V" ] || continue; sums "$TOP/v$V/Axiom.app" > "$WORK/v$V"; cmp -s "$WORK/v$V" "$WORK/now" && echo "exactly version 1.18.0.$V"; done
  if [ "$1" = final ]; then mkdir "$WORK/last"; tar xzf .out/Axiom-v1.19.0-$RUNTIME.tar.gz -C "$WORK/last"; sums "$WORK/last/Axiom.app" | cmp -s - "$WORK/now" && echo "PASS exactly version 1.19.0" || echo "FAIL not version 1.19.0"; fi
  codesign --verify --deep --strict "$WORK/apps/Axiom.app" && echo "signature valid"
  ls -A "$WORK/apps"; echo "attributes: $(xattr -lr "$WORK/apps/Axiom.app" | cut -d: -f2 | sort | uniq -c | tr '\n' ' ')"
  cp -r "$WORK/data/logs" "$OUT/$1-logs"
}
if [ "$PART" = handover ]; then PORT=18200; update final "" 90; fi
if [ "$PART" = install ]; then
# The Canvas attack test, as canvas-attack/run.sh does it on Linux: "full" must count nothing. The -lan runs aim at this
# machine's own network address, because macOS may treat 127.0.0.1 apart from every other address, and at names that are
# only ever looked up: a look-up can carry data out too.
LAN=$(ipconfig getifaddr en0 || ipconfig getifaddr en1 || echo 127.0.0.1)
for RUNMODE in none page guard full none-lan full-lan; do
  MODE=${RUNMODE%-lan}; ADDRESS=127.0.0.1; [ "$MODE" = "$RUNMODE" ] || ADDRESS=$LAN
  RUN=$TOP/attack-$RUNMODE; mkdir "$RUN"; cp scripts/limac/canvas-attack/attack.html "$RUN/attack.html"
  NAMES="<link rel=\"dns-prefetch\" href=\"//axiom-dns-$RUNMODE.example.com\"><link rel=\"preconnect\" href=\"http://axiom-connect-$RUNMODE.example.com/\">"
  sed -i '' -e "s/127\.0\.0\.1/$ADDRESS/g" -e "s|<title>attack</title>|&$NAMES|" "$RUN/attack.html"
  sudo -n tcpdump -i any -l -n 'port 53 or port 5353 or port 853' > "$RUN/dns.log" 2> "$RUN/dns.err" & DNS=$!
  case $MODE in none|guard) sed -i '' "/attempt('print'/d" "$RUN/attack.html" ;; esac
  printf 'canvasraw %s %s\nwait 306\n' "$MODE" "$RUN/attack.html" > "$RUN/attack.txt"
  python3 scripts/limac/canvas-attack/listener.py 18099 "$ADDRESS" > "$RUN/listener.log" 2>&1 & LISTENER=$!
  sleep 1; dscacheutil -q host -a name "axiom-control-$RUNMODE.example.com" > /dev/null # must show up, or the log proves nothing
  start "$TOP/v1/Axiom.app" "$RUN" "$RUN/attack.txt"; watch_until "$RUN" "wait -> 306" 70; sleep 2; kill $LISTENER; sudo -n pkill -x tcpdump; wait $DNS 2> /dev/null
  RAN="INVALID: the page did not report"
  grep -q 'canvasraw -> .*"location-file":.*"still-here":"yes"' "$RUN/dev.log" && RAN="page scripts ran to the end"
  grep -q '^LISTENING' "$RUN/listener.log" || RAN="INVALID: the listener did not start"
  echo "== attack $RUNMODE: $(grep -c '^TCP\|^UDP' "$RUN/listener.log") arrivals at the listener; $RAN"
  grep '^TCP\|^UDP' "$RUN/listener.log" | sort | uniq -c
  echo "names looked up: $(grep -o "axiom-[a-z]*-$RUNMODE.example.com" "$RUN/dns.log" | sort -u | tr '\n' ' '); lines in the log: $(wc -l < "$RUN/dns.log"); $(tail -1 "$RUN/dns.err")"
  grep -h "canvasraw\|APP MESSAGE\|FAILED\|diag" "$RUN/dev.log" "$RUN/output" | sed 's/^DEV //' | sort -u | cut -c1-3000
  cp "$RUN/attack.html.png" "$OUT/attack-$RUNMODE.png" 2> /dev/null
done

PORT=18100
update delta "" 75
update full nodelta 75
update broken "" 150
fi

if [ "$PART" = download ]; then
# As a person installs it: downloaded, unpacked by the Finder's own tool, refused by macOS once, allowed in Privacy &
# Security, moved to Applications. Only the clicks are left out: the marks they leave on the app are set here. 0083 is a
# fresh download, 0x40 is "Open Anyway", 0x100 is "moved in Finder", without which macOS runs it from a temporary place.
echo "== downloaded copy"; WORK=$TOP/download; mkdir -p "$WORK/data" "$WORK/data2"; FEED=http://127.0.0.1:9/none
cp .out/Axiom-v1.18.0.1-$RUNTIME.tar.gz "$WORK/"
xattr -w com.apple.quarantine "0083;$(printf %x "$(date +%s)");Safari;$(uuidgen)" "$WORK/Axiom-v1.18.0.1-$RUNTIME.tar.gz"
open -g "$WORK/Axiom-v1.18.0.1-$RUNTIME.tar.gz"
n=0; while [ $n -lt 40 ] && ! { [ -d "$WORK/Axiom.app" ] && ! pgrep -x "Archive Utility" > /dev/null; }; do sleep 1; n=$((n + 1)); [ $n = 20 ] && pkill -x "Archive Utility"; done
ls "$WORK"; APP=/Applications/Axiom.app; mv "$WORK/Axiom.app" "$APP"; echo "mark: $(xattr -p com.apple.quarantine "$APP")"; codesign --verify --deep --strict "$APP" && echo "signature valid"
mark() { find "$APP" -exec sh -c 'for F; do Q=$(xattr -p com.apple.quarantine "$F" 2> /dev/null) && xattr -w com.apple.quarantine "'"$1"';${Q#*;}" "$F"; done' _ {} +; }
printf 'version\nstatus\nwait 308\n' > "$WORK/script"
# "open" itself waits until somebody answers the message that macOS shows, so it runs beside this script.
start "$APP" "$WORK/data" "$WORK/script" & watch_until "$WORK/data" "wait -> 308" 20
[ -e "$WORK/data/dev.log" ] && echo "STARTED WITHOUT PERMISSION" || echo "refused by macOS until it is allowed"
screencapture -x "$OUT/21-refused.png"; pkill -x CoreServicesUIAgent; pkill -x open; sleep 2
mark 00c3; start "$APP" "$WORK/data" "$WORK/script" & sleep 1; watch_until "$WORK/data" "wait -> 308" 45; screencapture -x "$OUT/22-allowed.png"; echo "mark: $(xattr -p com.apple.quarantine "$APP")"
echo "allowed, not moved in Finder:"; cat "$WORK/data/dev.log"; ps -axo command | grep -m1 "[A]xiom.app/Contents/MacOS/Axiom"; sleep 2; pkill -x Axiom; pkill -x open; sleep 2
mark 01c3; start "$APP" "$WORK/data2" "$WORK/script" & sleep 1; watch_until "$WORK/data2" "wait -> 308" 45
echo "allowed and moved:"; cat "$WORK/data2/dev.log"; cp -r "$WORK/data2/logs" "$OUT/download-logs"
fi
ls ~/Library/Logs/DiagnosticReports 2> /dev/null | grep -i axiom; cp ~/Library/Logs/DiagnosticReports/Axiom* "$OUT/" 2> /dev/null
kill %1 2> /dev/null; exit 0
