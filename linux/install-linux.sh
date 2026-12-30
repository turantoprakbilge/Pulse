#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
BIN_DIR="$HOME/.local/bin"
APP_DIR="$HOME/.local/share/applications"
ICON_DIR="$HOME/.local/share/icons/hicolor/512x512/apps"

mkdir -p "$BIN_DIR" "$APP_DIR" "$ICON_DIR"
chmod +x "$SCRIPT_DIR/sysdeck.py"
cp -f "$REPO_DIR/sysdeck-512.png" "$ICON_DIR/sysdeck.png"

cat > "$BIN_DIR/sysdeck" <<EOF
#!/usr/bin/env bash
export PATH="\$HOME/.local/bin:\$PATH"
exec /usr/bin/python3 "$SCRIPT_DIR/sysdeck.py" "\$@"
EOF
chmod +x "$BIN_DIR/sysdeck"

cat > "$APP_DIR/sysdeck.desktop" <<EOF
[Desktop Entry]
Type=Application
Version=1.0
Name=SysDeck
Comment=Native Linux hardware monitor, thermals, processes, ports & local AI copilot
Exec=$BIN_DIR/sysdeck %U
Icon=sysdeck
Terminal=false
Categories=System;Monitor;
StartupWMClass=sysdeck.py
EOF

update-desktop-database "$APP_DIR" 2>/dev/null || true
echo "Installed SysDeck launcher to $BIN_DIR/sysdeck and $APP_DIR/sysdeck.desktop"
