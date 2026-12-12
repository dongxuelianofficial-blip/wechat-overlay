#!/usr/bin/env bash
set -euo pipefail

macos_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repo_dir="$(cd -- "$macos_dir/.." && pwd -P)"
if (( $# > 1 )); then
    printf 'Usage: %s [output-directory]\n' "$0" >&2
    exit 2
fi
if [[ "$(uname -s)" != Darwin ]]; then
    printf 'The macOS app must be built on macOS with the Apple Swift toolchain.\n' >&2
    exit 1
fi
if ! xcrun --find swift >/dev/null 2>&1; then
    printf 'Install the Xcode Command Line Tools with xcode-select --install, then rerun this script.\n' >&2
    exit 1
fi

version="${WECHAT_OVERLAY_VERSION:-0.1.0}"
if [[ ! "$version" =~ ^v?([0-9]+\.[0-9]+\.[0-9]+)([-+][0-9A-Za-z.+-]+)?$ ]]; then
    printf 'Invalid release version: %s\n' "$version" >&2
    exit 2
fi
bundle_version="${BASH_REMATCH[1]}"
output_dir="${1:-$repo_dir/dist}"
mkdir -p -- "$output_dir"
output_dir="$(cd -- "$output_dir" && pwd -P)"
stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT

for architecture in arm64 x86_64; do
    xcrun swift build --package-path "$macos_dir" --scratch-path "$stage/build-$architecture" \
        --configuration release --arch "$architecture" --product WeChatOverlayMac
done
arm_dir="$(xcrun swift build --package-path "$macos_dir" --scratch-path "$stage/build-arm64" \
    --configuration release --arch arm64 --show-bin-path)"
intel_dir="$(xcrun swift build --package-path "$macos_dir" --scratch-path "$stage/build-x86_64" \
    --configuration release --arch x86_64 --show-bin-path)"

bundle_name=WeChatOverlay-macos
bundle_dir="$stage/$bundle_name"
app="$bundle_dir/WeChatOverlay.app"
binary="$app/Contents/MacOS/WeChatOverlayMac"
mkdir -p -- "$app/Contents/MacOS"
xcrun lipo -create "$arm_dir/WeChatOverlayMac" "$intel_dir/WeChatOverlayMac" -output "$binary"
xcrun lipo "$binary" -verify_arch arm64 x86_64
chmod 755 "$binary"

cp -- "$macos_dir/Info.plist" "$app/Contents/Info.plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString $bundle_version" "$app/Contents/Info.plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleVersion $bundle_version" "$app/Contents/Info.plist"
/usr/bin/plutil -lint "$app/Contents/Info.plist"
/usr/bin/codesign --force --timestamp=none --sign - "$app"
/usr/bin/codesign --verify --strict "$app"

cp -- "$repo_dir/README.md" "$repo_dir/LICENSE" "$bundle_dir/"
archive="$bundle_name.zip"
/usr/bin/ditto -c -k --sequesterRsrc --keepParent "$bundle_dir" "$stage/$archive"
mv -f -- "$stage/$archive" "$output_dir/$archive"
printf '%s\n' "$output_dir/$archive"
