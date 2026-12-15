#!/usr/bin/env bash
set -euo pipefail

runtime="${XDG_CACHE_HOME:-$HOME/.cache}/glint-dexter/live"
root="$(cd -- "$(dirname -- "$0")/.." && pwd)"
source_dir="$root/artifacts/dexter-live/upstream"
mkdir -p "$runtime/bin"
exec 9>"$runtime/server.lock"
flock -n 9 || { printf 'A Dexter server or startup is already running.\n'; exit 0; }
if [[ ! -x "$runtime/bin/uv" ]]; then
    archive="$runtime/uv-0.13.13.tar.gz"
    curl --fail --location --silent --show-error --retry 2 \
        --output "$archive" https://github.com/astral-sh/uv/releases/download/0.13.13/uv-x86_64-unknown-linux-gnu.tar.gz
    tar -xzf "$archive" -C "$runtime/bin" --strip-components=1 uv-x86_64-unknown-linux-gnu/uv
fi
if [[ ! -f "$source_dir/server/pyproject.toml" ]]; then
    source_dir="$runtime/upstream"
    if [[ ! -f "$source_dir/server/pyproject.toml" ]]; then
        git clone --depth 1 --branch v0.1.0 https://github.com/Steelman-Labs/dexter.git "$source_dir"
    fi
fi

export UV_PROJECT_ENVIRONMENT="$runtime/venv"
export UV_CACHE_DIR="$runtime/uv-cache"
export UV_PYTHON_INSTALL_DIR="$runtime/python"
export HF_HOME="$runtime/huggingface"
export HF_HUB_DISABLE_XET="${HF_HUB_DISABLE_XET:-1}"
cd -- "$source_dir/server"
"$runtime/bin/uv" sync --python 3.13 --frozen --no-dev
exec "$runtime/venv/bin/dexter-server" serve --host 127.0.0.1 --port 8765 --device cuda:0
