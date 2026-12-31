#!/usr/bin/env bash
# Copies the smallest set of the Aronia CLI's files DevTools needs to share its
# credentials, token refresh, keychain, project config and browser sign-in, to read
# which files a plan names, and to write a set of files whole or not at all. It also copies Aronia's Markdown parser
# and writer from the content core, which rich text is edited with.
# Usage: scripts/copy-cli.sh <aronia checkout>
set -euo pipefail

source="${1:?usage: scripts/copy-cli.sh <aronia checkout>}"
source=$(cd "$source" && pwd)
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cli_dest="$root/src/DevTools.Host/Cli"
content_dest="$root/src/DevTools.Core/Content"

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
  Plans/Yaml.cs
)

# These compile in as Aronia.Content (DevTools.Core does not define ARONIA_CLI),
# and use nothing outside the base library.
content_files=(
  Markdown.cs
  MarkdownWriter.cs
)

rm -rf "$cli_dest"
mkdir -p "$cli_dest"
for file in "${files[@]}"; do
  mkdir -p "$cli_dest/$(dirname "$file")"
  cp "$source/src/Aronia.Cli/$file" "$cli_dest/$file"
done
git -C "$source" rev-parse HEAD > "$cli_dest/SOURCE"

rm -rf "$content_dest"
mkdir -p "$content_dest"
for file in "${content_files[@]}"; do
  cp "$source/src/Aronia.Core/Content/$file" "$content_dest/$file"
done
git -C "$source" rev-parse HEAD > "$content_dest/SOURCE"
