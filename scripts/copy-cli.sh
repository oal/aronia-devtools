#!/usr/bin/env bash
# Copies the smallest set of the Aronia CLI's files DevTools needs to share its
# credentials, token refresh, keychain, project config and browser sign-in, and to
# write a set of files whole or not at all.
# Usage: scripts/copy-cli.sh <aronia checkout>
set -euo pipefail

source="${1:?usage: scripts/copy-cli.sh <aronia checkout>}"
source=$(cd "$source" && pwd)
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
dest="$root/src/DevTools.Host/Cli"

files=(
  CliContext.cs
  CliProblem.cs
  Invocation.cs
  Suggestions.cs
  Config/ProjectConfig.cs
  Host/BrowserSignIn.cs
  Host/Catalog.cs
  Host/CatalogPaths.cs
  Host/Credentials.cs
  Host/HostAddresses.cs
  Host/HostClient.cs
  Host/SecretVault.cs
  Host/VersionComparison.cs
  Output/TerminalText.cs
  Plans/FileBatch.cs
)

rm -rf "$dest"
mkdir -p "$dest"
for file in "${files[@]}"; do
  mkdir -p "$dest/$(dirname "$file")"
  cp "$source/src/Aronia.Cli/$file" "$dest/$file"
done
git -C "$source" rev-parse HEAD > "$dest/SOURCE"
