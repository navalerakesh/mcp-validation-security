#!/usr/bin/env bash
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work="$PWD/.mcpval-adapter-tests-$$"
mkdir -m 700 "$work"
trap 'rm -rf "$work"' EXIT
cp "$script_dir/../official-conformance-package.json" "$work/package.json"
cp "$script_dir/../official-conformance-package-lock.json" "$work/package-lock.json"
npm ci --prefix "$work" --ignore-scripts --no-audit --no-fund --cache "$work/.npm-cache"
MCPVAL_ADAPTER_TEST_INSTALLATION_ROOT="$work" node --test --test-timeout=15000 \
  "$script_dir/adapter.test.mjs" "$script_dir/../tests/run-official-conformance.test.mjs"
