#!/usr/bin/env bash
# Copy the headless rules slice from a myth checkout into vendor/godwoven.
# Usage: scripts/sync-rules.sh [path-to-myth]
# The owner's client checkout is E:\Godwoven. A sibling ../myth works too.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
MYTH="${1:-${MYTH_ROOT:-}}"
if [[ -z "$MYTH" ]]; then
  if [[ -d "$ROOT/../myth/Assets/Godwoven/Runtime" ]]; then
    MYTH="$(cd "$ROOT/../myth" && pwd)"
  fi
fi
if [[ -z "$MYTH" || ! -d "$MYTH/Assets/Godwoven/Runtime" ]]; then
  echo "Myth checkout not found. Pass it: scripts/sync-rules.sh \"E:/Godwoven\"" >&2
  exit 1
fi
CSPROJ="$MYTH/tests/Godwoven.Rules.Tests/Godwoven.Rules.Tests.csproj"
STUBS="$MYTH/tests/Godwoven.Rules.Tests/Stubs"
if [[ ! -f "$CSPROJ" || ! -d "$STUBS" ]]; then
  echo "Expected $CSPROJ and $STUBS. This script follows the client's dotnet test compile." >&2
  exit 1
fi

patterns=()
while IFS= read -r pattern; do
  patterns+=("$pattern")
done < <(sed -n 's/.*Compile Remove="[^"]*Runtime\/\([^"]*\)".*/\1/p' "$CSPROJ")

dest="$ROOT/vendor/godwoven/Runtime"
mkdir -p "$dest" "$ROOT/vendor/godwoven/Stubs"
find "$dest" -maxdepth 1 -name '*.cs' -delete
copied=0
while IFS= read -r file; do
  base="$(basename "$file")"
  skip=0
  for pattern in "${patterns[@]}"; do
    if [[ "$base" == $pattern ]]; then skip=1; break; fi
  done
  if [[ $skip -eq 0 ]]; then
    cp "$file" "$dest/$base"
    copied=$((copied + 1))
  fi
done < <(find "$MYTH/Assets/Godwoven/Runtime" -maxdepth 1 -name '*.cs' | sort)

find "$ROOT/vendor/godwoven/Stubs" -maxdepth 1 -name '*.cs' -delete
cp "$STUBS"/*.cs "$ROOT/vendor/godwoven/Stubs/"

cp "$MYTH/Assets/Godwoven/Scripts/UI/Battle/BattleCardCatalog.cs" "$ROOT/vendor/godwoven/BattleCardCatalog.cs"

content="$ROOT/vendor/godwoven/content/Assets/Godwoven"
rm -rf "$ROOT/vendor/godwoven/content"
mkdir -p "$content/Resources/Battle" "$content/Cards"
cp "$MYTH/Assets/Godwoven/Resources/Battle/BattleCardCatalog.asset" "$content/Resources/Battle/"
if [[ -f "$MYTH/Assets/Godwoven/Resources/Battle/BattleCardCatalog.asset.meta" ]]; then
  cp "$MYTH/Assets/Godwoven/Resources/Battle/BattleCardCatalog.asset.meta" "$content/Resources/Battle/"
fi
while IFS= read -r file; do
  rel="${file#"$MYTH/Assets/Godwoven/Cards/"}"
  mkdir -p "$content/Cards/$(dirname "$rel")"
  cp "$file" "$content/Cards/$rel"
done < <(find "$MYTH/Assets/Godwoven/Cards" \( -name '*.asset' -o -name '*.asset.meta' \) | sort)

commit="$(git -C "$MYTH" rev-parse HEAD)"
branch="$(git -C "$MYTH" rev-parse --abbrev-ref HEAD)"
cat > "$ROOT/vendor/godwoven/PIN" <<EOF
repository=https://github.com/shababtoha/myth
branch=$branch
commit=$commit
EOF
cards="$(find "$content/Cards" -name '*.asset' | wc -l | tr -d ' ')"
echo "Vendored $copied rules files and $cards card assets from $commit ($branch)."
