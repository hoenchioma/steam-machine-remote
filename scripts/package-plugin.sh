#!/bin/bash
# Builds the Decky plugin and packs it the way Decky expects:
#   out/steam-machine-remote.zip
#     steam-machine-remote/
#       dist/index.js  main.py  plugin.json  package.json  LICENSE  README.md
# Install it on a Deck with Decky -> Settings -> Developer -> Install Plugin from URL/ZIP.
set -euo pipefail
cd "$(dirname "$0")/.."

NAME=steam-machine-remote
pnpm install --frozen-lockfile
pnpm run build

rm -rf out && mkdir -p "out/$NAME/dist"
cp dist/index.js "out/$NAME/dist/"
cp main.py plugin.json package.json LICENSE README.md "out/$NAME/"
(cd out && python3 -c "import shutil; shutil.make_archive('$NAME', 'zip', '.', '$NAME')")
rm -rf "out/$NAME"
echo "built out/$NAME.zip ($(sha256sum "out/$NAME.zip" | cut -d' ' -f1))"
