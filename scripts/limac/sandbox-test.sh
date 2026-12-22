#!/bin/sh
# Runs the agent sandbox tests as a normal user in the test root made by linux-root.sh. linux-root.sh cannot do this:
# the kernel refuses user namespaces in a chroot, so there the sandbox tests only skip. This uses pivot_root instead.
# Installs nothing: what a run adds to the root lives in memory and goes away with it.
#
# Publish first (from the checkout to be tested):
#   dotnet publish Axiom.Core.Tests -r linux-x64 --self-contained -o .cache/tests-linux
# Then, in WSL or Linux as root:
#   sh scripts/limac/sandbox-test.sh [published test folder] [test runner arguments]
# The image is .cache/linux-root.img here or in the checkout this worktree sits in; AXIOM_ROOT_IMAGE overrides it.
# AXIOM_TESTS_IN=shm keeps the tests in /dev/shm, which commands cannot see, instead of a folder they can.
set -e
REPO="$(cd "$(dirname "$0")/../.." && pwd)"
if [ -z "$AXIOM_NS" ]; then AXIOM_NS=1 exec unshare -m --propagation private sh "$0" "$@"; fi
TESTS="${1:-$REPO/.cache/tests-linux}"; [ $# -gt 0 ] && shift
[ -x "$TESTS/Axiom.Core.Tests" ] || { echo "no published tests in $TESTS"; exit 2; }
IMG="${AXIOM_ROOT_IMAGE:-$REPO/.cache/linux-root.img}"
[ -s "$IMG" ] || IMG="$REPO/../linux-root.img"
[ -s "$IMG" ] || { echo "no test root image; run scripts/limac/linux-root.sh create"; exit 2; }
[ $# -gt 0 ] || set -- -class Axiom.Core.Tests.SandboxTests

# The same mount point and locks as linux-root.sh: one loop device, and no repair while a run uses the image.
MNT=/run/axiom-linux-root
LOCK=/run/axiom-linux-root.lock
mkdir -p "$MNT"
exec 9> "$LOCK"; flock -s 9
(flock -x 8; mount -o loop "$IMG" "$MNT") 8> "$LOCK.mount"
R="$MNT/root"
mount --bind "$R" "$R"
mount -t proc proc "$R/proc"; mount --rbind /sys "$R/sys"; mount --rbind /dev "$R/dev"
mount -t tmpfs -o mode=1777,size=700m tmpfs "$R/dev/shm"
if [ "$AXIOM_TESTS_IN" = shm ]; then AT=/dev/shm/tests; else mount -t tmpfs -o size=600m tmpfs "$R/srv"; AT=/srv/tests; fi
mkdir -p "$R$AT" "$R/dev/shm/home"
cp -r "$TESTS/." "$R$AT/"
chown -R 1000:1000 "$R$AT" "$R/dev/shm/home"
# The user needs a name (D-Bus asks for it).
{ cat "$R/etc/passwd"; echo "tester:x:1000:1000::/dev/shm/home:/bin/sh"; } > "$R/dev/shm/passwd"
mount --bind "$R/dev/shm/passwd" "$R/etc/passwd"
# git is not in the test root; the host's is lent to it for this run.
if [ -x /usr/bin/git ] && [ -d /usr/lib/git-core ]; then
  mount -t tmpfs tmpfs "$R/usr/local/bin"; cp /usr/bin/git "$R/usr/local/bin/git"
  mkdir -p "$R/usr/lib/git-core" 2> /dev/null || true
  mount -t tmpfs tmpfs "$R/usr/lib/git-core"; cp -a /usr/lib/git-core/. "$R/usr/lib/git-core/"
fi
cd "$R"; pivot_root . mnt; cd /; umount -l /mnt
exec env -i PATH=/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin LANG=C.UTF-8 sh -c '
  cd "$0" && setpriv --reuid 1000 --regid 1000 --clear-groups env HOME=/dev/shm/home ./Axiom.Core.Tests -noColor "$@"' "$AT" "$@"
