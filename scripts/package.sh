#!/usr/bin/env bash
set -euo pipefail

case "${1:-}" in
  -h|--help)
    printf 'Usage: %s [osx-arm64|osx-x64|win-x64|linux-x64]\n' "$0"
    exit 0
    ;;
esac

if [[ $# -eq 0 ]]; then
  set -- osx-arm64 osx-x64 win-x64 linux-x64
elif [[ $# -ne 1 || ! "$1" =~ ^(osx-arm64|osx-x64|win-x64|linux-x64)$ ]]; then
  printf 'Usage: %s [osx-arm64|osx-x64|win-x64|linux-x64]\n' "$0" >&2
  exit 2
fi

cd "$(dirname "${BASH_SOURCE[0]}")/.."
version=$(DOTNET_NOLOGO=1 dotnet msbuild PunchDesk.csproj -nologo -p:Configuration=Release -getProperty:VersionPrefix)
version=${version%$'\r'}
if [[ ! "$version" =~ ^[0-9]+(\.[0-9]+)*$ ]]; then
  printf 'Invalid PunchDesk VersionPrefix for packaging: %s\n' "$version" >&2
  exit 1
fi

work_dir=$(mktemp -d "${TMPDIR:-/tmp}/punchdesk-package.XXXXXXXX")
trap 'rm -rf -- "$work_dir"' EXIT

for rid in "$@"; do
  printf 'Packaging %s\n' "$rid"
  publish_dir="$work_dir/$rid"
  publish=(dotnet publish PunchDesk.csproj -c Release -r "$rid" --self-contained true)

  case "$rid" in
    osx-*)
      bundle="$publish_dir/Відмітка.app"
      archive="$work_dir/PunchDesk-macos-${rid#osx-}-$version.zip"
      "${publish[@]}" -p:PublishProfile=macOS -o "$bundle/Contents/MacOS/"
      /usr/bin/tar --format zip --options zip:hdrcharset=UTF-8 -cf "$archive" \
        -C "$publish_dir" "${bundle##*/}"
      ;;
    win-x64)
      archive="$work_dir/PunchDesk-windows-x64-$version.zip"
      "${publish[@]}" -o "$publish_dir"
      case "$OSTYPE" in
        msys*|cygwin*)
          PACKAGE_SOURCE=$(cygpath -aw "$publish_dir") \
          PACKAGE_ARCHIVE=$(cygpath -aw "$archive") \
            pwsh -NoProfile -NonInteractive -Command \
              '[System.IO.Compression.ZipFile]::CreateFromDirectory($env:PACKAGE_SOURCE, $env:PACKAGE_ARCHIVE)'
          ;;
        *) (cd "$publish_dir" && zip -qr "$archive" .) ;;
      esac
      ;;
    linux-x64)
      archive="$work_dir/PunchDesk-linux-x64-$version.tar.gz"
      "${publish[@]}" -o "$publish_dir"
      tar -czf "$archive" -C "$publish_dir" .
      ;;
  esac
done

mkdir -p artifacts
for archive in "$work_dir"/PunchDesk-*; do
  artifact_path="artifacts/${archive##*/}"
  mv -f -- "$archive" "$artifact_path"
  printf 'Created %s\n' "$artifact_path"
done

if [[ $# -eq 1 && -n "${GITHUB_OUTPUT:-}" ]]; then
  printf 'archive=%s\n' "$artifact_path" >> "$GITHUB_OUTPUT"
fi
