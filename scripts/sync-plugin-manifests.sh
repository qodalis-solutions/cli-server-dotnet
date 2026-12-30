#!/usr/bin/env bash
# Writes plugins/<name>/qodalis.json from the settings each plugin entry declares in C# (the equivalent of server-node's `npm run sync:plugin-config`).
# A hand-written "setup" block in an existing file is kept. PluginManifestFilesTests fails when a file is behind its code.
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-LatestMajor}"
QD_SYNC_PLUGIN_MANIFESTS=1 dotnet test tests/Qodalis.Server.Tests/Qodalis.Server.Tests.csproj --filter "FullyQualifiedName~PluginManifestFilesTests" --nologo
