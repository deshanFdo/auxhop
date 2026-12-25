#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BINARY_SRC="${SCRIPT_DIR}/AuxHop"

if [[ ! -f "${BINARY_SRC}" ]]; then
  echo "Error: AuxHop binary not found next to install.sh (${BINARY_SRC})." >&2
  exit 1
fi

chmod +x "${BINARY_SRC}"

echo "Installing AuxHop v1.8.7 for user '${USER}'..."
"${BINARY_SRC}" --install

echo ""
echo "AuxHop installed cleanly."
echo "  Binary:    ${HOME}/.local/share/AuxHop/AuxHop"
echo "  Config:    ${HOME}/.config/AuxHop"
echo "  Uninstall: ${HOME}/.local/share/AuxHop/AuxHop --uninstall (or run ./uninstall.sh)"
echo ""
echo "Launching AuxHop in the background..."
nohup "${HOME}/.local/share/AuxHop/AuxHop" >/dev/null 2>&1 &
disown || true
