#!/usr/bin/env bash
# Builds the native program for this system and packs it as people download it.
# Usage: scripts/package.sh <linux-x64|win-x64|osx-arm64> <version>
# Leaves the unpacked program in artifacts/package and the archive in artifacts/download.
set -euo pipefail

rid="${1:?}" version="${2:?}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] || { echo "'$version' is no version." >&2; exit 2; }
cd "$(dirname "${BASH_SOURCE[0]}")/.."
root=$PWD
name="aronia-devtools-$version-$rid"
rm -rf artifacts/package artifacts/publish artifacts/download
mkdir -p artifacts/package artifacts/download

dotnet publish src/DevTools -c Release -r "$rid" -p:PublishAot=true -p:Version="$version" -o artifacts/publish
# Anyone may read what one person unpacks.
chmod -R a+rX artifacts/publish
rm -rf artifacts/publish/*.pdb artifacts/publish/*.dbg artifacts/publish/*.dSYM

# The program contains these, so their licences go with it.
packages=$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //' | tr -d '\r')
packages=${packages//\\//}
if command -v cygpath > /dev/null; then packages=$(cygpath -u "$packages"); fi
part() {
  printf '\n%s\n%s\n\n' "$1" "================================================================"
  shift
  for file in "$@"; do [ -f "$file" ] || { echo "There is no $file." >&2; return 1; }; tr -d '\r' < "$file"; echo; done
}
# The folder of the version that was built with.
package() {
  local version
  version=$(tr -d '\r' < src/DevTools/obj/project.assets.json | grep -oiE "\"$1/[0-9][^\"]*\": \{" | head -n 1 | sed -E 's|.*/([^"]+)".*|\1|')
  echo "${packages%/}/$1/$version"
}
case "$rid" in linux-*) system=linux ;; win-*) system=win32 ;; osx-*) system=macos ;; *) echo "What is $rid?" >&2; exit 2 ;; esac
{
  echo "Aronia DevTools is licensed under MPL-2.0 (see LICENSE). Its source is at https://github.com/oal/aronia-devtools, with the tag v$version."
  echo "The program also contains the following."
  part "Avalonia" packaging/licences/Avalonia.txt
  part "MicroCom" packaging/licences/MicroCom.txt
  part "Tmds.DBus" packaging/licences/Tmds.DBus.txt
  part "Figtree" src/DevTools/Assets/Figtree-OFL.txt
  part "JetBrains Mono" src/DevTools/Assets/JetBrainsMono-OFL.txt
  part "SkiaSharp and Skia" "$(package "skiasharp.nativeassets.$system")"/{LICENSE.txt,THIRD-PARTY-NOTICES.txt}
  part "HarfBuzzSharp and HarfBuzz" "$(package "harfbuzzsharp.nativeassets.$system")"/{LICENSE.txt,THIRD-PARTY-NOTICES.txt}
  part ".NET" "$(package microsoft.dotnet.ilcompiler)/THIRD-PARTY-NOTICES.TXT" packaging/licences/dotnet.txt
  if [ "$system" = win32 ]; then part "ANGLE" "$(package avalonia.angle.windows.natives)/LICENSE"; fi
} > artifacts/THIRD-PARTY-NOTICES.txt

if [ "$system" = macos ]; then
  app="artifacts/package/Aronia DevTools.app"
  mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
  cp -R artifacts/publish/. "$app/Contents/MacOS/"
  cp LICENSE artifacts/THIRD-PARTY-NOTICES.txt packaging/aronia.icns "$app/Contents/Resources/"
  sed "s/@VERSION@/${version%%-*}/" packaging/Info.plist > "$app/Contents/Info.plist"
  # Signed by nobody, which Apple's processors still need.
  codesign --force --deep --sign - "$app"
  codesign --verify --deep --strict "$app"
  ditto -c -k --keepParent "$app" "artifacts/download/$name.zip"
else
  folder="artifacts/package/aronia-devtools"
  cp -R artifacts/publish "$folder"
  cp LICENSE artifacts/THIRD-PARTY-NOTICES.txt "$folder/"
  cd artifacts/package
  if [ "$system" = win32 ]; then 7z a -bd -tzip "$root/artifacts/download/$name.zip" aronia-devtools > /dev/null
  else tar --owner=0 --group=0 -czf "$root/artifacts/download/$name.tar.gz" aronia-devtools; fi
fi
ls -l "$root/artifacts/download"
