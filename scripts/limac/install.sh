#!/bin/sh
# Installs Axiom for you alone, without administrator rights:  ./install.sh
# Removes it again, and keeps your chats and settings:         ./install.sh --remove
set -e
data=${XDG_DATA_HOME:-$HOME/.local/share}
target=$HOME/.local/opt/Axiom
entry=$data/applications/work.axiominference.axiom.desktop
icon=$data/icons/hicolor/512x512/apps/work.axiominference.axiom.png
link=$HOME/.local/bin/axiom

if [ "$1" = --remove ]; then
  rm -rf "$target"
  rm -f "$entry" "$icon" "$link"
  echo "Axiom was removed. Your chats and settings are still in $data/Axiom."
  permission=/etc/apparmor.d/axiom-commands-$(id -u)
  [ ! -e "$permission" ] || echo "Its permission for agent commands is left. To remove it too: sudo apparmor_parser -R $permission; sudo rm $permission"
  exit 0
fi

source=$(cd "$(dirname "$0")" && pwd)
if [ "$source" = "$target" ]; then
  echo "Axiom is already installed here."
  exit 0
fi
mkdir -p "$(dirname "$target")" "$(dirname "$entry")" "$(dirname "$icon")" "$(dirname "$link")"
rm -rf "$target.new"
cp -R "$source" "$target.new"
rm -rf "$target"
mv "$target.new" "$target"
cp "$target/Axiom.png" "$icon"
ln -sf "$target/Axiom" "$link"
cat > "$entry" <<END
[Desktop Entry]
Type=Application
Name=Axiom
Comment=Chat with cloud and local AI models
Exec="$target/Axiom"
Icon=work.axiominference.axiom
Terminal=false
Categories=Utility;Development;
StartupWMClass=Axiom
END
command -v update-desktop-database > /dev/null && update-desktop-database "$(dirname "$entry")" 2> /dev/null || true
echo "Axiom is installed in $target. Start it from your app menu, or with: axiom"
if [ "$(cat /proc/sys/kernel/apparmor_restrict_unprivileged_userns 2> /dev/null)" = 1 ] && [ ! -e "/etc/apparmor.d/axiom-commands-$(id -u)" ]; then
  echo
  echo "One more step if you want Axiom's agent to run commands: Ubuntu only lets programs it knows build the sandbox that"
  echo "keeps those commands inside your project folder. This makes Axiom known, once:"
  echo "  sudo sh \"$target/allow-commands.sh\""
fi
