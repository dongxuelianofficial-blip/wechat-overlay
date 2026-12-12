#!/usr/bin/env bash
set -euo pipefail

if [[ "$(uname -s)" != Darwin ]]; then
  printf '%s\n' "请在 macOS 上运行此启动器。" >&2
  exit 1
fi

script_dir="$(cd "$(dirname "$0")" && pwd -P)"
app="$script_dir/dist/WeChatOverlay.app"
fail() {
  printf '\n%s\n' "$1" >&2
  if [[ -t 0 ]]; then
    read -r -p "按回车关闭…" _ || true
  fi
  exit 1
}

if [[ -x "$app/Contents/MacOS/WeChatOverlayMac" ]]; then
  /usr/bin/open "$app" || fail "无法打开已构建的微信浮层。"
  exit 0
fi

if ! /usr/bin/xcode-select -p >/dev/null 2>&1 || ! /usr/bin/xcrun --find swift >/dev/null 2>&1; then
  fail "首次从源码构建需要 Xcode 命令行工具。请在终端执行 xcode-select --install，完成后重新打开本文件。"
fi

temp_root="$(mktemp -d -t wechat-overlay)"
trap 'rm -rf -- "$temp_root"' EXIT
printf '%s\n' "正在本机构建微信浮层，首次可能需要几分钟。"
if ! /bin/bash "$script_dir/package.sh" "$temp_root"; then
  fail "构建失败，请查看上方错误。也可以使用 GitHub 发布页的已编译 macOS 应用。"
fi

built="$temp_root/WeChatOverlay.app"
if [[ ! -x "$built/Contents/MacOS/WeChatOverlayMac" ]]; then
  mkdir -p "$temp_root/unpacked"
  [[ -f "$temp_root/WeChatOverlay-macos.zip" ]] || fail "没有找到构建出的 macOS 应用。"
  /usr/bin/ditto -x -k "$temp_root/WeChatOverlay-macos.zip" "$temp_root/unpacked" ||
    fail "无法解包 macOS 应用。"
  built="$temp_root/unpacked/WeChatOverlay-macos/WeChatOverlay.app"
fi
[[ -x "$built/Contents/MacOS/WeChatOverlayMac" ]] || fail "构建包内缺少可执行文件。"
[[ ! -e "$app" ]] || fail "dist/WeChatOverlay.app 已存在，但缺少可执行文件。请移走该文件夹后重试。"
mkdir -p "$script_dir/dist"
/usr/bin/ditto "$built" "$app" || fail "无法写入 dist 目录。请先解压到可写位置。"
/usr/bin/open "$app" || fail "应用已在 dist 目录构建完成，但未能启动。"
