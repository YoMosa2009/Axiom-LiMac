#!/bin/sh
# Setup for Axiom @VERSION@, @RUNTIME@. Installs for you alone, without administrator rights:  sh @FILE@
# Removes Axiom again, and keeps your chats and settings:  sh @FILE@ --remove
# After this text comes the package itself, the same file as Axiom-v@VERSION@-@RUNTIME@.tar.gz.
set -e
size=@SIZE@ hash=@HASH@
fail() { echo "$1" >&2; exit 1; }
case $1 in
  "" | --remove) ;;
  *) fail "Use it without anything to install Axiom, or with --remove." ;;
esac
[ -z "$SUDO_USER" ] || fail "Please run this without sudo: Axiom is installed for your own account."
[ "$(uname -s)" = Linux ] || fail "This is the setup for Linux."
[ "$(uname -m)" = x86_64 ] || fail "This Axiom needs a 64-bit Intel or AMD processor; this computer has $(uname -m)."
if [ "$1" = --remove ]; then
  [ -e "$HOME/.local/opt/Axiom/install.sh" ] || fail "Axiom is not installed for this account."
  exec sh "$HOME/.local/opt/Axiom/install.sh" --remove
fi
if [ -e /lib/ld-musl-x86_64.so.1 ] && [ ! -e /lib64/ld-linux-x86-64.so.2 ]; then here=linux-musl-x64; else here=linux-x64; fi
[ $here = @RUNTIME@ ] || fail "This system needs the file whose name ends in $here.run."
mkdir -p "$HOME/.local/opt"
work=$(mktemp -d "$HOME/.local/opt/.axiom-setup.XXXXXX")
trap 'rm -rf "$work"' EXIT
trap 'exit 1' HUP INT TERM
# The package, unpacked, and once more for the installed copy.
free=$(df -Pk "$work" | awk 'NR == 2 { print $4 }')
[ "$free" -ge @NEEDED@ ] || fail "Not enough space in $HOME: setup needs $((@NEEDED@ / 1024)) MB, and $((free / 1024)) MB are free."
echo "Checking the package..."
tail -c $size "$0" > "$work/package.tar.gz"
[ "$(sha256sum "$work/package.tar.gz" | cut -d' ' -f1)" = $hash ] || fail "This file is damaged. Please download it again."
echo "Unpacking..."
tar xzf "$work/package.tar.gz" -C "$work"
rm "$work/package.tar.gz"
sh "$work/Axiom/install.sh"
exit 0
