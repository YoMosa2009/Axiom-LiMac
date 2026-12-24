#!/bin/sh
# One part of the Linux desktop test, as root inside a throwaway container (.github/workflows/linux-test.yml). It installs
# packages and makes a user, so never run it on a computer you keep.
#   linux-test.sh tests|gnome|kde|x11|attack|programs|computer-gnome|computer-kde|package-gnome OUTDIR
# package-gnome uses a published package, VERSION and then NEXT, as a person does.
# The repo holds .out/ (packages made with --dev-script) and .cache/tests-linux (the published tests).
# Every check writes its own line to OUTDIR/report.txt and nothing stops the rest.
PART=$1 OUT=$2 VERSION_WANTED=$VERSION NEXT_WANTED=$NEXT # os-release below has a VERSION too.
DESKTOP=${PART#computer-}; DESKTOP=${DESKTOP#package-} # computer-gnome, computer-kde: the same desktop, for the live Computer Use run.
REPO=$(cd "$(dirname "$0")/../.." && pwd)
[ -e /.dockerenv ] || [ -e /run/.containerenv ] || { echo "refusing: this is not a container"; exit 2; }
mkdir -p "$OUT"; : > "$OUT/report.txt"
. /etc/os-release
START=$(date +%s)
say() { echo "== $* ($(($(date +%s) - START)) s)"; }

apt_get() {
  apt-get update -q > /dev/null
  HAVE=
  for P in "$@"; do if apt-cache show "$P" > /dev/null 2>&1; then HAVE="$HAVE $P"; else echo "no package $P"; fi; done
  export DEBIAN_FRONTEND=noninteractive
  # shellcheck disable=SC2086
  apt-get install -y -q --no-install-recommends $HAVE > "$OUT/install.txt" 2>&1 ||
    for P in $HAVE; do apt-get install -y -q --no-install-recommends "$P" >> "$OUT/install.txt" 2>&1 || echo "INFO install: $P failed" >> "$OUT/report.txt"; done
}
dnf_get() { dnf install -y --setopt=install_weak_deps=False --skip-unavailable "$@" > "$OUT/install.txt" 2>&1 || echo "FAIL install: see install.txt" >> "$OUT/report.txt"; }

say "packages for $PART on $PRETTY_NAME"
case $ID in
fedora)
  LIST="python3 python3-gobject python3-pillow python3-xlib dbus-daemon dbus-tools procps-ng git-core util-linux shadow-utils gawk libicu openssl-libs
    fontconfig freetype libX11 libX11-xcb libICE libSM libXrandr libXi libXcursor libXext mesa-libGL mesa-libEGL mesa-dri-drivers
    libxkbcommon libwayland-client libwayland-cursor libwayland-egl webkit2gtk4.1 wpewebkit wpebackend-fdo libwpe glib2 dconf
    xorg-x11-server-Xwayland xdpyinfo wl-clipboard xclip xorg-x11-xauth xprop xrdb libnotify pipewire pipewire-pulseaudio wireplumber
    pulseaudio-utils pulseaudio-libs alsa-lib espeak-ng gnome-keyring libsecret xdg-desktop-portal bubblewrap google-noto-sans-fonts"
  case $PART in package-*) LIST="$LIST at-spi2-core" ;; computer-*) LIST="$LIST gtk3 gtk4 python3-pyqt6 qt6-qtwayland chromium at-spi2-core pipewire-utils gobject-introspection" ;; esac # The last: cairo's typelib, for Gtk 3.
  case $DESKTOP in
    gnome) LIST="$LIST gnome-shell mutter nautilus python3-dbusmock gnome-settings-daemon gsettings-desktop-schemas xdg-desktop-portal-gnome xdg-desktop-portal-gtk" ;;
    kde) LIST="$LIST kwin plasma-workspace plasma-desktop qt6-qtwayland kf6-kded kf6-kwallet pam-kwallet qca-qt6-ossl xdg-desktop-portal-kde kscreen
      xorg-x11-server-Xvfb ImageMagick" ;;
    tests) LIST="$LIST nodejs nodejs-npm perl make gcc dotnet-sdk-10.0 chromium java-latest-openjdk-devel" ;; # What the agent's commands run.
    x11 | attack) LIST="$LIST xorg-x11-server-Xvfb openbox ImageMagick xdg-desktop-portal-gtk" ;;
    programs) LIST="$LIST xorg-x11-server-Xvfb openbox ImageMagick picom xmodmap at-spi2-core gobject-introspection gtk3 gtk4 python3-pyqt6 firefox chromium" ;;
  esac
  # shellcheck disable=SC2086
  dnf_get $LIST ;;
*)
  LIST="python3 python3-gi python3-pil python3-xlib dbus dbus-bin dbus-daemon ca-certificates procps git util-linux libicu-dev
    libssl3t64 libfontconfig1 libfreetype6 libx11-6 libx11-xcb1 libice6 libsm6 libxrandr2 libxi6 libxcursor1 libxext6 libgl1 libegl1
    libgl1-mesa-dri libegl-mesa0 libxkbcommon0 libwayland-client0 libwayland-cursor0 libwayland-egl1 libwebkit2gtk-4.1-0
    libwpewebkit-2.0-1 libwpe-1.0-1 libwpebackend-fdo-1.0-1 libglib2.0-bin dconf-gsettings-backend dconf-service xwayland
    wl-clipboard xclip xauth x11-utils x11-xserver-utils libnotify-bin pipewire pipewire-pulse wireplumber pulseaudio-utils
    libpulse0 libasound2t64 espeak-ng gnome-keyring libsecret-tools xdg-desktop-portal bubblewrap fonts-noto-core"
  case $PART in package-*) LIST="$LIST gir1.2-atspi-2.0 at-spi2-core" ;; computer-*) LIST="$LIST gir1.2-gtk-3.0 gir1.2-gtk-4.0 python3-pyqt6 qt6-wayland gir1.2-atspi-2.0 at-spi2-core pipewire-bin"
    [ "$ID" = debian ] && LIST="$LIST chromium" ;; esac
  case $DESKTOP in
    gnome) LIST="$LIST gnome-shell gjs nautilus mutter-common python3-dbusmock gnome-settings-daemon gsettings-desktop-schemas xdg-desktop-portal-gnome xdg-desktop-portal-gtk"
      [ "$ID" = ubuntu ] && LIST="$LIST gnome-shell-extension-appindicator" ;; # Ubuntu's own desktop has it on.
    kde) LIST="$LIST kwin-wayland plasma-workspace plasma-desktop qt6-wayland kded6 kded5 kwalletd6 kf6-kwallet libpam-kwallet5 kwalletmanager xdg-desktop-portal-kde kscreen libkscreen-bin
      libqca-qt6-plugins xvfb imagemagick" ;; # QCA: what KWallet encrypts with; recommended, so a real system has it.
    tests) LIST="$LIST nodejs npm make gcc dotnet-sdk-10.0 default-jdk-headless"
      [ "$ID" = debian ] && LIST="$LIST chromium" ;; # Ubuntu's is only a pointer to a snap.
    x11 | attack) LIST="$LIST xvfb openbox imagemagick xdg-desktop-portal-gtk" ;;
    programs) LIST="$LIST xvfb openbox imagemagick picom at-spi2-core gir1.2-gtk-3.0 gir1.2-gtk-4.0 python3-pyqt6 firefox-esr chromium" ;;
  esac
  # shellcheck disable=SC2086
  apt_get $LIST ;;
esac
say "installed"
# Debian 13's libdrm (2.4.124) does not list devices on the kernel's "faux" bus, where this computer's kernel puts the
# virtual graphics device, so KWin finds none. That one library comes from Debian testing, in this container only.
if [ "$PART" = computer-kde ] && [ "${VERSION_CODENAME:-}" = trixie ]; then
  echo 'deb http://deb.debian.org/debian testing main' > /etc/apt/sources.list.d/testing.list
  printf 'Package: *\nPin: release a=testing\nPin-Priority: 100\n' > /etc/apt/preferences.d/testing
  { apt-get update -q && apt-get install -y -q --no-install-recommends -t testing libdrm2; } >> "$OUT/install.txt" 2>&1
  echo "INFO libdrm: $(dpkg-query -W -f '${Version}' libdrm2), from Debian testing for the virtual graphics device; a Debian 13 with a real graphics card does not need it" >> "$OUT/report.txt"
fi
{ uname -r; echo "$PRETTY_NAME"
  for C in gnome-shell kwin_wayland; do command -v $C > /dev/null && $C --version 2> /dev/null; done
  if command -v dpkg-query > /dev/null; then dpkg-query -W 'libwebkit2gtk-4.1*' 'libwpewebkit*' 'xwayland' 'xdg-desktop-portal*' 2> /dev/null
  else rpm -q webkit2gtk4.1 wpewebkit xorg-x11-server-Xwayland xdg-desktop-portal 2>&1; fi
} > "$OUT/versions.txt"; cat "$OUT/versions.txt"

# The workflow hands the runner's virtual graphics device (vgem) to the KDE Computer Use run; it goes on to tester.
if [ "$PART" = computer-kde ]; then
  chmod 666 /dev/dri/* 2> /dev/null
  echo "INFO graphics-device: $(ls /dev/dri 2> /dev/null | tr '\n' ' ')" >> "$OUT/report.txt"
fi
id tester > /dev/null 2>&1 || useradd -m tester
TESTER=$(id -u tester)
mkdir -p /tmp/.X11-unix /run/dbus "/run/user/$TESTER"; chmod 1777 /tmp/.X11-unix
chown tester "/run/user/$TESTER"; chmod 700 "/run/user/$TESTER"
dbus-uuidgen --ensure=/etc/machine-id; dbus-daemon --system --fork || echo "INFO setup: no system message bus" >> "$OUT/report.txt"
# GNOME Shell does not start without the login service, and there is no systemd in a container.
[ "$DESKTOP" = gnome ] && { python3 -m dbusmock --system --template logind > "$OUT/logind.txt" 2>&1 & sleep 2; }
chmod -R a+rwX "$OUT"; [ -d "$REPO/.cache/tests-linux" ] && chmod -R a+rwX "$REPO/.cache/tests-linux"

if [ "$PART" = attack ]; then # The Canvas against a page that tries everything to reach the network.
  THEIRS="$(getent passwd tester | cut -d: -f6)"; A="$THEIRS/attack"; mkdir -p "$A"; tar xzf "$REPO"/.out/Axiom-v1.18.0.1-linux-x64.tar.gz -C $A; chown -R tester $A
  runuser -u tester -- env HOME="$THEIRS" USER=tester LANG=C.UTF-8 UI_TEST_SECONDS=80 sh "$REPO/scripts/limac/canvas-attack/run.sh" $A/Axiom $A/out > "$OUT/attack.txt" 2>&1
  grep '^==' "$OUT/attack.txt" | while read -r _ ENGINE MODE REST; do
    case "$MODE $REST" in
      "full: 0 arrivals"*"ran to the end") V=PASS ;; full:*) V=FAIL ;; *) V=INFO ;;
    esac
    echo "$V canvas/$ENGINE-${MODE%:}: $REST" >> "$OUT/report.txt"
  done
  chmod -R a+rX "$OUT"; cat "$OUT/report.txt"; exit 0
fi
if [ "$PART" = programs ]; then # Computer Use with real programs.
  runuser -u tester -- env HOME="$(getent passwd tester | cut -d: -f6)" USER=tester XDG_RUNTIME_DIR="/run/user/$TESTER" sh "$REPO/scripts/limac/programs-test.sh" "$OUT"
  chmod -R a+rX "$OUT"; cat "$OUT/report.txt"; exit 0
fi
runuser -u tester -- env PUBLISHED="$VERSION_WANTED" PUBLISHED_NEXT="$NEXT_WANTED" HOME="$(getent passwd tester | cut -d: -f6)" USER=tester XDG_RUNTIME_DIR="/run/user/$TESTER" LANG=C.UTF-8 PATH="$PATH:/usr/sbin" \
  DEADLINE=$((START + 1140)) sh "$REPO/scripts/limac/linux-session.sh" "$PART" "$OUT"
echo "session script ended with $?"
chmod -R a+rX "$OUT"
say "report"; cat "$OUT/report.txt"
