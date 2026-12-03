#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ASSETS_DIR="${ROOT_DIR}/Assets3D"
RAW_DIR="${ASSETS_DIR}/raw"
COOKED_DIR="${ASSETS_DIR}/cooked"

mkdir -p "${RAW_DIR}/Sponza" "${RAW_DIR}/Bistro" "${COOKED_DIR}"

echo "[sundex] Downloading Khronos Sponza..."
if [ ! -f "${RAW_DIR}/Sponza/Sponza.gltf" ]; then
    # A sparse, blobless clone fetches only the Sponza folder, not the whole sample repository.
    CLONE_DIR="$(mktemp -d)"
    git clone --depth 1 --filter=blob:none --sparse --quiet \
        https://github.com/KhronosGroup/glTF-Sample-Assets.git "${CLONE_DIR}"
    git -C "${CLONE_DIR}" sparse-checkout set Models/Sponza/glTF
    cp -r "${CLONE_DIR}/Models/Sponza/glTF/." "${RAW_DIR}/Sponza/"
    rm -rf "${CLONE_DIR}"
fi

echo "[sundex] Downloading Amazon Lumberyard Bistro (glTF)..."
if [ ! -f "${RAW_DIR}/Bistro/Bistro.gltf" ] && [ ! -f "${RAW_DIR}/Bistro/Bistro.glb" ]; then
    if [ -n "${BISTRO_URL:-}" ]; then
        curl -fsSL "${BISTRO_URL}" -o "${RAW_DIR}/Bistro/bistro.zip"
        unzip -oq "${RAW_DIR}/Bistro/bistro.zip" -d "${RAW_DIR}/Bistro"
    else
        echo "[sundex] Set BISTRO_URL to a glTF/GLB Bistro archive URL if not already placed in ${RAW_DIR}/Bistro."
    fi
fi

echo "[sundex] Cooking Sponza..."
if [ -f "${RAW_DIR}/Sponza/Sponza.gltf" ]; then
    dotnet run --project "${ROOT_DIR}/Tools/Sundex.Cook/Sundex.Cook.csproj" -- cook scene "${RAW_DIR}/Sponza" "${COOKED_DIR}/Sponza"
fi

echo "[sundex] Cooking Bistro..."
if [ -d "${RAW_DIR}/Bistro" ] && [ -n "$(ls -A "${RAW_DIR}/Bistro" 2>/dev/null)" ]; then
    dotnet run --project "${ROOT_DIR}/Tools/Sundex.Cook/Sundex.Cook.csproj" -- cook scene "${RAW_DIR}/Bistro" "${COOKED_DIR}/Bistro"
fi

echo "[sundex] Done. Cooked assets in ${COOKED_DIR}"
