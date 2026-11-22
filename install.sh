#!/usr/bin/env bash
# Install the prebuilt or freshly built hwp-ai binary into ~/.local/bin.
# Supported systems: Linux x86_64, Linux aarch64/arm64, macOS arm64, macOS x86_64.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TARGET_DIR="$HOME/.local/bin"
TARGET_BIN="$TARGET_DIR/hwp-ai"

OS_NAME="$(uname -s)"
ARCH_NAME="$(uname -m)"
case "$OS_NAME/$ARCH_NAME" in
  Linux/x86_64)          RID="linux-x64" ;;
  Linux/aarch64|Linux/arm64) RID="linux-arm64" ;;
  Darwin/arm64)          RID="osx-arm64" ;;
  Darwin/x86_64)         RID="osx-x64" ;;
  *)
    echo "error: unsupported system: $OS_NAME $ARCH_NAME" >&2
    exit 1
    ;;
esac

if [ "$OS_NAME" = "Darwin" ]; then
  SHELL_RC="~/.zshrc"
  case "${SHELL:-}" in
    */bash) SHELL_RC="~/.bash_profile" ;;
  esac
else
  SHELL_RC="~/.bashrc"
  case "${SHELL:-}" in
    */zsh) SHELL_RC="~/.zshrc" ;;
  esac
fi

SRC_BIN=""
for candidate in \
  "$SCRIPT_DIR/hwp-ai" \
  "$SCRIPT_DIR/bin/hwp-ai" \
  "$SCRIPT_DIR/publish/$RID/hwp-ai" \
  "$SCRIPT_DIR/src/HwpAi.Cli/bin/Release/net8.0/$RID/publish/hwp-ai" \
  "$SCRIPT_DIR/bin/Release/net8.0/$RID/publish/hwp-ai"; do
  if [ -f "$candidate" ] && [ -x "$candidate" ]; then
    SRC_BIN="$candidate"
    break
  fi
done

if [ -z "$SRC_BIN" ]; then
  if command -v dotnet >/dev/null 2>&1; then
    echo "Prebuilt hwp-ai binary not found; building $RID with dotnet publish..."
    (cd "$SCRIPT_DIR" && dotnet publish src/HwpAi.Cli -c Release -r "$RID" --self-contained true \
      -p:PublishSingleFile=true -nologo -o "publish/$RID")
    SRC_BIN="$SCRIPT_DIR/publish/$RID/hwp-ai"
  else
    echo "error: prebuilt hwp-ai binary not found and dotnet SDK is not installed." >&2
    exit 1
  fi
fi

# Verify the checksum when SHA256SUMS.txt sits next to the binary or in the package root.
sha256_of() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | awk '{print $1}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$1" | awk '{print $1}'
  else
    return 1
  fi
}

SUMS=""
for candidate in "$(dirname "$SRC_BIN")/SHA256SUMS.txt" "$SCRIPT_DIR/SHA256SUMS.txt"; do
  if [ -f "$candidate" ]; then
    SUMS="$candidate"
    break
  fi
done

if [ -n "$SUMS" ]; then
  if sha256_of "$SRC_BIN" >/dev/null 2>&1; then
    ACTUAL="$(sha256_of "$SRC_BIN")"
    EXPECTED="$(awk '$2 == "hwp-ai" || $2 == "*hwp-ai" {print $1; exit}' "$SUMS")"
    if [ -z "$EXPECTED" ]; then
      echo "Checksum file found but it has no entry for the hwp-ai binary; skipping verification."
    elif [ "$EXPECTED" = "$ACTUAL" ]; then
      echo "[OK] Checksum verified."
    else
      echo "error: checksum mismatch for $SRC_BIN" >&2
      exit 1
    fi
  else
    echo "No sha256sum or shasum found; skipping checksum verification."
  fi
fi

# Install through a temporary file so an existing symbolic link at the target is never followed.
mkdir -p "$TARGET_DIR"
TMP_BIN="$TARGET_BIN.tmp.$$"
trap 'rm -f "$TMP_BIN"' EXIT
install -m 0755 "$SRC_BIN" "$TMP_BIN"
mv -f "$TMP_BIN" "$TARGET_BIN"
trap - EXIT

if [ "$OS_NAME" = "Darwin" ]; then
  xattr -d com.apple.quarantine "$TARGET_BIN" 2>/dev/null || true
fi

echo "[OK] Installed: $TARGET_BIN ($RID)"

case ":${PATH}:" in
  *":$TARGET_DIR:"*)
    echo "$TARGET_DIR is already in PATH."
    echo "Run 'hwp-ai help' to verify."
    ;;
  *)
    echo ""
    echo "Note: $TARGET_DIR is not in your current PATH."
    echo "Run the following commands to add it:"
    echo ""
    echo "  echo 'export PATH=\"\$HOME/.local/bin:\$PATH\"' >> $SHELL_RC"
    echo "  source $SHELL_RC"
    ;;
esac
