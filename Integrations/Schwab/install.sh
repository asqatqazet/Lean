#!/usr/bin/env bash
set -euo pipefail

root=$(cd "$(dirname "$0")/../.." && pwd)
launcher="$root/Launcher/bin/Debug"
assembly=QuantConnect.Brokerages.CharlesSchwab.dll
version=2.5.18257
digest=46ac342c36ef8b98c3a8039daeddfc366ef7040d55b4abaa35cc5a8927b7be2d
package=quantconnect.brokerages.charlesschwab
test -f "$launcher/QuantConnect.Lean.Launcher.dll" || { echo "Build the LEAN launcher first." >&2; exit 1; }

temp=$(mktemp -d)
trap 'rm -rf -- "$temp"' EXIT
if [[ $# == 0 ]]; then
    curl --fail --silent --show-error --location \
        "https://api.nuget.org/v3-flatcontainer/$package/$version/$package.$version.nupkg" -o "$temp/plugin.nupkg"
elif [[ $# == 1 ]]; then
    cp -- "$1" "$temp/plugin.nupkg"
else
    echo "Usage: $0 [local.nupkg]" >&2
    exit 2
fi
(cd "$temp" && echo "$digest  plugin.nupkg" | sha256sum --check --status)
unzip -p "$temp/plugin.nupkg" "lib/net10.0/$assembly" > "$temp/$assembly"
install -m 644 "$temp/$assembly" "$launcher/$assembly"
echo "Installed $assembly $version."
