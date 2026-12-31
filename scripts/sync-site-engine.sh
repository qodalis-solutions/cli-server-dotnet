#!/usr/bin/env bash
# Copies what this repo takes from the site engine (@qodalis/site-engine): the block catalogue, the page templates and the default theme
# (all three embedded in the plugin), the ten bundled themes (packed into plugins/site/bundled-themes, embedded),
# the vectors (npm-tarballs, validation, normalization, parts, theme, warnings, data, markdown-lite, template, render, site-theme, site-scripts, site-actions, site-texts; embedded in the tests) and the engine's version.
#   scripts/sync-site-engine.sh [path-to-site-engine]      (default: ../site-engine, a sibling checkout)
# Needs the engine built (dist/catalog.json): run `npm run build` there first.
set -euo pipefail
cd "$(dirname "$0")/.."
engine="${1:-../site-engine}"
[ -f "$engine/dist/catalog.json" ] || { echo "missing $engine/dist/catalog.json: build the engine first (npm run build)" >&2; exit 1; }
mkdir -p plugins/site tests/Qodalis.Server.Tests/site-vectors
cp "$engine/dist/catalog.json" plugins/site/catalog.json
vectors=tests/Qodalis.Server.Tests/site-vectors
rm -rf "$vectors"
mkdir -p "$vectors/data" "$vectors/template" "$vectors/render" "$vectors/site-theme" "$vectors/site-scripts" "$vectors/site-actions" "$vectors/site-texts"
cp "$engine/vectors/validation.json" "$engine/vectors/normalize.json" "$engine/vectors/markdown-lite.json" "$engine/vectors/parts.json" "$engine/vectors/theme.json" "$engine/vectors/warnings.json" "$vectors/"
# the npm tarball corpus (the strict tarball reader, src/Qodalis.Server/Plugins/NpmTarball.cs): read by NpmTarballCorpusTests
cp "$engine/vectors/npm-tarballs.json" "$vectors/"
cp "$engine/vectors/data/"*.json "$vectors/data/"
cp "$engine/vectors/template/"*.json "$vectors/template/"
cp "$engine/vectors/render/"*.json "$vectors/render/"
# the site theme vectors: packages, zip, packs, svg, css, block markup, script forms, template check (read by the package reader tests); build.json and template-render.json need the renderer and are copied but not read
cp "$engine/vectors/site-theme/"*.json "$vectors/site-theme/"
# the owner-script, site-action and site-text vectors (the engine's site scripts, actions and texts): copied whole; this server has no such feature yet, so only the plan rule of site-scripts/build.json is read
cp "$engine/vectors/site-scripts/"*.json "$vectors/site-scripts/"
cp "$engine/vectors/site-actions/"*.json "$vectors/site-actions/"
cp "$engine/vectors/site-texts/"*.json "$vectors/site-texts/"
node -e 'process.stdout.write(require(process.argv[1]).version + "\n")' "$(cd "$engine" && pwd)/package.json" > plugins/site/engine-version.txt
node -e '
const e = require(process.argv[1] + "/dist/index.js");
const fs = require("fs");
fs.writeFileSync("plugins/site/templates.json", JSON.stringify(e.templates, null, 2) + "\n");
fs.writeFileSync("plugins/site/default-theme.json", JSON.stringify(e.defaultTheme, null, 2) + "\n");
' "$(cd "$engine" && pwd)"
# the ten bundled themes, packed with the engine's own command (embedded in the plugin as bundled-themes/<id>-<version>.zip, installed at start)
if [ -f "$engine/dist/bin.js" ]; then
  rm -rf plugins/site/bundled-themes
  mkdir -p plugins/site/bundled-themes
  for id in harbor lumen quill atlas ember folio market summit verde manual; do
    [ -f "$engine/themes/$id/theme.json" ] || { echo "missing theme $engine/themes/$id" >&2; exit 1; }
    node "$engine/dist/bin.js" theme pack "$engine/themes/$id" --out plugins/site/bundled-themes > /dev/null
  done
else
  echo "warning: $engine/dist/bin.js is missing, the bundled themes were not packed" >&2
fi
echo "site engine $(cat plugins/site/engine-version.txt) synced from $engine"
