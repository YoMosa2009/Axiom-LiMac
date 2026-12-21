# Source this from Git Bash before building: keeps every cache on this drive, for this shell only.
#   . scripts/limac/env.sh
_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && { pwd -W 2>/dev/null || pwd; })"
mkdir -p "$_root/.cache/nuget" "$_root/.cache/nuget-http" "$_root/.cache/nuget-scratch" "$_root/.cache/profile"
export NUGET_PACKAGES="$_root/.cache/nuget"
export NUGET_HTTP_CACHE_PATH="$_root/.cache/nuget-http"
export NUGET_SCRATCH="$_root/.cache/nuget-scratch"
# Packages already downloaded for the Windows app are read from here, never written.
if [ -n "$USERPROFILE" ] && [ -d "$USERPROFILE/.nuget/packages" ]; then
  export NUGET_FALLBACK_PACKAGES="$USERPROFILE\\.nuget\\packages"
fi
# A throwaway profile, and no real server key inherited by test runs.
export AXIOM_DATA_DIR="$_root/.cache/profile"
unset AXIOM_API_KEY
export DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
