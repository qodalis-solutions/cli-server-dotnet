#!/usr/bin/env bash
# Builds the files of the demo site with the real site engine and stores them in demo/site-build/build.json (an embedded resource of the demo, uploaded by DemoSiteSeed).
#
# This server never renders a site, so the demo cannot make its own files. The script
#   1. builds the demo and runs it once with QD_DEMO_SITE_DUMP_BUNDLE=<file>: the demo seeds the site into a throw-away database (QD_DEMO_DB), writes the bundle (the engine's
#      input) there and exits (nothing keeps running);
#   2. replaces what differs from one run to the next (the id of the guestbook form, which is part of its collection, and the dates) with fixed placeholders, so the build is stable;
#   3. builds the bundle with the engine (`buildSite` of @qodalis/site-engine, the same function as `site-engine build`);
#   4. writes { engine, files } to demo/site-build/build.json.
# At start the demo seeds the site again with the ids of its own database, asks the server for the stamp of that bundle as a client does, replaces the placeholder of the form's id in
# the files with the live one and uploads them to POST /versions. Run it again (and commit the file) after a change of the seeded pages (demo/DemoSiteSeed.cs) or of the engine.
#   scripts/build-demo-site.sh [path-to-site-engine]      (default: ../site-engine, a sibling checkout; needs `npm run build` done there)
set -euo pipefail
cd "$(dirname "$0")/.."
engine="$(cd "${1:-../site-engine}" && pwd)"
[ -f "$engine/dist/index.js" ] || { echo "missing $engine/dist/index.js: build the engine first (npm run build)" >&2; exit 1; }
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-LatestMajor}"
dotnet build demo/Demo.csproj --nologo -v q >/dev/null
(cd demo && QD_DEMO_DB="$work/site.db" QD_DEMO_SITE_DUMP_BUNDLE="$work/bundle.json" ASPNETCORE_URLS="http://127.0.0.1:0" timeout 120 dotnet bin/Debug/net10.0/Demo.dll >"$work/demo.log" 2>&1) || true
[ -s "$work/bundle.json" ] || { echo "the demo wrote no bundle; see its log:" >&2; tail -20 "$work/demo.log" >&2; exit 1; }
node - "$engine" "$work/bundle.json" demo/site-build/build.json <<'JS'
const [, , engineDir, bundleFile, outFile] = process.argv;
const fs = require('fs');
const engine = require(engineDir + '/dist/index.js');
let text = fs.readFileSync(bundleFile, 'utf8');
const bundle = JSON.parse(text);
const form = (bundle.forms || [])[0];
const FORM = 'demoguestbook0000000000000';
if (form) text = text.split(form.id.toLowerCase()).join(FORM).split(form.id).join(FORM.toUpperCase());
const fixed = JSON.parse(text);
for (const p of fixed.pages) p.updatedAt = '2026-12-30T00:00:00.000Z';
const built = engine.buildSite(fixed);
fs.mkdirSync(require('path').dirname(outFile), { recursive: true });
const files = built.files.map((f) => ({ path: f.path, contentType: f.contentType, content: f.content, ...(f.status ? { status: f.status } : {}) }));
fs.writeFileSync(outFile, JSON.stringify({ engine: require(engineDir + '/package.json').version, files }, null, 2) + '\n');
console.log(`demo site: ${files.length} files built with site engine ${require(engineDir + '/package.json').version} -> ${outFile}`);
JS
