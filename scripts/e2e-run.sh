#!/usr/bin/env bash
set -euo pipefail
URL="${GODWOVEN_URL:-http://godwoven:8080}"
hostport="${URL#*://}"
hostport="${hostport%%/*}"
name="${hostport%%:*}"
port="${hostport##*:}"
if [[ "$port" == "$name" ]]; then port=80; fi
for _ in $(seq 1 60); do
  if bash -c "echo > /dev/tcp/${name}/${port}" 2>/dev/null; then
    break
  fi
  sleep 1
done
dotnet /app/godwoven.dll --url "$URL" --mode session
dotnet /app/godwoven.dll --url "$URL" --mode casual
dotnet /app/godwoven.dll --url "$URL" --mode ranked
dotnet /app/godwoven.dll --url "$URL" --mode friend
