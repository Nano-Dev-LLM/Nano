#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
OUT_DIR="${SCRIPT_DIR}/dist/linux-x64"
rm -rf "${OUT_DIR}"
dotnet publish "${SCRIPT_DIR}/NanoSky.Linux/NanoSky.Linux.csproj" \
  -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=false \
  -o "${OUT_DIR}"
echo "Published NanoSky Linux self-contained bundle to ${OUT_DIR}"
echo "Run: ${OUT_DIR}/NanoSky.Linux"
echo "Optional Linux desktop tools: xdotool, scrot (or imagemagick import), xclip, arecord/aplay"
