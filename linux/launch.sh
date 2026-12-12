#!/usr/bin/env sh
set -eu
case "$(uname -s)" in
  Linux) ;;
  *) printf '%s\n' '此入口仅适用于 Linux。' >&2; exit 2 ;;
esac
app_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
if ! command -v python3 >/dev/null 2>&1; then
  printf '%s\n' '缺少 Python 3.9+。请先安装 python3 和 python3-tk。' >&2
  exit 2
fi
if ! python3 -c 'import sys; sys.exit(sys.version_info[:2] < (3, 9))'; then
  printf '%s\n' '请使用 Python 3.9 或更新的版本。' >&2
  exit 2
fi
exec python3 "$app_dir/wechat_overlay.py" "$@"

