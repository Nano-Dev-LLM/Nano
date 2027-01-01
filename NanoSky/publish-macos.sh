#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

RID="${1:-maccatalyst-arm64}"
OUT="$ROOT/dist/NanoSky-macOS-$RID"

rm -rf "$ROOT/NanoSky.Maui/bin" "$ROOT/NanoSky.Maui/obj" "$ROOT/NanoSky.Core/bin" "$ROOT/NanoSky.Core/obj" "$OUT"

dotnet publish NanoSky.Maui/NanoSky.Maui.csproj \
  -c Release \
  -f net10.0-maccatalyst \
  -r "$RID" \
  -p:SelfContained=true \
  -o "$OUT"

echo "Done! Self-contained macOS bundle published to: $OUT"
