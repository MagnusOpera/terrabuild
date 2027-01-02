#!/usr/bin/env bash
# Build the real language project from a clean source tree using the supplied CLI.
set -euo pipefail
tmp=$(mktemp -d)
trap 'rm -r "$tmp"' EXIT
lang=src/Terrabuild.Lang
git ls-files -z -- .gitignore Directory.Build.props NuGet.Config src/Terrabuild.{Common,Expression,Lang} |
    tar -cf - --null -T - | tar -xf - -C "$tmp"
cd -P "$tmp"
cat > WORKSPACE <<'EOF'
workspace { engine = ~host }
target build { depends_on = [target.^build] }
EOF
for project in src/*; do
    cat > "$project/PROJECT" <<'EOF'
project { @dotnet { } }
target build { @dotnet build { } }
EOF
done
git init -q
git add .
git -c user.name=Test -c user.email=test@example.com commit -qm fixture

# Make checkout order irrelevant even if generated files are tracked again.
touch "$lang/Lexer.fsl" "$lang/Parser.fsy"
# Isolate Terrabuild from previous runs without downloading the SDK packages again.
export NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
export DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$HOME}"
export HOME="$PWD/home"
mkdir "$HOME"
cli=("$@")
build() {
    "${cli[@]}" run build --local-only --debug --restore --log "$@"
    jq -e --arg lang "$lang" '.nodes[] | select(.projectDirectory == $lang)' terrabuild-debug.json > node.json
}

build
git diff --exit-code --stat -- "$lang"
test ! -d "$lang/Gen"
key=$(jq -er '.fingerprint.cacheKey' node.json)
build
jq -e --arg key "$key" '.fingerprint.cacheKey == $key and .actionReason == "cache-hit"' node.json

for grammar in Lexer.fsl Parser.fsy; do
    printf '\n' >> "$lang/$grammar"
    build
    jq -e --arg key "$key" '.fingerprint.cacheKey != $key and .action == "exec"' node.json
    git restore -- "$lang/$grammar"
done
