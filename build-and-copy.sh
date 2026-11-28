#!/bin/bash
# Builds PhotinoNETUtils and copies its DLL and npm tarball into the configured projects.
#
# Create build-and-copy.config.json (git-ignored) from build-and-copy.config.example.json:
#
#   {
#     "libsDirectory": "Libs",
#     "userInterfaceDirectory": "UserInterface",
#     "targets": [
#       { "name": "MyApp", "path": "../MyApp/MyApp" }
#     ]
#   }
#
# Each target gets:
#
#   <target>/<libsDirectory>/PhotinoNETUtils.dll
#   <target>/<libsDirectory>/PhotinoNETUtils.Generators.dll
#   <target>/<libsDirectory>/photino-net-utils-bridge-<version>.tgz
#   <target>/<libsDirectory>/photino-net-utils-site-<version>.tgz
#   <target>/<libsDirectory>/CodeGen/<rid>/PhotinoNETUtils.CodeGen[.exe]
#
# The "@photino-net-utils/bridge" dependency in <target>/<userInterfaceDirectory>/package.json and
# the "@photino-net-utils/site" dependency in the target's Site/package.json are updated to point at
# those tarballs, unless the file does not exist.
#
# Usage:
#   ./build-and-copy.sh [--config FILE] [--skip-npm] [--skip-target-install]

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CONFIG="$ROOT/build-and-copy.config.json"
SKIP_NPM=0
SKIP_TARGET_INSTALL=0

usage() {
    sed -n '2,27p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --config)
            CONFIG="$2"
            shift 2
            ;;
        --skip-npm)
            SKIP_NPM=1
            shift
            ;;
        --skip-target-install)
            SKIP_TARGET_INSTALL=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Unknown argument: $1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

PROJECT="$ROOT/PhotinoNETUtils/PhotinoNETUtils.csproj"
UI="$ROOT/UserInterface"
NPM_MANIFEST="$UI/package.json"
SITE="$ROOT/Site"
READ_CONFIG="$ROOT/scripts/read-config.mjs"
SET_DEPENDENCY="$ROOT/scripts/set-bridge-dependency.mjs"
UPDATE_LOCK="$ROOT/scripts/update-lock-integrity.mjs"

[[ -f "$PROJECT" ]] || { echo "Project not found: $PROJECT" >&2; exit 1; }
[[ -f "$NPM_MANIFEST" ]] || { echo "npm package not found: $UI" >&2; exit 1; }
[[ -f "$CONFIG" ]] || {
    echo "Config not found: $CONFIG" >&2
    echo "Copy build-and-copy.config.example.json to build-and-copy.config.json and edit it." >&2
    exit 1
}

LIBRARY_VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$PROJECT" | head -n 1)"
NPM_VERSION="$(cd "$UI" && node -p "require('./package.json').version")"

if [[ -z "$LIBRARY_VERSION" ]]; then
    echo "Could not read <Version> from $PROJECT" >&2
    exit 1
fi

if [[ "$LIBRARY_VERSION" != "$NPM_VERSION" ]]; then
    echo "Warning: version mismatch: library $LIBRARY_VERSION, npm package $NPM_VERSION" >&2
fi

echo "Building PhotinoNETUtils $LIBRARY_VERSION (Release)..."
dotnet build "$PROJECT" -c Release --nologo

DLL="$ROOT/PhotinoNETUtils/bin/Release/net11.0/PhotinoNETUtils.dll"
[[ -f "$DLL" ]] || { echo "DLL not found: $DLL" >&2; exit 1; }

GENERATOR="$ROOT/PhotinoNETUtils.Generators/bin/Release/netstandard2.0/PhotinoNETUtils.Generators.dll"
[[ -f "$GENERATOR" ]] || { echo "Generator not found: $GENERATOR" >&2; exit 1; }

CODEGEN_PROJECT="$ROOT/PhotinoNETUtils.CodeGen/PhotinoNETUtils.CodeGen.csproj"
CODEGEN_RIDS=("linux-x64" "win-x64")
echo "Building the TypeScript settings generator (${CODEGEN_RIDS[*]})..."
for RID in "${CODEGEN_RIDS[@]}"; do
    CODEGEN_OUT="$ROOT/PhotinoNETUtils.CodeGen/bin/Release/$RID/publish"
    dotnet publish "$CODEGEN_PROJECT" -c Release -r "$RID" -o "$CODEGEN_OUT" --nologo
    [[ $? -eq 0 ]] || { echo "code generator publish failed ($RID)" >&2; exit 1; }
    if [[ "$RID" == win-* ]]; then
        CODEGEN_BIN="$CODEGEN_OUT/PhotinoNETUtils.CodeGen.exe"
    else
        CODEGEN_BIN="$CODEGEN_OUT/PhotinoNETUtils.CodeGen"
    fi
    [[ -f "$CODEGEN_BIN" ]] || { echo "Code generator not found: $CODEGEN_BIN" >&2; exit 1; }
done

TGZ_NAME="photino-net-utils-bridge-$NPM_VERSION.tgz"
TGZ="$UI/$TGZ_NAME"

SITE_VERSION="$(cd "$SITE" && node -p "require('./package.json').version")"
SITE_TGZ_NAME="photino-net-utils-site-$SITE_VERSION.tgz"
SITE_TGZ="$SITE/$SITE_TGZ_NAME"

if [[ "$SKIP_NPM" -eq 0 ]]; then
    if [[ ! -d "$UI/node_modules" ]]; then
        echo "Installing the npm package dependencies..."
        (cd "$UI" && npm install --no-audit --no-fund)
    fi

    echo "Packing $TGZ_NAME..."
    (cd "$UI" && npm run pack)

    echo "Packing $SITE_TGZ_NAME..."
    (cd "$SITE" && npm run pack)
fi

[[ -f "$TGZ" ]] || { echo "npm tarball not found: $TGZ" >&2; exit 1; }
[[ -f "$SITE_TGZ" ]] || { echo "npm tarball not found: $SITE_TGZ" >&2; exit 1; }

# cmp is not installed in every bash (Git Bash and MSYS2, for one), so the comparison is a hash:
# sha256sum, then the macOS shasum, then POSIX cksum.
file_hash() {
    if command -v sha256sum >/dev/null 2>&1; then sha256sum < "$1"
    elif command -v shasum >/dev/null 2>&1; then shasum -a 256 < "$1"
    else cksum < "$1"
    fi
}
while IFS=$'\t' read -r NAME TARGET LIBS UI_DIR; do
    [[ -n "$NAME" ]] || continue

    # A target path in the config is relative to this repository, not to wherever the script was
    # started from. node reports an absolute path already, in POSIX form on Linux and macOS and in
    # "C:/..." form under MSYS2, where the drive letter would otherwise read as a folder name.
    if [[ "$TARGET" = /* || "$TARGET" =~ ^[A-Za-z]:/ ]]; then TARGET_ROOT="$TARGET"; else TARGET_ROOT="$ROOT/$TARGET"; fi

    if [[ ! -d "$TARGET_ROOT" ]]; then
        echo "Skipping $NAME: $TARGET_ROOT does not exist" >&2
        continue
    fi

    LIB_DIR="$TARGET_ROOT/$LIBS"
    mkdir -p "$LIB_DIR"

    DEST_DLL="$LIB_DIR/PhotinoNETUtils.dll"
    if [[ ! -f "$DEST_DLL" ]] || [[ "$(file_hash "$DLL")" != "$(file_hash "$DEST_DLL")" ]]; then
        cp -f "$DLL" "$DEST_DLL"
    fi

    DEST_GENERATOR="$LIB_DIR/PhotinoNETUtils.Generators.dll"
    if [[ ! -f "$DEST_GENERATOR" ]] || [[ "$(file_hash "$GENERATOR")" != "$(file_hash "$DEST_GENERATOR")" ]]; then
        cp -f "$GENERATOR" "$DEST_GENERATOR"
    fi

    rm -rf "$LIB_DIR/CodeGen"
    for RID in "${CODEGEN_RIDS[@]}"; do
        mkdir -p "$LIB_DIR/CodeGen/$RID"
        if [[ "$RID" == win-* ]]; then
            CODEGEN_BIN="$ROOT/PhotinoNETUtils.CodeGen/bin/Release/$RID/publish/PhotinoNETUtils.CodeGen.exe"
        else
            CODEGEN_BIN="$ROOT/PhotinoNETUtils.CodeGen/bin/Release/$RID/publish/PhotinoNETUtils.CodeGen"
        fi
        cp -f "$CODEGEN_BIN" "$LIB_DIR/CodeGen/$RID/"
    done
    # A checkout that lost the executable bit would fail with "Permission denied" on the next build.
    chmod +x "$LIB_DIR/CodeGen/linux-x64/PhotinoNETUtils.CodeGen" 2>/dev/null || true
    for old in "$LIB_DIR"/photino-net-utils-bridge-*.tgz; do        [[ -e "$old" ]] || continue
        [[ "$(basename "$old")" == "$TGZ_NAME" ]] || rm -f "$old"
    done
    cp -f "$TGZ" "$LIB_DIR/$TGZ_NAME"

    for old in "$LIB_DIR"/photino-net-utils-site-*.tgz; do        [[ -e "$old" ]] || continue
        [[ "$(basename "$old")" == "$SITE_TGZ_NAME" ]] || rm -f "$old"
    done
    cp -f "$SITE_TGZ" "$LIB_DIR/$SITE_TGZ_NAME"

    APP_UI="$TARGET_ROOT/$UI_DIR"
    APP_MANIFEST="$APP_UI/package.json"

    if [[ -f "$APP_MANIFEST" ]]; then
        node "$SET_DEPENDENCY" "$APP_MANIFEST" "$LIB_DIR" "$TGZ_NAME"
        node "$UPDATE_LOCK" "$APP_UI/package-lock.json" '@photino-net-utils/bridge' "$TGZ"

        if [[ "$SKIP_TARGET_INSTALL" -eq 0 ]]; then
            rm -rf "$APP_UI/node_modules/@photino-net-utils/bridge"
            echo "Installing the shared bridge in $APP_UI..."
            (cd "$APP_UI" && npm install --force --no-audit --no-fund)
        fi
    fi

    # A project that has a site takes its pages from the shared package, so only its own data travels
    # with it. The site sits next to the project folder, not inside it.
    APP_SITE="$TARGET_ROOT/Site"
    if [[ ! -f "$APP_SITE/package.json" ]]; then
        APP_SITE="$(dirname "$TARGET_ROOT")/Site"
    fi

    if [[ -f "$APP_SITE/package.json" ]]; then
        node "$SET_DEPENDENCY" "$APP_SITE/package.json" "$LIB_DIR" "$SITE_TGZ_NAME" '@photino-net-utils/site'
        node "$UPDATE_LOCK" "$APP_SITE/package-lock.json" '@photino-net-utils/site' "$SITE_TGZ"

        if [[ "$SKIP_TARGET_INSTALL" -eq 0 ]]; then
            rm -rf "$APP_SITE/node_modules/@photino-net-utils/site"
            echo "Installing the shared site in $APP_SITE..."
            (cd "$APP_SITE" && npm install --force --no-audit --no-fund)
        fi
    fi

    echo "Copied to $LIB_DIR"
done < <(node "$READ_CONFIG" "$CONFIG")

echo "Done."
