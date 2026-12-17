#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ASSETS_DIR="${ROOT_DIR}/Assets3D"
RAW_DIR="${ASSETS_DIR}/raw"
COOKED_DIR="${ASSETS_DIR}/cooked"

mkdir -p "${RAW_DIR}/Sponza" "${RAW_DIR}/Bistro" "${RAW_DIR}/KayKit" "${COOKED_DIR}"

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

echo "[sundex] Downloading KayKit Medieval Hexagon Pack (building_home_B_red, commit 84fa4e9)..."
if [ ! -f "${RAW_DIR}/KayKit/building_home_B_red.gltf" ]; then
    CLONE_DIR="$(mktemp -d)"
    git -C "${CLONE_DIR}" init --quiet
    git -C "${CLONE_DIR}" remote add origin https://github.com/KayKit-Game-Assets/KayKit-Medieval-Hexagon-Pack-1.0.git
    git -C "${CLONE_DIR}" fetch --depth 1 --filter=blob:none --quiet origin 84fa4e91af6a88989be7c99e0891cede11f2ca38
    git -C "${CLONE_DIR}" sparse-checkout set --no-cone \
        /addons/kaykit_medieval_hexagon_pack/Assets/gltf/buildings/red/building_home_B_red.gltf \
        /addons/kaykit_medieval_hexagon_pack/Assets/gltf/buildings/red/building_home_B_red.bin \
        /addons/kaykit_medieval_hexagon_pack/Assets/gltf/buildings/red/hexagons_medieval.png
    git -C "${CLONE_DIR}" checkout --quiet FETCH_HEAD
    cp "${CLONE_DIR}/addons/kaykit_medieval_hexagon_pack/Assets/gltf/buildings/red/building_home_B_red.gltf" \
       "${CLONE_DIR}/addons/kaykit_medieval_hexagon_pack/Assets/gltf/buildings/red/building_home_B_red.bin" \
       "${CLONE_DIR}/addons/kaykit_medieval_hexagon_pack/Assets/gltf/buildings/red/hexagons_medieval.png" \
       "${RAW_DIR}/KayKit/"
    rm -rf "${CLONE_DIR}"
fi

echo "[sundex] Cooking Sponza..."
if [ -f "${RAW_DIR}/Sponza/Sponza.gltf" ]; then
    dotnet run --project "${ROOT_DIR}/src/Tools/Sundex.Cook/Sundex.Cook.csproj" -- cook scene "${RAW_DIR}/Sponza" "${COOKED_DIR}/Sponza"
fi

echo "[sundex] Cooking Bistro..."
if [ -d "${RAW_DIR}/Bistro" ] && [ -n "$(ls -A "${RAW_DIR}/Bistro" 2>/dev/null)" ]; then
    dotnet run --project "${ROOT_DIR}/src/Tools/Sundex.Cook/Sundex.Cook.csproj" -- cook scene "${RAW_DIR}/Bistro" "${COOKED_DIR}/Bistro"
fi

echo "[sundex] Cooking KayKit..."
if [ -f "${RAW_DIR}/KayKit/building_home_B_red.gltf" ]; then
    dotnet run --project "${ROOT_DIR}/src/Tools/Sundex.Cook/Sundex.Cook.csproj" -- cook scene "${RAW_DIR}/KayKit" "${COOKED_DIR}/KayKit"
fi

echo "[sundex] Done. Cooked assets in ${COOKED_DIR}"
