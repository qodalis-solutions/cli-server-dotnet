#!/usr/bin/env bash
# Copies what this repo takes from the site engine (@qodalis/site-engine): the block catalogue (embedded in the plugin),
# the validation and normalization vectors (embedded in the tests) and the engine's version.
#   scripts/sync-site-engine.sh [path-to-site-engine]      (default: ../site-engine, a sibling checkout)
# Needs the engine built (dist/catalog.json): run `npm run build` there first.
set -euo pipefail
cd "$(dirname "$0")/.."
engine="${1:-../site-engine}"
[ -f "$engine/dist/catalog.json" ] || { echo "missing $engine/dist/catalog.json: build the engine first (npm run build)" >&2; exit 1; }
mkdir -p plugins/site tests/Qodalis.Server.Tests/site-vectors
cp "$engine/dist/catalog.json" plugins/site/catalog.json
cp "$engine/vectors/validation.json" "$engine/vectors/normalize.json" tests/Qodalis.Server.Tests/site-vectors/
node -e 'process.stdout.write(require(process.argv[1]).version + "\n")' "$(cd "$engine" && pwd)/package.json" > plugins/site/engine-version.txt
echo "site engine $(cat plugins/site/engine-version.txt) synced from $engine"
