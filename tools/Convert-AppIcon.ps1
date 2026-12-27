# Requires Node.js and sharp (see docs/design/icon-concepts.md).
# From the repository root:
# npm install --prefix artifacts/icon-tools --no-save --package-lock=false sharp@0.35.4
$ErrorActionPreference = 'Stop'
& node (Join-Path $PSScriptRoot 'convert-app-icon.cjs')
if ($LASTEXITCODE -ne 0) { throw "Icon generation failed (node exit code $LASTEXITCODE)." }
