#!/usr/bin/env bash
set -euo pipefail
shopt -s dotglob nullglob

usage() {
  cat <<EOF
Usage: ${0##*/} [--sign-only] INPUT.zip [OUTPUT.zip]
       ${0##*/} --resume WORK_DIR

Sign a PunchDesk macOS archive with Developer ID, notarize it, and verify the
result. Run on a Mac with Xcode Command Line Tools.

The default output is INPUT-notarized.zip next to the input. With --sign-only
it is INPUT-signed.zip. Existing output files are never overwritten.
Use --resume with the reported work directory to finish a pending submission.

PUNCHDESK_SIGNING_IDENTITY   Developer ID Application name or certificate hash
                            if more than one is installed
PUNCHDESK_NOTARY_PROFILE     Local notarytool Keychain profile (default: punchdesk)
EOF
}

fail() {
  printf '%s\n' "$*" >&2
  exit 1
}

check_output() {
  [[ -d "${output_zip%/*}" ]] || fail "Output directory does not exist: ${output_zip%/*}"
  [[ ! -e "$output_zip" && ! -L "$output_zip" ]] || fail "Output already exists: $output_zip"
}

cleanup() {
  local status=$?
  if [[ -n "$output_temp" ]]; then
    rm -f -- "$output_temp"
  fi
  if [[ $status -ne 0 && "$preserve_work" == yes ]]; then
    if [[ "$notarization_failed" == yes ]]; then
      printf 'Apple notarization log: %s\n' "$work_dir/notary-log.json" >&2
    elif [[ -s "$work_dir/submission.json" ]]; then
      printf 'Resume with: %q --resume %q\n' "$0" "$work_dir" >&2
    else
      printf 'Submission did not return an ID. Check notarytool history before retrying. Work directory: %s\n' "$work_dir" >&2
    fi
  else
    rm -rf -- "$work_dir"
  fi
}

sign_app() {
  local app=$1 identity contents macos resources frameworks item name destination
  local requested_identity=${PUNCHDESK_SIGNING_IDENTITY:-}
  identity=$(security find-identity -v -p codesigning | awk -F '"' -v requested="$requested_identity" '
    $2 ~ /^Developer ID Application: / {
      split($1, fields, " ")
      if (requested == "" || requested == $2 || toupper(requested) == fields[2])
        print fields[2]
    }')
  [[ -n "$identity" && "$identity" != *$'\n'* ]] ||
    fail 'Select one valid Developer ID Application identity with PUNCHDESK_SIGNING_IDENTITY.'

  contents="$app/Contents"
  macos="$contents/MacOS"
  resources="$contents/Resources"
  frameworks="$contents/Frameworks"
  mkdir -p "$frameworks"
  for item in "$macos"/*; do
    name=${item##*/}
    case "$name" in
      PunchDesk|createdump) continue ;;
      *.dylib) destination=Frameworks ;;
      *) destination=Resources ;;
    esac
    [[ ! -L "$item" && ! -e "$contents/$destination/$name" && ! -L "$contents/$destination/$name" ]] ||
      fail "Unexpected bundle entry: $item"
    mv -- "$item" "$contents/$destination/$name"
    ln -s "../$destination/$name" "$item"
  done

  # .NET resolves its entry assembly symlink before locating the runtime.
  local libraries=("$frameworks"/*.dylib)
  for item in "${libraries[@]}"; do
    ln -s "../Frameworks/${item##*/}" "$resources/${item##*/}"
  done
  ln -s ../MacOS/createdump "$resources/createdump"

  cat > "$work_dir/entitlements.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0">
<dict>
  <key>com.apple.security.cs.allow-jit</key>
  <true/>
</dict>
</plist>
PLIST
  codesign --force --sign "$identity" --timestamp "${libraries[@]}"
  codesign --force --sign "$identity" --timestamp --options runtime "$macos/createdump"
  codesign --force --sign "$identity" --timestamp --options runtime \
    --entitlements "$work_dir/entitlements.plist" "$app"
  codesign --verify --deep --strict "$app"
}

wait_for_notarization() {
  local submission_id status submitted_hash
  local log="$work_dir/notary-log.json"
  submission_id=$(plutil -extract id raw "$work_dir/submission.json")
  printf 'Apple submission: %s\n' "$submission_id"
  if [[ ! -s "$log" ]]; then
    xcrun notarytool wait "$submission_id" --keychain-profile "$profile" --timeout 30m
    xcrun notarytool log "$submission_id" --keychain-profile "$profile" "$log.tmp"
    mv -- "$log.tmp" "$log"
  fi
  status=$(plutil -extract status raw "$log")
  if [[ "$status" != Accepted ]]; then
    notarization_failed=yes
    cat "$log" >&2
    fail "Apple notarization status: $status"
  fi
  submitted_hash=$(shasum -a 256 < "$work_dir/submission.zip" | awk '{print $1}')
  [[ "$(plutil -extract jobId raw "$log")" == "$submission_id" &&
     "$(plutil -extract sha256 raw "$log")" == "$submitted_hash" ]] ||
    fail 'The Apple notarization log does not match the saved submission ZIP.'
}

verify_and_save() {
  local app=$1 verification_dir verified_app
  local archive
  verification_dir=$(mktemp -d "$work_dir/verify.XXXXXXXX")
  archive="$verification_dir/release.zip"
  ditto -c -k --keepParent "$app" "$archive"
  unzip -tq "$archive"
  ditto -x -k "$archive" "$verification_dir/extracted"
  verified_app="$verification_dir/extracted/${app##*/}"
  codesign --verify --deep --strict "$verified_app"
  if [[ "$mode" != sign-only ]]; then
    xcrun stapler validate "$verified_app"
    if command -v syspolicy_check >/dev/null; then
      syspolicy_check distribution "$verified_app"
    fi
    spctl --assess --type execute --verbose=2 "$verified_app"
  fi

  check_output
  output_temp=$(mktemp "${output_zip%/*}/.punchdesk-release.XXXXXXXX")
  cp -- "$archive" "$output_temp"
  cmp -s "$archive" "$output_temp"
  ln -h -- "$output_temp" "$output_zip"
  [[ "$output_zip" -ef "$output_temp" ]] || fail "Could not save ZIP at $output_zip"
  printf 'Created %s\n' "$output_zip"
}

mode=release
case "${1:-}" in
  -h|--help) usage; exit 0 ;;
  --sign-only) mode=sign-only; shift ;;
  --resume) mode=resume; shift ;;
esac
if [[ $# -lt 1 || $# -gt 2 || ( "$mode" == resume && $# -ne 1 ) || "$1" == -* ]]; then
  usage >&2
  exit 2
fi
[[ "$(uname -s)" == Darwin ]] || fail 'Run this script on macOS.'

output_temp=
preserve_work=no
notarization_failed=no
profile=${PUNCHDESK_NOTARY_PROFILE:-punchdesk}
bundle_name='Відмітка.app'
if [[ "$mode" == resume ]]; then
  work_dir=$(cd -- "$1" && pwd -P)
  [[ "$work_dir" == */punchdesk-sign.???????? &&
     -s "$work_dir/submission.json" && -s "$work_dir/output-path" && -s "$work_dir/keychain-profile" &&
     -f "$work_dir/submission.zip" ]] ||
    fail "No saved PunchDesk submission in $work_dir"
  IFS= read -r output_zip < "$work_dir/output-path"
  IFS= read -r profile < "$work_dir/keychain-profile"
  check_output
  preserve_work=yes
else
  input_zip=$1
  [[ "$input_zip" == *.zip && -f "$input_zip" ]] || fail "PunchDesk ZIP not found: $input_zip"
  [[ "$input_zip" == /* ]] || input_zip="$PWD/$input_zip"
  suffix=notarized
  [[ "$mode" != sign-only ]] || suffix=signed
  output_zip=${2:-${input_zip%.zip}-$suffix.zip}
  [[ "$output_zip" == /* ]] || output_zip="$PWD/$output_zip"
  check_output
  work_dir=$(mktemp -d "${TMPDIR:-/tmp}/punchdesk-sign.XXXXXXXX")
fi
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

app="$work_dir/input/$bundle_name"
if [[ "$mode" != resume ]]; then
  ditto -x -k "$input_zip" "$work_dir/input"
  [[ -f "$app/Contents/Info.plist" && -f "$app/Contents/MacOS/PunchDesk" &&
     -f "$app/Contents/MacOS/PunchDesk.dll" && -f "$app/Contents/MacOS/createdump" &&
     -f "$app/Contents/MacOS/libhostfxr.dylib" && -d "$app/Contents/Resources" ]] ||
    fail "Expected a PunchDesk macOS build from scripts/package.sh: $input_zip"
  [[ ! -L "$app" && -z "$(find "$app" -type l -print -quit)" ]] ||
    fail "Expected the original GitHub build without symbolic links: $input_zip"
  [[ "$(plutil -extract CFBundleIdentifier raw "$app/Contents/Info.plist")" == org.punchdesk.PunchDesk ]] ||
    fail "Unexpected bundle identifier: $input_zip"
  case "$(xcrun lipo -archs "$app/Contents/MacOS/PunchDesk")" in
    arm64|x86_64) ;;
    *) fail "Expected a macOS arm64 or x64 artifact: $input_zip" ;;
  esac
  sign_app "$app"
  if [[ "$mode" == release ]]; then
    printf '%s\n' "$output_zip" > "$work_dir/output-path"
    printf '%s\n' "$profile" > "$work_dir/keychain-profile"
    ditto -c -k --keepParent "$app" "$work_dir/submission.zip"
    rm -rf -- "$work_dir/input"
    preserve_work=yes
    xcrun notarytool submit "$work_dir/submission.zip" --keychain-profile "$profile" \
      --output-format json > "$work_dir/submission.json"
  fi
fi

if [[ "$mode" != sign-only ]]; then
  wait_for_notarization
  staple_dir=$(mktemp -d "$work_dir/staple.XXXXXXXX")
  ditto -x -k "$work_dir/submission.zip" "$staple_dir"
  app="$staple_dir/$bundle_name"
  xcrun stapler staple "$app"
fi
verify_and_save "$app"
