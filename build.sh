#!/usr/bin/env bash
#
# build.sh — build and deploy the Olden Era Custom Language plugin.
#
# Usage:
#   ./build.sh "/path/to/Heroes of Might and Magic Olden Era"
#   GAME_DIR="/path/to/game" ./build.sh
#
# Requirements: .NET 6 SDK or newer, BepInEx already installed and launched
# at least once (so BepInEx/interop and BepInEx/core exist).
#
set -euo pipefail

# --------------------------------------------------------------------------
# Configuration
# --------------------------------------------------------------------------
GAME_DIR="${GAME_DIR:-${1:-}}"
WORKSPACE_DIR="${WORKSPACE_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)}"
CONFIGURATION="${CONFIGURATION:-Release}"
PROJECT_NAME="OldenEraCustomLanguage"
# Pin to the same BepInEx build the community deobfuscation pack ships.
BEPINEX_PACKAGE_VERSION="${BEPINEX_PACKAGE_VERSION:-6.0.0-be.755}"

# --------------------------------------------------------------------------
# Helpers
# --------------------------------------------------------------------------
log()  { printf '\033[1;34m[build]\033[0m %s\n' "$*"; }
die()  { printf '\033[1;31m[error]\033[0m %s\n' "$*" >&2; exit 1; }
require_cmd() { command -v "$1" >/dev/null 2>&1 || die "'$1' not found in PATH. $2"; }

# --------------------------------------------------------------------------
# Preflight
# --------------------------------------------------------------------------
preflight() {
  require_cmd dotnet "Install the .NET SDK (6+) from https://dotnet.microsoft.com/download"

  [[ -n "$GAME_DIR" ]] || die "GAME_DIR not set. Usage: ./build.sh /path/to/game  (or export GAME_DIR=...)"
  [[ -d "$GAME_DIR" ]] || die "GAME_DIR does not exist: $GAME_DIR"

  INTEROP_DIR="$GAME_DIR/BepInEx/interop"
  CORE_DIR="$GAME_DIR/BepInEx/core"
  [[ -d "$INTEROP_DIR" ]] || die "No interop folder at $INTEROP_DIR -- install BepInEx and launch the game once first."
  [[ -f "$CORE_DIR/0Harmony.dll" ]] || die "0Harmony.dll not found under $CORE_DIR -- is BepInEx actually installed there?"

  PLUGINS_DIR="$GAME_DIR/BepInEx/plugins"
  mkdir -p "$PLUGINS_DIR"

  log "Game dir:    $GAME_DIR"
  log "Interop dir: $INTEROP_DIR"
  log "Plugins dir: $PLUGINS_DIR"
}

ensure_nuget_config() {
  local cfg="$WORKSPACE_DIR/nuget.config"
  [[ -f "$cfg" ]] && return
  log "Writing nuget.config..."
  cat > "$cfg" << 'EOF'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="bepinex" value="https://nuget.bepinex.dev/v3/index.json" />
  </packageSources>
</configuration>
EOF
}

write_csproj() {
  local dir="$WORKSPACE_DIR/$PROJECT_NAME"
  local csproj="$dir/$PROJECT_NAME.csproj"
  mkdir -p "$dir"

  if [[ -f "$csproj" ]]; then
    log "csproj already exists, skipping generation."
    return
  fi

  log "Writing $PROJECT_NAME.csproj..."
  cat > "$csproj" << EOF
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net6.0</TargetFramework>
    <AssemblyName>$PROJECT_NAME</AssemblyName>
    <Version>1.0.0</Version>
    <LangVersion>latest</LangVersion>
    <Nullable>disable</Nullable>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>

    <RestoreAdditionalProjectSources>https://nuget.bepinex.dev/v3/index.json</RestoreAdditionalProjectSources>

    <GameDir Condition="'\$(OS)' == 'Windows_NT'">C:/Program Files (x86)/Steam/steamapps/common/Heroes of Might and Magic Olden Era</GameDir>
    <GameDir Condition="'\$(OS)' != 'Windows_NT'">\$(HOME)/.steam/steam/steamapps/common/Heroes of Might and Magic Olden Era</GameDir>
    <InteropDir>\$(GameDir)/BepInEx/interop</InteropDir>
    <CoreDir>\$(GameDir)/BepInEx/core</CoreDir>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="BepInEx.Unity.IL2CPP" Version="$BEPINEX_PACKAGE_VERSION" />
  </ItemGroup>

  <ItemGroup>
    <Reference Include="0Harmony">
      <HintPath>\$(CoreDir)/0Harmony.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Il2Cppmscorlib">
      <HintPath>\$(InteropDir)/Il2Cppmscorlib.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Il2CppSystem.Core">
      <HintPath>\$(InteropDir)/Il2CppSystem.Core.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.CoreModule">
      <HintPath>\$(InteropDir)/UnityEngine.CoreModule.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.UIModule">
      <HintPath>\$(InteropDir)/UnityEngine.UIModule.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.UI">
      <HintPath>\$(InteropDir)/UnityEngine.UI.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Unity.TextMeshPro">
      <HintPath>\$(InteropDir)/Unity.TextMeshPro.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Hex">
      <HintPath>\$(InteropDir)/Hex.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Hex.Shared">
      <HintPath>\$(InteropDir)/Hex.Shared.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>

</Project>
EOF
}

build_project() {
  local dir="$WORKSPACE_DIR/$PROJECT_NAME"
  log "Restoring..."
  dotnet restore "$dir/$PROJECT_NAME.csproj" || die "Restore failed."
  log "Building ($CONFIGURATION)..."
  dotnet build "$dir/$PROJECT_NAME.csproj" -c "$CONFIGURATION" -p:GameDir="$GAME_DIR" || die "Build failed."
}

deploy_project() {
  local built_dll
  built_dll=$(find "$WORKSPACE_DIR/$PROJECT_NAME/bin/$CONFIGURATION" -maxdepth 3 -name "$PROJECT_NAME.dll" | head -n1)
  [[ -n "$built_dll" ]] || die "Could not find built DLL under bin/$CONFIGURATION."

  local target_dir="$PLUGINS_DIR/$PROJECT_NAME"
  mkdir -p "$target_dir"
  cp -f "$built_dll" "$target_dir/"

  # Your lang/ folder -- copied on first deploy only, never overwritten
  # afterwards, so rebuilding never touches your translation files.
  if [[ -d "$WORKSPACE_DIR/$PROJECT_NAME/lang" && ! -d "$target_dir/lang" ]]; then
    cp -rf "$WORKSPACE_DIR/$PROJECT_NAME/lang" "$target_dir/"
  fi

  log "Deployed -> $target_dir/$PROJECT_NAME.dll"
  log "Drop your translation into: $target_dir/lang/<your-language>/"
}

main() {
  preflight
  ensure_nuget_config
  write_csproj
  build_project
  deploy_project

  echo
  log "Done. Launch the game and check BepInEx/LogOutput.log for '$PROJECT_NAME' load messages."
}

main "$@"
