#!/bin/sh
# Only for Ubuntu 23.10 and later, where Axiom says that it cannot make a sandbox for the agent's commands:
#   sudo sh allow-commands.sh            lets this copy of Axiom make its sandbox
#   sudo sh allow-commands.sh --remove   takes that back
# Ubuntu lets only programs with an AppArmor profile make the "user namespaces" that the sandbox is built from. This adds
# such a profile for this one program and changes nothing else. Without it, Axiom refuses commands limited to a project.
set -e
remove=; [ "$1" = --remove ] && { remove=1; shift; }
program=$(readlink -f "${1:-$(dirname "$0")/Axiom}")
[ "$(id -u)" = 0 ] || { echo "Run it with sudo: sudo sh $0"; exit 1; }
[ -f "$program" ] || { echo "Axiom is not next to this script."; exit 1; }
name=axiom-commands-$(stat -c %u "$program")
profile=/etc/apparmor.d/$name
if [ -n "$remove" ]; then
  [ -f "$profile" ] || { echo "There is nothing to remove."; exit 0; }
  apparmor_parser -R "$profile" || true
  rm -f "$profile"
  echo "Removed. Axiom can no longer run commands limited to a project folder."
  exit 0
fi
command -v apparmor_parser > /dev/null && [ -d /etc/apparmor.d ] || { echo "This system does not use AppArmor; nothing to do."; exit 1; }
case $program in *[\"\\*?{}^]* | *\[* | *\]*) echo "Axiom's folder has a character in its name that AppArmor would misread: $program"; exit 1 ;; esac
cat > "$profile" <<END
# Made by Axiom's allow-commands.sh. Lets this one program make the sandbox for its agent's commands.
abi <abi/4.0>,
include <tunables/global>
profile $name "$program" flags=(unconfined) {
  userns,
}
END
apparmor_parser -r "$profile" || { rm -f "$profile"; echo "AppArmor did not accept the profile; nothing was changed."; exit 1; }
echo "Done. Close Axiom and start it again. To take it back: sudo sh $0 --remove"
