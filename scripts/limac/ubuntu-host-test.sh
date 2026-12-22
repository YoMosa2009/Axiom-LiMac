#!/bin/sh
# The agent's command sandbox on a real Ubuntu, not in a container: Ubuntu 23.10 and later let only programs with an AppArmor
# profile make one. It changes the system's AppArmor profiles, so it only runs on GitHub's throwaway computers.
#   ubuntu-host-test.sh OUTDIR     (the repo holds .cache/tests-linux)
OUT=$1
[ "$GITHUB_ACTIONS" = true ] || { echo "refusing: this is not one of GitHub's computers"; exit 2; }
REPO=$(cd "$(dirname "$0")/../.." && pwd); TESTS=$REPO/.cache/tests-linux; mkdir -p "$OUT"
say() { echo "$*" | tee -a "$OUT/report.txt"; }
PROFILE=/etc/apparmor.d/axiom-test
{ . /etc/os-release; echo "$PRETTY_NAME, $(uname -r)"; sysctl kernel.apparmor_restrict_unprivileged_userns kernel.unprivileged_userns_clone
  ls -l /etc/apparmor.d | grep -iE "unshare|bwrap|userns"; sudo aa-status | grep -iE "unshare|bwrap|userns|profiles are"; } > "$OUT/system.txt" 2>&1
cat "$OUT/system.txt"
run() { # NAME
  timeout 400 "$TESTS/Axiom.Core.Tests" -class Axiom.Core.Tests.SandboxTests > "$OUT/$1.txt" 2>&1
  say "INFO $1: exit $?, $(grep -a 'Total: ' "$OUT/$1.txt" | tail -1 | tr -s ' ')"
  grep -aE 'does not let Axiom|\[FAIL\]' "$OUT/$1.txt" | sort | uniq -c | cut -c1-500 | tee -a "$OUT/report.txt"
}
chmod +x "$TESTS/Axiom.Core.Tests"
run without-profile
printf 'abi <abi/4.0>,\ninclude <tunables/global>\nprofile axiom-test "%s" flags=(unconfined) {\n  userns,\n}\n' "$TESTS/Axiom.Core.Tests" | sudo tee $PROFILE > /dev/null
sudo apparmor_parser -r $PROFILE && say "INFO profile: loaded" || say "FAIL profile: not loaded"
run with-profile
