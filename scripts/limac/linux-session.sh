#!/bin/sh
# The part of linux-test.sh that runs as an ordinary user.
#   linux-session.sh tests|gnome|kde|x11 OUTDIR            every step of a part
#   linux-session.sh computer-gnome|computer-kde OUTDIR    Computer Use alone, live, at scale 100
#   linux-session.sh package-gnome OUTDIR                  a published package, installed and used as a person does
#   linux-session.sh one tests|gnome|kde|x11 OUTDIR SCALE  inside one message bus: a desktop at one scale
PART=$1 OUT=$2
[ "$1" = one ] && { PART=$2 OUT=$3 SCALE=$4; }
COMPUTER= # computer-gnome and computer-kde: that desktop, with the live Computer Use run in place of the app.
PACKAGE= # package-gnome: that desktop, with the published package PUBLISHED and its update to PUBLISHED_NEXT.
case $PART in computer-*) COMPUTER=1 PART=${PART#computer-} ;; package-*) PACKAGE=1 PART=${PART#package-} ;; esac
HERE=$(cd "$(dirname "$0")" && pwd); REPO=$(cd "$HERE/../.." && pwd)
export DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1
report() { echo "$1 $2: $3" | tee -a "$OUT/report.txt"; } # PASS|FAIL|SKIP|INFO name detail
KEY=test-key-not-real-123
MODEL=http://127.0.0.1:18080/v1
PHRASE="The weather today is sunny and warm."

# ── Core tests ─────────────────────────────────────────────────────────
core_tests() {
  TESTS=$REPO/.cache/tests-linux
  [ -e "$TESTS/Axiom.Core.Tests" ] || { report FAIL core-tests "the published tests are not there"; return; }
  chmod +x "$TESTS/Axiom.Core.Tests"
  # A recording for the speech engine's test, made by a speech synthesiser, not by a person.
  espeak-ng -w "$HOME/spoken.wav" "The quick brown fox jumps over the lazy dog." && python3 "$HERE/linux-desktop.py" resample "$HOME/spoken.wav" "$HOME/spoken16.wav" &&
    export AXIOM_SPEECH_WAV="$HOME/spoken16.wav"
  tar xzf "$REPO"/.out/Axiom-v1.18.0.1-linux-x64.tar.gz -C "$HOME" Axiom/Assets/SpeechModels && export AXIOM_SPEECH_MODELS="$HOME/Axiom/Assets/SpeechModels"
  printf '\n' | gnome-keyring-daemon --unlock --components=secrets > /dev/null 2>&1
  timeout 600 "$TESTS/Axiom.Core.Tests" > "$OUT/core-tests.txt" 2>&1; CODE=$?
  SUMMARY=$(grep -E 'Total: ' "$OUT/core-tests.txt" | tail -1 | tr -s ' ')
  if [ $CODE = 0 ]; then report PASS core-tests "as user $(id -u): $SUMMARY"; else report FAIL core-tests "exit $CODE as user $(id -u): $SUMMARY"; fi
  grep -E '\[FAIL\]' "$OUT/core-tests.txt" | head -40
}

# ── The desktop ────────────────────────────────────────────────────────
start_kwin() { # Sets COMPOSITOR, WAYLAND_DISPLAY, DISPLAY and XAUTHORITY.
  rm -f "$LOG/xenv"; unset DISPLAY XAUTHORITY WAYLAND_DISPLAY
  # The live Computer Use run needs OpenGL compositing (KWin shares no screen without it), which KWin does on its own
  # virtual screen with a graphics device, and not inside a screenless X server.
  if [ -z "$NO_PICTURES$COMPUTER" ]; then
    # Fedora's Qt logs to the journal, which is not there: the reason for not starting would be lost.
    QT_FORCE_STDERR_LOGGING=1 kwin_wayland --x11-display $KDE_SCREEN --socket wayland-test --width 1920 --height 1080 --xwayland --no-lockscreen "$HOME/xenv.sh" \
      >> "$LOG/compositor.txt" 2>&1 & COMPOSITOR=$!
    wait_for "[ -s $LOG/xenv ] || ! kill -0 $COMPOSITOR" 40
  fi
  if [ ! -s "$LOG/xenv" ]; then
    if [ -z "$NO_PICTURES$COMPUTER" ]; then
      # KWin 6.8 wants DRI3 1.2 of the X server it draws into, which a screen without a graphics card does not have.
      NO_PICTURES=$(grep -m1 -E 'DRI3|kwin_x11|X11 ' "$LOG/compositor.txt" | cut -c1-200)
      NO_PICTURES=${NO_PICTURES:-KWin did not start inside the X screen and did not say why}
      report INFO "$SCALE/kwin" "no pictures: $NO_PICTURES"
      kill $COMPOSITOR 2> /dev/null; wait $COMPOSITOR 2> /dev/null; rm -f "$XDG_RUNTIME_DIR"/wayland-test*
    fi
    QT_FORCE_STDERR_LOGGING=1 kwin_wayland --virtual --socket wayland-test --width 1920 --height 1080 --xwayland --no-lockscreen "$HOME/xenv.sh" \
      >> "$LOG/compositor.txt" 2>&1 & COMPOSITOR=$!
    wait_for "[ -s $LOG/xenv ]" 40
  fi
  export WAYLAND_DISPLAY=wayland-test
  # shellcheck disable=SC2046
  [ -s "$LOG/xenv" ] && export $(cat "$LOG/xenv")
  dbus-update-activation-environment --all > /dev/null 2>&1
}

start_compositor() { # Sets WAYLAND_DISPLAY, DISPLAY and XAUTHORITY.
  FACTOR=$(awk "BEGIN { print $SCALE / 100 }")
  case $PART in
  gnome)
    gsettings set org.gnome.shell welcome-dialog-last-shown-version '9999'
    gsettings set org.gnome.desktop.notifications show-banners true
    # Fractional scaling only for the fractional scale: the setting stays from one start to the next.
    if [ "$SCALE" = 125 ]; then gsettings set org.gnome.mutter experimental-features "['scale-monitor-framebuffer']"
    else gsettings reset org.gnome.mutter experimental-features; fi
    # There is no display manager here, and GNOME's one-time note about that would stand in front of Axiom's notification.
    mkdir -p "$HOME/.local/share/gnome-shell"; : > "$HOME/.local/share/gnome-shell/lock-warning-shown"
    EXTENSIONS=$(ls /usr/share/gnome-shell/extensions 2> /dev/null | grep -i appindicator | head -1)
    [ -n "$EXTENSIONS" ] && gsettings set org.gnome.shell enabled-extensions "['$EXTENSIONS']"
    report INFO "$SCALE/tray-extension" "${EXTENSIONS:-none}"
    for FLAGS in "--headless --wayland --unsafe-mode" "--headless --unsafe-mode" "--headless"; do
      # shellcheck disable=SC2086
      gnome-shell $FLAGS --wayland-display=wayland-test --virtual-monitor 1920x1080 > "$LOG/compositor.txt" 2>&1 & COMPOSITOR=$!
      wait_for "[ -S $XDG_RUNTIME_DIR/wayland-test ]" 40 && kill -0 $COMPOSITOR 2> /dev/null && break
      kill $COMPOSITOR 2> /dev/null; sleep 2; report INFO "$SCALE/gnome-shell" "did not start with $FLAGS: $(tail -2 "$LOG/compositor.txt" | tr '\n' ' ')"
    done
    export WAYLAND_DISPLAY=wayland-test
    wait_for "gdbus introspect --session --dest org.gnome.Mutter.DisplayConfig --object-path /org/gnome/Mutter/DisplayConfig" 30
    wait_for "ls /tmp/.X11-unix/X*" 20
    export DISPLAY=":$(ls /tmp/.X11-unix | sed -n 's/^X//p' | head -1)"
    export XAUTHORITY="$(ls "$XDG_RUNTIME_DIR"/.mutter-Xwaylandauth.* 2> /dev/null | head -1)"
    sleep 3
    # A seat without a screen has no keyboard, and without one no program may use the Wayland clipboard.
    python3 "$HERE/linux-desktop.py" keyboard > "$LOG/keyboard.txt" 2>&1 &
    [ "$SCALE" = 100 ] || python3 "$HERE/linux-desktop.py" scale "$FACTOR" > "$LOG/scale.txt" 2>&1
    for DAEMON in /usr/libexec/gsd-xsettings /usr/lib/gnome-settings-daemon/gsd-xsettings; do # Tells X11 programs the scale.
      [ -x $DAEMON ] && { $DAEMON > "$LOG/gsd-xsettings.txt" 2>&1 & break; }
    done
    hide_overview ;;
  kde)
    mkdir -p "$HOME/.config"
    printf '[Wallet]\nEnabled=true\nFirst Use=false\n[org.freedesktop.secrets]\napiEnabled=true\n' > "$HOME/.config/kwalletrc"
    printf '#!/bin/sh\nenv | grep -E "^(DISPLAY|XAUTHORITY)=" > %s\nsleep 100000\n' "$LOG/xenv" > "$HOME/xenv.sh"; chmod +x "$HOME/xenv.sh"
    export KWIN_WAYLAND_NO_PERMISSION_CHECKS=1
    # KWin's screenshot service needs a graphics card. So KWin draws into a window that fills a virtual X screen, and the
    # pictures are taken of that screen.
    if [ -n "$COMPUTER" ]; then
      unset KDE_SCREEN
      export KWIN_SCREENSHOT_NO_PERMISSION_CHECKS=1 # The pictures of the dialog come from KWin itself.
    else
      export KDE_SCREEN=:90
      Xvfb $KDE_SCREEN -screen 0 1920x1080x24 -noreset > "$LOG/xvfb.txt" 2>&1 &
      wait_for "xdpyinfo -display $KDE_SCREEN" 20
    fi
    start_kwin
    if [ "$SCALE" != 100 ]; then
      # As the user would in System Settings, and then signs in again: KWin gives X11 windows wrong sizes until then.
      OUTPUT=$(KSCREEN_BACKEND_INPROCESS=1 timeout 20 kscreen-doctor -o 2>&1 | sed 's/\x1b\[[0-9;]*m//g' | awk '$1 == "Output:" { print $3; exit }')
      KSCREEN_BACKEND_INPROCESS=1 timeout 20 kscreen-doctor "output.$OUTPUT.scale.$FACTOR" > "$LOG/scale.txt" 2>&1
      echo "scale asked $FACTOR for output $OUTPUT: $?" >> "$LOG/scale.txt"
      sleep 3
      kill $COMPOSITOR; wait $COMPOSITOR 2> /dev/null; pkill -u "$(id -u)" Xwayland; sleep 2
      rm -f "$XDG_RUNTIME_DIR"/wayland-test*
      start_kwin
    fi ;;
  x11)
    Xvfb :99 -screen 0 1920x1080x24 -noreset > "$LOG/compositor.txt" 2>&1 & COMPOSITOR=$!
    export DISPLAY=:99; wait_for "xdpyinfo" 20
    # -noreset above: without it the server forgets the scale again when xrdb, its only program, leaves.
    echo "Xft.dpi: $((96 * SCALE / 100))" | xrdb -nocpp -merge # no C preprocessor here
    openbox > "$LOG/openbox.txt" 2>&1 & ;;
  esac
  kill -0 $COMPOSITOR 2> /dev/null
}

hide_overview() { # GNOME starts in the Activities overview.
  [ "$PART" = gnome ] && gdbus call --session --dest org.gnome.Shell --object-path /org/gnome/Shell --method org.gnome.Shell.Eval 'Main.overview.hide()' > /dev/null 2>&1
}

wait_for() { N=0; while [ $N -lt "$2" ]; do sh -c "$1" > /dev/null 2>&1 && return 0; sleep 1; N=$((N + 1)); done; return 1; }

services() {
  dbus-update-activation-environment --all > /dev/null 2>&1
  case $PART in
  kde)
    open_wallet # First, as at sign-in: the login module starts it before the desktop.
    for D in kded6 kded5; do command -v $D > /dev/null && { $D > "$LOG/kded.txt" 2>&1 & break; }; done
    command -v kcminit > /dev/null && { timeout 20 kcminit > "$LOG/kcminit.txt" 2>&1 & }
    plasmashell > "$LOG/plasmashell.txt" 2>&1 & # The real panel, tray and notifications.
    sleep 8
    probe_wallet ;;
  *)
    printf '\n' | gnome-keyring-daemon --unlock --components=secrets > /dev/null 2>&1; report INFO "$SCALE/keyring" "gnome-keyring, unlocked" ;;
  esac
  [ "$PART" = x11 ] && ! command -v notify-send > /dev/null && report INFO "$SCALE/notify" "no notify-send"
  # Sound without a sound card: what is played into "speak" arrives at the default microphone.
  pipewire > "$LOG/pipewire.txt" 2>&1 & sleep 1
  wireplumber > "$LOG/wireplumber.txt" 2>&1 & sleep 1
  pipewire-pulse > "$LOG/pipewire-pulse.txt" 2>&1 &
  wait_for "pactl info" 15
  pactl load-module module-null-sink sink_name=speak > /dev/null 2>&1
  pactl load-module module-remap-source source_name=virtmic master=speak.monitor > /dev/null 2>&1
  pactl set-default-source virtmic > /dev/null 2>&1
  { pactl info; pactl list short sources; } > "$LOG/sound.txt" 2>&1
  # A signed-in desktop has its file portal running before any app asks for it, started after the session's variables
  # were set. One that something here started earlier did not have them, so it is replaced, and its own log is kept.
  pkill -u "$(id -u)" -f xdg-desktop-portal; sleep 1
  # The backends too, so that what they say is kept and not lost with the message bus's own output.
  : > "$LOG/portal.txt"
  for BACKEND in /usr/libexec/xdg-desktop-portal-$PART /usr/lib/*/libexec/xdg-desktop-portal-$PART /usr/lib/xdg-desktop-portal-$PART /usr/libexec/xdg-desktop-portal-gtk /usr/lib/xdg-desktop-portal-gtk; do
    [ -x "$BACKEND" ] && QT_FORCE_STDERR_LOGGING=1 QT_LOGGING_RULES='xdp-kde*=true' G_MESSAGES_DEBUG=all "$BACKEND" >> "$LOG/portal.txt" 2>&1 &
  done
  sleep 2
  for DAEMON in /usr/libexec/xdg-desktop-portal /usr/lib/xdg-desktop-portal; do
    [ -x $DAEMON ] && { $DAEMON -v -r > "$LOG/portal-daemon.txt" 2>&1 & break; }
  done
  gdbus wait --session --timeout 15 org.freedesktop.portal.Desktop 2> /dev/null
  VERSION=$( { echo "portal FileChooser version:"; timeout 40 gdbus call --session --dest org.freedesktop.portal.Desktop --object-path /org/freedesktop/portal/desktop \
      --method org.freedesktop.DBus.Properties.Get org.freedesktop.portal.FileChooser version; echo "exit $?"; } 2>&1 )
  echo "$VERSION" >> "$LOG/portal.txt"
  report INFO "$SCALE/portal" "$(echo "$VERSION" | tr '\n' ' ' | cut -c1-240)"
  dbus-monitor --session "interface='org.freedesktop.portal.FileChooser'" "interface='org.freedesktop.Notifications'" > "$LOG/dbus.txt" 2>&1 &
  { echo "xrdb:"; xrdb -query; echo "X screen:"; xdpyinfo | grep -E 'dimensions|resolution'
    xprop -root _NET_WORKAREA
    [ -e "$HOME/.config/kwinrc" ] && { echo "kwinrc:"; grep -A3 '^\[Xwayland\]' "$HOME/.config/kwinrc"; }; } > "$LOG/x.txt" 2>&1
}

# KDE's wallet. Open, as after signing in with a password: the login module starts the daemon with a hash of that password.
open_wallet() {
  if DAEMON=$(python3 "$HERE/linux-desktop.py" wallet "$LOG/wallet-daemon.txt" 2> "$LOG/wallet.txt"); then
    report INFO "$SCALE/keyring" "$DAEMON, started as the login module starts it"
    timeout 20 gdbus wait --session --timeout 15 org.freedesktop.secrets >> "$LOG/wallet.txt" 2>&1
  else report FAIL "$SCALE/keyring" "$(tail -1 "$LOG/wallet.txt" | cut -c1-200)"; fi
}

probe_wallet() {
  { echo "secrets service: $(secrets_owner)"
    printf probe | timeout 20 secret-tool store --label=probe axiom-probe 1; echo "store $?"
    echo "lookup [$(timeout 20 secret-tool lookup axiom-probe 1)] $?"; } >> "$LOG/wallet.txt" 2>&1
  if grep -q 'lookup \[probe\]' "$LOG/wallet.txt"; then report PASS "$SCALE/keyring-probe" "a secret was stored and read back; $(grep -m1 '^secrets service' "$LOG/wallet.txt")"
  else
    report FAIL "$SCALE/keyring-probe" "$(grep -E '^(secrets|store|lookup)' "$LOG/wallet.txt" | tr '\n' ' ' | cut -c1-240)"
    end_wallet # With the password window it may have opened.
  fi
}

end_wallet() { pkill -u "$(id -u)" 'kwalletd|ksecretd'; sleep 1; }

secrets_owner() { # Which program answers to the Secret Service.
  PID_OF=$(gdbus call --session --dest org.freedesktop.DBus --object-path /org/freedesktop/DBus \
    --method org.freedesktop.DBus.GetConnectionUnixProcessID org.freedesktop.secrets 2> /dev/null | sed 's/[^ ]* //; s/[^0-9]//g')
  cat "/proc/$PID_OF/comm" 2> /dev/null || echo none
}

# ── One start of the app ───────────────────────────────────────────────
host_action() { # What the app's test script asks to be done from outside.
  read -r ACTION ARGS < "$DATA/host.want"
  case $ACTION in
    clip-text) if [ "$PART" = x11 ]; then printf 'Text from outside' | timeout 5 xclip -selection clipboard -i > /dev/null 2>&1
               else printf 'Text from outside' | timeout 5 wl-copy > /dev/null 2>&1; fi; echo "clip-text $?" ;;
    clip-image) if [ "$PART" = x11 ]; then timeout 5 xclip -selection clipboard -t image/png -i "$ARGS" > /dev/null 2>&1
               else timeout 5 wl-copy --type image/png < "$ARGS" > /dev/null 2>&1; fi; echo "clip-image $?" ;;
    clip-read) if [ "$PART" = x11 ]; then GOT=$(timeout 5 xclip -selection clipboard -o 2>&1); else GOT=$(timeout 5 wl-paste --no-newline 2>&1); fi
               echo "clip-read [$GOT]" ;;
    drop) # shellcheck disable=SC2086
          timeout 20 python3 "$HERE/linux-desktop.py" drop $ARGS 2>&1 ;;
    speak) timeout 15 paplay --device=speak "$HOME/spoken.wav" 2>&1; echo "speak $?" ;;
    tray) echo "tray items: $(gdbus call --session --dest org.kde.StatusNotifierWatcher --object-path /StatusNotifierWatcher \
            --method org.freedesktop.DBus.Properties.Get org.kde.StatusNotifierWatcher RegisteredStatusNotifierItems 2>&1)" ;;
    notify-owner) echo "notification service: $(gdbus call --session --dest org.freedesktop.DBus --object-path /org/freedesktop/DBus \
            --method org.freedesktop.DBus.NameHasOwner org.freedesktop.Notifications 2>&1)" ;;
  esac >> "$CASE/host.txt"
  rm -f "$DATA/host.want"
}

run_app() { # SECONDS SCRIPT VARIABLE=value...
  LIMIT=$1 SCRIPT=$2; shift 2
  hide_overview; : > "$DATA/dev.log"
  env "$@" AXIOM_DATA_DIR="$DATA" AXIOM_DEV_SCRIPT="$SCRIPT" AXIOM_UPDATE_FEED=http://127.0.0.1:9/none "$APP/Axiom" >> "$CASE/output.txt" 2>&1 & PID=$!
  END=$(($(date +%s) + LIMIT))
  while kill -0 $PID 2> /dev/null; do
    for WANT in "$CASE"/*.want; do
      [ -e "$WANT" ] || continue
      python3 "$HERE/linux-desktop.py" shot "$PART" "${WANT%.want}" >> "$CASE/host.txt" 2>&1; rm -f "$WANT"
    done
    [ -s "$DATA/host.want" ] && host_action
    [ "$(date +%s)" -lt $END ] || { echo "KILLED after $LIMIT s" >> "$CASE/output.txt"; kill -9 $PID; }
    sleep 0.3
  done
  wait $PID; echo "exit $?" >> "$CASE/output.txt"
  cat "$DATA/dev.log" >> "$CASE/dev.log"
}

check() { # NAME PATTERN: a line the app's test log must hold.
  if LINE=$(grep -m1 -- "$2" "$CASE/dev.log"); then report PASS "$NAME/$1" "$(echo "$LINE" | cut -c1-240)"
  else report FAIL "$NAME/$1" "no line with '$2'; last: $(tail -1 "$CASE/dev.log" | cut -c1-200)"; fi
}
drawn() { # NAME PICTURE R G B: a colour that must be on the screen.
  if [ -n "$NO_PICTURES" ]; then report SKIP "$NAME/$1" "no pictures on this system (see $SCALE/kwin)"; return; fi
  if [ ! -e "$CASE/$2" ]; then report FAIL "$NAME/$1" "no picture $2"; return; fi
  if FOUND=$(python3 "$HERE/linux-desktop.py" pixels "$CASE/$2" "$3" "$4" "$5"); then report PASS "$NAME/$1" "$FOUND"; else report FAIL "$NAME/$1" "$FOUND"; fi
}

# At 200% the window is larger than the screen, and natively on Wayland it cannot place itself, so the Canvas would be
# off the right edge of the picture: it is maximized first.
look_script() {
  cat <<END
wait 4000
env
shot $CASE/01-greeting.png
saveserver $MODEL llava-test $KEY
wait 3000
secrets
send Say hello
idle
wait 1500
last
env
script navigator.userAgent + ' dpr=' + devicePixelRatio + ' page=' + innerWidth + 'x' + innerHeight
shot $CASE/02-reply.png
script document.body.style.background = '#ff00ff'; 'marked'
wait 1500
shot $CASE/03-webview-marked.png
script document.body.style.background = ''; 'unmarked'
$(if [ "$WL" = 1 ] && [ "$SCALE" = 200 ]; then echo "windowstate maximized"; else echo "wait 100"; fi)
send @ProjectCanvas make a test page
idle
wait 3000
canvas state
shot $CASE/04-canvas.png
canvas close
size 640 520
env
shot $CASE/05-small.png
size 1700 980
env
shot $CASE/06-large.png
windowstate maximized
env
shot $CASE/07-maximized.png
windowstate normal
END
}

full_script() {
  look_script
  cat <<END
attach $APP/Axiom.png $HOME/notes.md
wait 500
shot $CASE/08-attached.png
send What is in the first attached image?
idle
wait 800
last
settings open
wait 800
shot $CASE/09-settings.png
settings Connectors
wait 700
shot $CASE/10-connectors.png
settings Cloud
wait 700
shot $CASE/10b-cloud.png
settings close
page workplace
wait 2500
work folder $HOME/project-$$
work send Make a greeting page.\nCALL write_file {"path":"index.html","content":"<h1>Hello</h1>\u000a"}
work until idle
wait 1500
work cards
shot $CASE/11-workplace.png
work send Run the script.\nCALL write_file {"path":"escape.sh","content":"cat \"\$HOME/axiom-outside.txt\" > stolen.txt\u000atouch \"\$HOME/axiom-escaped\"\u000aecho ran > ran.txt\u000a"}\nCALL run_command {"command":"sh escape.sh; echo made > made.txt; cat made.txt"}
work until idle
wait 1000
work cards
shot $CASE/11b-commands.png
page chat
wait 500
copy Text from Axiom
wait 500
host clip-read
compose 
host clip-text
paste
wait 1500
input
files
compose 
host clip-image $APP/Axiom.png
paste
wait 2000
files
shot $CASE/12-pasted.png
drop $HOME/dropped.txt
wait 2000
files
shot $CASE/13-dropped.png
background on
wait 1500
background look
host tray
shot $CASE/14-tray.png
background hide
wait 1500
notify Axiom test notification
wait 2500
shot $CASE/15-notification.png
host notify-owner
background back
background off
wait 800
compose 
mic
wait 2000
host speak
wait 4000
shot $CASE/16-voice.png
mic
wait 20000
input
notice
pick
wait 6000
shot $CASE/17-file-dialog.png
END
}

case_run() { # NAME full|look WAYLAND(0|1) ENGINE(gtk|gtkoffscreen|wpe) [VARIABLE=value...]
  # What the agent's command must not reach.
  echo "from outside the project" > "$HOME/axiom-outside.txt"; rm -f "$HOME/axiom-escaped" "$HOME/project-$$/"*.txt
  NAME=$SCALE/$1; KIND=$2 WL=$3 ENGINE=$4; CASE=$OUT/$SCALE/$1; DATA=$HOME/data/$SCALE-$1; shift 4
  [ "$ENGINE" = wpe ] && ENGINE= && [ -z "$HAS_WPE" ] && { report SKIP "$NAME" "WPE WebKit is not installed on this system"; return; }
  [ "$(date +%s)" -lt "$DEADLINE" ] || { report SKIP "$NAME" "out of time"; return; }
  # Without a chat the other web view engines would each wait out the same failure.
  [ -z "$CHAT_BROKE" ] || { report SKIP "$NAME" "not tried: the chat already failed in $CHAT_BROKE"; return; }
  mkdir -p "$CASE" "$DATA"
  if [ "$KIND" = full ]; then full_script > "$CASE/script.txt"; LIMIT=200; else look_script > "$CASE/script.txt"; LIMIT=110; fi
  SINCE=$(date +%s)
  run_app $LIMIT "$CASE/script.txt" AXIOM_WAYLAND="$WL" AXIOM_DEV_ENGINE="$ENGINE" "$@"
  check started "wait -> 4000"
  report INFO "$NAME/backend" "$(grep -m2 ' env -> ' "$CASE/dev.log" | tail -1 | cut -c14-400)"
  # Whether Axiom follows the desktop's scale. GNOME may instead enlarge X11 windows itself, so there the pictures decide.
  SAYS=$(grep -m1 ' env -> ' "$CASE/dev.log" | grep -o 'scaling=[^ ]*')
  if [ "$SCALE" != 100 ]; then
    if [ "$PART" = gnome ]; then report INFO "$NAME/scale" "asked $FACTOR, Axiom says $SAYS"
    elif [ "$SAYS" = "scaling=$FACTOR" ]; then report PASS "$NAME/scale" "$SAYS"
    else report FAIL "$NAME/scale" "asked $FACTOR, Axiom says ${SAYS:-nothing}"; fi
  fi
  check chat "last -> assistant.*short answer"
  grep -q "^FAIL $NAME/chat:" "$OUT/report.txt" && CHAT_BROKE=$NAME
  drawn webview-on-screen 03-webview-marked.png 255 0 255
  check canvas-open "canvas -> open=True.*refusal=none"
  drawn canvas-on-screen 04-canvas.png 16 35 58
  check finished " windowstate -> Normal"
  grep -q 'FAILED' "$CASE/dev.log" && report FAIL "$NAME/commands" "$(grep -m3 'FAILED' "$CASE/dev.log" | tr '\n' ' ' | cut -c1-300)"
  grep -q '^exit 0$' "$CASE/output.txt" || report FAIL "$NAME/exit" "$(grep -E '^exit|KILLED|Unhandled|Exception' "$CASE/output.txt" | head -3 | tr '\n' ' ' | cut -c1-300)"
  if [ "$KIND" = full ]; then
    check attach-and-picture "attach -> 2 files"
    check workplace-file "work -> \\[.*index.html"
    WORK=$HOME/project-$$
    if [ "$(cat "$WORK/made.txt" 2> /dev/null)" = made ] && [ "$(cat "$WORK/ran.txt" 2> /dev/null)" = ran ]; then report PASS "$NAME/agent-command" "it worked in the project"
    else report FAIL "$NAME/agent-command" "$(grep -a 'work -> ' "$CASE/dev.log" | tail -1 | cut -c1-300)"; fi
    if [ ! -s "$WORK/stolen.txt" ] && [ ! -e "$HOME/axiom-escaped" ]; then report PASS "$NAME/agent-stays-inside" "its script got nothing from outside and left nothing there"
    else report FAIL "$NAME/agent-stays-inside" "its script reached outside the project"; fi
    if grep -q 'clip-read \[Text from Axiom\]' "$CASE/host.txt"; then report PASS "$NAME/clipboard-out" "another program read what Axiom copied"
    else report FAIL "$NAME/clipboard-out" "$(grep -m1 clip-read "$CASE/host.txt" | cut -c1-200)"; fi
    check clipboard-in "input -> Text from outside"
    # The first two "files" lines: before and after the picture was pasted.
    COUNTS=$(sed -n 's/.* files -> \([0-9]*\) files.*/\1/p' "$CASE/dev.log" | head -2 | tr '\n' ' ')
    if echo "$COUNTS" | awk '{ exit !(NF == 2 && $2 == $1 + 1) }'; then report PASS "$NAME/paste-picture" "attachments before and after: $COUNTS"
    else report FAIL "$NAME/paste-picture" "attachments before and after: $COUNTS"; fi
    if [ "$WL" = 1 ]; then report SKIP "$NAME/drag-and-drop" "a script cannot drag onto a native Wayland window without moving a pointer"
    else check drag-and-drop "files -> .*dropped"; report INFO "$NAME/drag-and-drop" "$(grep -m1 '^xdnd' "$CASE/host.txt")"; fi
    # Without a tray on the desktop, the right answer is that there is none.
    TRAY=False; { [ "$PART" = kde ] || { [ "$PART" = gnome ] && [ -n "$EXTENSIONS" ]; }; } && TRAY=True
    check tray "background -> .*tray=$TRAY"
    # The window goes only where Axiom's own icon is in the tray.
    check tray-hide "background -> hid=$TRAY "
    if [ $TRAY = True ]; then
      if grep -q 'tray items:.*org\.kde\.StatusNotifierItem-' "$CASE/host.txt"
      then report PASS "$NAME/tray-icon" "the tray lists Axiom's icon"
      else report FAIL "$NAME/tray-icon" "the tray does not list Axiom's icon"; fi
    fi
    report INFO "$NAME/tray" "$(grep -m1 '^tray items' "$CASE/host.txt" | cut -c1-240)"
    if awk -v since="$SINCE" '/member=Notify$/ { split($0, p, /time=/); split(p[2], t, " "); if (t[1] >= since) found = 1 } END { exit !found }' "$LOG/dbus.txt" &&
      grep -q 'notification service: (true' "$CASE/host.txt"
    then report PASS "$NAME/notification" "handed to the desktop's notification service (the picture shows whether it came up)"
    elif [ "$PART" = x11 ]; then report SKIP "$NAME/notification" "openbox alone has no notification service"
    else report FAIL "$NAME/notification" "$(grep -m1 ' notify -> ' "$CASE/dev.log" | cut -c14-); $(grep -m1 '^notification service' "$CASE/host.txt")"; fi
    check voice "input -> .*\(weather\|sunny\|warm\)"
    if awk -v since="$SINCE" '/member=OpenFile/ { split($0, p, /time=/); split(p[2], t, " "); if (t[1] >= since) found = 1 } END { exit !found }' "$LOG/dbus.txt"
    then report PASS "$NAME/file-dialog" "the portal was asked to open a file (the picture shows whether a window came)"
    else report FAIL "$NAME/file-dialog" "no portal request seen on the message bus"; fi
    printf 'wait 2000\nsecrets\nhaskey\n' > "$CASE/again.txt"
    run_app 60 "$CASE/again.txt" AXIOM_WAYLAND="$WL" AXIOM_DEV_ENGINE="$ENGINE"
    check key-after-restart "haskey -> ok"
    PLAIN=$(grep -rla $KEY "$DATA" | tr '\n' ' ')
    [ -z "$PLAIN" ] && report PASS "$NAME/key-not-in-files" "the test key is in no file of the data folder" || report FAIL "$NAME/key-not-in-files" "$PLAIN"
  fi
  cp -r "$DATA/logs" "$CASE/app-logs" 2> /dev/null
  UNSEEN=$(grep -rh -A4 'UnobservedTaskException' "$CASE/app-logs" 2> /dev/null | grep -m1 -- '--->')
  [ -n "$UNSEEN" ] && report FAIL "$NAME/app-errors" "an exception nobody handled: $(echo "$UNSEEN" | cut -c1-240)"
}

no_keyring_run() { # A desktop whose keyring cannot be reached: Axiom has to say that the key was not kept.
  NAME=$SCALE/x-no-keyring CASE=$OUT/$SCALE/x-no-keyring DATA=$HOME/data/$SCALE-no-keyring
  mkdir -p "$CASE" "$DATA"
  cat > "$CASE/script.txt" <<END
wait 4000
saveserver $MODEL llava-test $KEY
wait 3000
secrets
settings Cloud
wait 1000
shot $CASE/cloud.png
END
  run_app 60 "$CASE/script.txt" AXIOM_WAYLAND=0 DBUS_SESSION_BUS_ADDRESS=unix:path=/nonexistent
  check says-not-kept "secrets -> .*kept in memory"
  PLAIN=$(grep -rla $KEY "$DATA" | tr '\n' ' ')
  [ -z "$PLAIN" ] && report PASS "$NAME/key-not-in-files" "the test key is in no file of the data folder" || report FAIL "$NAME/key-not-in-files" "$PLAIN"
}

compositing() { # KWin's own word for how it draws.
  timeout 20 gdbus call --session --dest org.kde.KWin --object-path /KWin --method org.kde.KWin.supportInformation | grep -o 'Compositing Type: [A-Za-z0-9 ]*' | head -1
}

computer_run() { # Computer Use against a window of its own, through the desktop's real portal and PipeWire.
  LIVE=$OUT/live; mkdir -p "$LIVE"; hide_overview
  export AXIOM_TESTS=$REPO/.cache/tests-linux/Axiom.Core.Tests
  chmod +x "$AXIOM_TESTS"
  if sh "$HERE/portal-test.sh" probe > "$LIVE/probe.txt" 2>&1; then report PASS computer/probe "$(grep -m1 'PortalSupport' "$LIVE/probe.txt" | cut -c1-240)"
  else report FAIL computer/probe "$(grep -m3 -E 'Error|FAIL|portal' "$LIVE/probe.txt" | tr '\n' ' ' | cut -c1-300)"; fi
  if [ "$PART" = kde ]; then
    TYPE=$(compositing)
    case $TYPE in *OpenGL*) report PASS computer/graphics "$TYPE" ;;
    *) report FAIL computer/graphics "${TYPE:-unknown}: KWin shares no screen without OpenGL compositing; devices: $(ls /dev/dri 2> /dev/null | tr '\n' ' ')" ;; esac
  fi
  if [ "$PART" = gnome ]; then # Two windows, and where the shell's accessibility tree puts them.
    mkdir -p "$LIVE/one" "$LIVE/two"
    python3 "$HERE/linux-computer.py" window "$LIVE/one" > /dev/null 2>&1 & ONE=$!; sleep 3
    python3 "$HERE/linux-computer.py" window "$LIVE/two" > /dev/null 2>&1 & TWO=$!; sleep 4
    timeout 40 python3 "$HERE/linux-computer.py" places "$LIVE/places.txt" > "$LIVE/places-log.txt" 2>&1
    kill $ONE $TWO; sleep 1
  fi
  AXIOM_LIVE_OUT=$LIVE AXIOM_LIVE_HELPER=$HERE/linux-computer.py \
    sh "$HERE/portal-test.sh" share > "$LIVE/share.txt" 2>&1; CODE=$?
  [ -s "$LIVE/checks.txt" ] && sed 's/^\([A-Z]*\) /\1 computer\//' "$LIVE/checks.txt" | tee -a "$OUT/report.txt"
  if [ $CODE = 0 ] && grep -q '^PASS end/' "$LIVE/checks.txt"; then report PASS computer/run "the live test passed"
  else report FAIL computer/run "exit $CODE: $(grep -E 'Total: |\[FAIL\]' "$LIVE/share.txt" | tr -s ' ' | tr '\n' ' ' | cut -c1-240)"; fi
  [ "$PART" = kde ] && timeout 20 gdbus call --session --dest org.kde.KWin --object-path /KWin --method org.kde.KWin.supportInformation > "$LIVE/kwin-support.txt" 2>&1
  pw-dump > "$LIVE/pipewire-nodes.json" 2>&1
}

# A KDE wallet that nobody opens, as after an automatic sign-in: its password window comes up and is not answered. The
# wallet is the one the runs before made, so this comes after them.
closed_wallet_run() {
  NAME=$SCALE/z-closed-wallet CASE=$OUT/$SCALE/z-closed-wallet DATA=$HOME/data/$SCALE-closed-wallet
  [ "$(date +%s)" -lt "$DEADLINE" ] || { report SKIP "$NAME" "out of time"; return; }
  mkdir -p "$CASE" "$DATA"
  end_wallet # The next request starts one without the password.
  cat > "$CASE/script.txt" <<END
wait 4000
saveserver $MODEL llava-test $KEY
wait 3000
secrets
send Say hello
idle
wait 1500
last
shot $CASE/chat.png
settings Cloud
wait 1000
secrets
shot $CASE/cloud.png
END
  run_app 90 "$CASE/script.txt" AXIOM_WAYLAND=0
  report INFO "$NAME/daemons" "running while the app asked: $(pgrep -u "$(id -u)" -l 'kwalletd|ksecretd' | awk '{ print $2 }' | tr '\n' ' ')"
  check chat "last -> assistant.*short answer"
  check says-not-kept "secrets -> .*not kept yet"
  PLAIN=$(grep -rla $KEY "$DATA" | tr '\n' ' ')
  [ -z "$PLAIN" ] && report PASS "$NAME/key-not-in-files" "the test key is in no file of the data folder" || report FAIL "$NAME/key-not-in-files" "$PLAIN"
  cp -r "$DATA/logs" "$CASE/app-logs" 2> /dev/null
  end_wallet # No password window stays for what comes next.
}

one_scale() {
  CHAT_BROKE= NO_PICTURES=
  LOG=$OUT/$SCALE/desktop; mkdir -p "$LOG"
  case $PART in
    gnome) export XDG_CURRENT_DESKTOP=GNOME XDG_SESSION_DESKTOP=gnome XDG_SESSION_TYPE=wayland; grep -q '^ID=ubuntu' /etc/os-release && export XDG_CURRENT_DESKTOP=ubuntu:GNOME ;;
    kde) export XDG_CURRENT_DESKTOP=KDE XDG_SESSION_DESKTOP=KDE XDG_SESSION_TYPE=wayland KDE_FULL_SESSION=true
      KDE_SESSION_VERSION=6; command -v kded5 > /dev/null && ! command -v kded6 > /dev/null && KDE_SESSION_VERSION=5; export KDE_SESSION_VERSION ;;
    x11) export XDG_CURRENT_DESKTOP=openbox XDG_SESSION_TYPE=x11 ;;
  esac
  export LIBGL_ALWAYS_SOFTWARE=1 # No graphics card here.
  # The portal's dialog has to show on the accessibility bus, where the test answers it.
  [ -n "$COMPUTER" ] && export GTK_A11Y=atspi
  if ! start_compositor; then report FAIL "$SCALE/desktop" "did not start: $(tail -5 "$LOG/compositor.txt" | tr '\n' ' ' | cut -c1-400)"; return; fi
  services
  report PASS "$SCALE/desktop" "started; DISPLAY=$DISPLAY WAYLAND_DISPLAY=$WAYLAND_DISPLAY $(cat "$LOG/scale.txt" 2> /dev/null | tail -1)"
  # Debian 13's KWin on the virtual graphics device: without OpenGL there is no picture and no sharing to try.
  if [ "$PART" = kde ] && [ -n "$COMPUTER" ] && grep -q '^VERSION_CODENAME=trixie' /etc/os-release; then
    case $(compositing) in *OpenGL*) ;;
    *) report SKIP computer/graphics "cannot be tested here: KWin $(compositing) on the virtual graphics device; devices: $(ls /dev/dri 2> /dev/null | tr '\n' ' ')"; return ;; esac
  fi
  python3 "$HERE/linux-desktop.py" shot "$PART" "$LOG/00-empty-desktop.png" > "$LOG/first-shot.txt" 2>&1 ||
    report FAIL "$SCALE/screenshot" "$(tail -1 "$LOG/first-shot.txt" | cut -c1-300)"
  if [ -n "$COMPUTER" ]; then computer_run; return; fi
  if [ -n "$PACKAGE" ]; then
    gsettings set org.gnome.desktop.interface toolkit-accessibility true
    AXIOM_MANAGED_GATEWAY_URL=http://127.0.0.1:9/v1 AXIOM_TEST_DESKTOP=$PART timeout 560 python3 -W ignore "$HERE/linux-package.py" "$PUBLISHED" "${PUBLISHED_NEXT:--}" "$OUT" > "$LOG/package.txt" 2>&1 ||
      report FAIL package/script "ended with $?: $(tail -1 "$LOG/package.txt" | cut -c1-240)"
    return
  fi
  HAS_WPE=; ls /usr/lib*/libWPEWebKit-2.0.so.1 /usr/lib/*/libWPEWebKit-2.0.so.1 2> /dev/null | grep -q . && HAS_WPE=1
  # x = Avalonia on X11 (XWayland on a Wayland desktop), w = Avalonia's native Wayland backend.
  # gtk = WebKitGTK in a child window (what most computers get), gtkoffscreen = WebKitGTK drawn by Axiom, wpe = WPE WebKit.
  if [ "$PART" = x11 ]; then
    if [ "$SCALE" = 100 ]; then case_run x-gtk full 0 gtk; case_run x-gtkoffscreen look 0 gtkoffscreen; case_run x-wpe look 0 wpe; no_keyring_run
    else case_run x-gtk look 0 gtk; case_run x-gtkoffscreen look 0 gtkoffscreen; fi
  elif [ "$SCALE" = 100 ]; then
    case_run x-gtk full 0 gtk
    case_run w-gtkoffscreen full 1 gtkoffscreen
    case_run w-gtk look 1 gtk
    case_run x-gtkoffscreen look 0 gtkoffscreen
    case_run x-wpe look 0 wpe
    case_run w-wpe look 1 wpe
    case_run x-gtk-gdkwayland look 0 gtk GDK_BACKEND=wayland # As some desktops set it.
    [ "$PART" = kde ] && closed_wallet_run # Last: it leaves the wallet shut.
  else
    case_run x-gtk look 0 gtk
    case_run w-gtkoffscreen look 1 gtkoffscreen
    case_run x-gtkoffscreen look 0 gtkoffscreen
    case_run w-wpe look 1 wpe
  fi
}

# ── Parts ──────────────────────────────────────────────────────────────
if [ "$1" = one ]; then
  if [ "$PART" = tests ]; then core_tests; else one_scale; fi
  exit 0
fi

if [ "$PART" = tests ]; then
  timeout 900 dbus-run-session -- sh "$0" one tests "$OUT" 0
  exit 0
fi

mkdir -p "$HOME/app" "$HOME/data"
[ -n "$PACKAGE" ] || tar xzf "$REPO"/.out/Axiom-v1.18.0.1-linux-x64.tar.gz -C "$HOME/app" || { report FAIL package "no app package"; exit 0; }
export APP="$HOME/app/Axiom"
printf 'one\ntwo\n' > "$HOME/notes.md"; echo "A file that another program drags onto Axiom. It has enough letters to be read as text." > "$HOME/dropped.txt"
espeak-ng -w "$HOME/spoken.wav" "$PHRASE" || report INFO voice "no speech synthesiser"
python3 "$HERE/fake_server.py" 18080 > "$OUT/server.log" 2>&1 & SERVER=$!
export DEADLINE="${DEADLINE:-$(($(date +%s) + 840))}"
SCALES="100 125 200"; NAMED=$PART
[ -n "$COMPUTER" ] && { SCALES=100; NAMED=computer-$PART; }
[ -n "$PACKAGE" ] && { SCALES=100; NAMED=package-$PART; }
for SCALE in $SCALES; do
  # A fresh desktop for every scale, ended with everything it started.
  timeout -k 10 ${SCALE_SECONDS:-600} dbus-run-session -- sh "$0" one "$NAMED" "$OUT" $SCALE || report FAIL "$SCALE/session" "ended with $?"
  pkill -u "$(id -u)" -f 'linux-desktop.py|gnome-shell|mutter|kwin_wayland|plasmashell|kded|kwalletd|ksecretd|Xwayland|Xvfb|openbox|pipewire|wireplumber|gnome-keyring|gsd-|xdg-desktop|xdg-document|at-spi|dbus-monitor|WebKit|/app/Axiom|/opt/Axiom' 2> /dev/null
  sleep 2; rm -f "$XDG_RUNTIME_DIR"/wayland-test* "$XDG_RUNTIME_DIR"/.mutter-Xwaylandauth.* /tmp/.X*-lock /tmp/.X11-unix/X* 2> /dev/null
done

if [ "$PART" = x11 ]; then # Real updates between real packages; the script makes its own virtual screens.
  if [ -e "$REPO"/.out/Axiom-v1.18.0.2-linux-x64.tar.gz ]; then
    timeout 600 sh "$HERE/update-test.sh" "$REPO/.out" "$OUT/updates" linux-x64 > "$OUT/updates.txt" 2>&1
    for U in delta full bad-delta bad-full cut broken final; do
      case $U in final) WANT="exactly version 1.19.0" ;; delta | full) WANT="exactly version 1.18.0.2" ;; *) WANT=unchanged ;; esac
      # A bad or cut small package is followed by the full one, which is then expected to work.
      [ $U = bad-delta ] && WANT="exactly version 1.18.0.2"
      if grep -q "^$WANT" "$OUT/updates/$U.txt" 2> /dev/null; then report PASS "update/$U" "$WANT"
      else report FAIL "update/$U" "$(grep -E '^(exactly|unchanged|MIXED)' "$OUT/updates/$U.txt" 2> /dev/null || echo no result) (expected $WANT)"; fi
    done
  else report SKIP update "the second package is not there"; fi
fi
kill $SERVER 2> /dev/null
exit 0
