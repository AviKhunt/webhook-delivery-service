#!/usr/bin/env bash
# Creates .env with fresh random secrets. Never overwrites an existing one.
set -euo pipefail
cd "$(dirname "$0")/.."

if [[ -e .env ]]; then
  echo ".env already exists, leaving it alone."
  exit 0
fi

umask 077
cat > .env <<EOF
POSTGRES_PASSWORD=$(openssl rand -hex 24)
HOOKLINE_ADMIN_KEY=$(openssl rand -hex 32)
HOOKLINE_ENCRYPTION_KEY=$(openssl rand -base64 32)
EOF
echo "Created .env with new secrets."
