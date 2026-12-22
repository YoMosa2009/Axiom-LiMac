#!/bin/sh
# Builds a private Debian root inside an image file under .cache/, for testing the Linux app.
# Run inside WSL as root. Installs nothing into the host distro.
#   sh scripts/limac/linux-root.sh create     build it (once)
#   sh scripts/limac/linux-root.sh run CMD    run CMD inside it; the repo is at /repo
#   sh scripts/limac/linux-root.sh check      repair the image, once no run uses it any more
set -e
REPO="$(cd "$(dirname "$0")/../.." && pwd)"
IMG="$REPO/.cache/linux-root.img"
MNT=/run/axiom-linux-root
LOCK=/run/axiom-linux-root.lock
if [ -z "$AXIOM_NS" ]; then AXIOM_NS=1 exec unshare -m --propagation private sh "$0" "$@"; fi
mkdir -p "$MNT"
case "$1" in
create)
  [ -s "$IMG" ] && { echo "exists: $IMG"; exit 1; }
  truncate -s 6G "$IMG"; mkfs.ext4 -q -F "$IMG"; mount -o loop "$IMG" "$MNT"
  W="$MNT/bootstrap"; mkdir -p "$W/lists/partial" "$W/cache/archives/partial" "$W/pkg"
  A="-o Dir::State::lists=$W/lists -o Dir::Cache=$W/cache -o APT::Sandbox::User=root"
  apt-get $A -q update
  (cd "$W" && apt-get $A -q download debootstrap && dpkg-deb -x debootstrap_*.deb pkg)
  # debootstrap only knows wget; this stand-in passes its two arguments that matter to curl.
  mkdir "$W/bin"
  cat > "$W/bin/wget" <<'WGET'
#!/bin/sh
out=; url=
while [ $# -gt 0 ]; do case "$1" in -O) out=$2; shift;; http*) url=$1;; esac; shift; done
[ -n "$url" ] || exit 0
exec curl -fsSL --retry 3 -o "$out" "$url"
WGET
  chmod +x "$W/bin/wget"
  PATH="$W/bin:$PATH" DEBOOTSTRAP_DIR="$W/pkg/usr/share/debootstrap" sh "$W/pkg/usr/sbin/debootstrap" --variant=minbase \
    --keyring=/usr/share/keyrings/debian-archive-keyring.gpg trixie "$MNT/root" https://deb.debian.org/debian
  rm -rf "$W"
  ;;
check)
  exec 9> "$LOCK"; echo "waiting for running tests"; flock -x 9
  while cat /proc/[0-9]*/mountinfo 2> /dev/null | grep -q " $MNT "; do sleep 2; done
  for DEV in $(losetup -n -O NAME -j "$IMG"); do losetup -d "$DEV"; done
  e2fsck -f -y "$IMG" || [ $? -le 2 ]
  ;;
run)
  shift; R="$MNT/root"
  # Every run holds the lock, so that "check" never repairs an image in use. Mounting is one at a time: two loop devices
  # for the same image would be two file systems that overwrite each other.
  exec 9> "$LOCK"; flock -s 9
  (flock -x 8; mount -o loop "$IMG" "$MNT") 8> "$LOCK.mount"
  # The root must be a mount point, or the browser engine's own sandbox (bwrap) cannot start.
  mount --bind "$R" "$R"
  mount -t proc proc "$R/proc"; mount --rbind /sys "$R/sys"; mount --rbind /dev "$R/dev"
  mkdir -p "$R/repo" "$R/dev/shm"; mount --bind "$REPO" "$R/repo"; cp /etc/resolv.conf "$R/etc/resolv.conf"
  # No DISPLAY and no WSLg socket: windows can only open on a virtual screen.
  exec env -i HOME=/root PATH=/usr/sbin:/usr/bin:/sbin:/bin LANG=C.UTF-8 chroot "$R" sh -c "$*"
  ;;
*) echo "usage: $0 create | run CMD"; exit 2;;
esac
