#!/usr/bin/env bash
set -euo pipefail

repo_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
if (( $# > 1 )); then
    printf 'Usage: %s [output-directory]\n' "$0" >&2
    exit 2
fi
output_dir="${1:-$repo_dir/dist}"
mkdir -p -- "$output_dir"
output_dir="$(cd -- "$output_dir" && pwd -P)"
stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT

staged_app="$stage/WeChatOverlay-linux"
mkdir -- "$staged_app"
install -m 755 "$repo_dir/linux/launch.sh" "$staged_app/launch.sh"
for file in wechat_overlay.py x11_backend.py audio_backend.py theme_backend.py; do
    install -m 644 "$repo_dir/linux/$file" "$staged_app/$file"
done
install -m 755 "$repo_dir/packaging/WeChatOverlay.desktop" "$staged_app/WeChatOverlay.desktop"
install -m 644 "$repo_dir/README.md" "$repo_dir/LICENSE" "$staged_app"

archive="WeChatOverlay-linux.tar.gz"
tar --sort=name --owner=0 --group=0 --numeric-owner --mtime="@${SOURCE_DATE_EPOCH:-0}" -czf "$stage/$archive" -C "$stage" WeChatOverlay-linux
mv -f -- "$stage/$archive" "$output_dir/$archive"
printf '%s\n' "$output_dir/$archive"
