#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 1 || $# -gt 2 ]]; then
  echo "Usage: $0 <version> [dryrun]"
  echo "  version: vX.Y.Z or vX.Y.Z-next"
  echo "  dryrun : true|false (default: false)"
  exit 2
fi

tag="$1"
version="${tag#v}"
dryrun="${2:-false}"

if [[ ! "$tag" =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-next)?$ ]]; then
  echo "ERROR: Invalid release tag '$tag'. Expected vX.Y.Z or vX.Y.Z-next."
  exit 1
fi

repo_root="$(git rev-parse --show-toplevel)"
cd "$repo_root"

if [[ ! -f CHANGELOG.md ]]; then
  echo "ERROR: CHANGELOG.md not found."
  exit 1
fi

if [[ "$dryrun" != "true" && -n "$(git status --porcelain)" ]]; then
  echo "ERROR: Working tree is not clean. Commit or stash changes before running release."
  exit 1
fi

if git rev-parse -q --verify "refs/tags/${tag}" >/dev/null ||
   git rev-parse -q --verify "refs/tags/${version}" >/dev/null; then
  echo "ERROR: Release '${version}' already has a tag (with or without v)."
  exit 1
fi

if grep -q "^## \[${version}\]$" CHANGELOG.md; then
  echo "ERROR: CHANGELOG section '## [${version}]' already exists."
  exit 1
fi

section_header="## [Unreleased]"
is_next=false
if [[ "$version" == *-next ]]; then
  is_next=true
fi

# Normalize historical tags before sorting, then resolve the actual Git ref.
# Website tags and unrelated prereleases must never become compare baselines.
channel_pattern='^[0-9]+\.[0-9]+\.[0-9]+$'
if [[ "$is_next" == "true" ]]; then
  channel_pattern='^[0-9]+\.[0-9]+\.[0-9]+-next$'
fi
previous_version="$(
  {
    git tag --list | sed -E 's/^v//' | grep -E "$channel_pattern" || true
    printf '%s\n' "$version"
  } | sort -Vu | awk -v target="$version" '
    $0 == target { print prev; exit }
    { prev = $0 }
  '
)"
previous_tag="$previous_version"
if [[ -n "$previous_version" ]] && git show-ref --verify --quiet "refs/tags/v$previous_version"; then
  previous_tag="v$previous_version"
fi

if [[ -z "$previous_tag" ]]; then
  echo "ERROR: Could not determine previous tag for '$version'."
  echo "Create the compare link manually in CHANGELOG.md and tag manually."
  exit 1
fi

unreleased_body="$(
  awk -v header="$section_header" '
    BEGIN { in_section = 0 }
    $0 == header { in_section = 1; next }
    /^## \[/ && in_section { exit }
    in_section { print }
  ' CHANGELOG.md
)"

section_body=""
if [[ "$is_next" == "true" ]]; then
  if [[ -z "${unreleased_body//[[:space:]]/}" ]]; then
    echo "ERROR: Unreleased section is empty."
    exit 1
  fi
  if ! grep -q '^[[:space:]]*-\s\+' <<<"$unreleased_body"; then
    echo "ERROR: Unreleased section must include at least one bullet."
    exit 1
  fi
  section_body="$unreleased_body"
else
  if ! grep -q "^## \[${previous_version}\]$" CHANGELOG.md; then
    echo "ERROR: CHANGELOG section '## [${previous_version}]' not found."
    exit 1
  fi
  stable_source="$(
    awk -v prev="$previous_version" '
      BEGIN { in_section = 0 }
      $0 == "## [Unreleased]" { in_section = 1; next }
      in_section && $0 == ("## [" prev "]") { exit }
      in_section { print }
    ' CHANGELOG.md
  )"
  section_body="$(
    awk '
      BEGIN { in_bullet = 0 }
      /^## \[/ { in_bullet = 0; next }
      /^\*\*Full Changelog\*\*:/ { in_bullet = 0; next }
      /^[[:space:]]*-[[:space:]]+/ { print; in_bullet = 1; next }
      in_bullet && /^[[:space:]]{2,}\S/ { print; next }
      { in_bullet = 0 }
    ' <<<"$stable_source"
  )"
  if [[ -z "${section_body//[[:space:]]/}" ]]; then
    echo "ERROR: No release bullets found to aggregate since stable tag '${previous_tag}'."
    exit 1
  fi
fi

compare_link="**Full Changelog**: https://github.com/magnusopera/terrabuild/compare/${previous_tag}...${tag}"

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

stripped_changelog="${tmp_dir}/changelog-stripped.md"
new_section_file="${tmp_dir}/new-section.md"
updated_changelog="${tmp_dir}/CHANGELOG.md"
updated_whats_new="${tmp_dir}/whats-new.md"

awk '
  BEGIN { skip = 0 }
  $0 == "## [Unreleased]" {
    print
    print ""
    skip = 1
    next
  }
  skip && /^## \[/ { skip = 0 }
  !skip { print }
' CHANGELOG.md > "$stripped_changelog"

{
  echo "## [${version}]"
  echo ""
  printf "%s\n" "$section_body"
  echo ""
  echo "$compare_link"
} > "$new_section_file"

awk -v section_file="$new_section_file" '
  BEGIN { inserted = 0; skip_next_blank = 0 }
  $0 == "## [Unreleased]" && inserted == 0 {
    print
    print ""
    while ((getline line < section_file) > 0) {
      print line
    }
    close(section_file)
    print ""
    inserted = 1
    skip_next_blank = 1
    next
  }
  skip_next_blank == 1 && $0 == "" {
    skip_next_blank = 0
    next
  }
  { print }
' "$stripped_changelog" > "$updated_changelog"

# Normalize both the extracted body and existing history before publication.
"${repo_root}/.github/scripts/format-changelog.sh" "$updated_changelog"

if ! grep -q "^## \[${version}\]$" "$updated_changelog"; then
  echo "ERROR: Failed to materialize CHANGELOG section for ${version}."
  exit 1
fi

./.github/scripts/generate-whats-new.sh "$version" "$updated_changelog" "$updated_whats_new" "$tag"

if [[ "$dryrun" == "true" ]]; then
  echo "[DRY RUN] Would update and commit CHANGELOG.md, generate ignored website/site-docs/whats-new.md, and create annotated tag '${tag}'."
  if [[ "$is_next" == "true" ]]; then
    echo "[DRY RUN] Mode: preview family aggregation."
  else
    echo "[DRY RUN] Mode: stable family aggregation."
    echo "[DRY RUN] Would set website/stable.json to ${tag} in the release commit."
  fi
  echo "[DRY RUN] Previous tag: ${previous_tag}"
  echo "[DRY RUN] Compare link: ${compare_link}"
  exit 0
fi

cp "$updated_changelog" CHANGELOG.md
cp "$updated_whats_new" website/site-docs/whats-new.md

git add CHANGELOG.md
if [[ "$is_next" == "false" ]]; then
  printf '{\n  "tag": "%s"\n}\n' "$tag" > website/stable.json
  git add website/stable.json
fi

git commit -m "chore(release): ${version}"
git tag -a "${tag}" -m "Release ${version}"

echo "Release prepared successfully."
echo "Next steps:"
echo "  git push --atomic origin main HEAD:refs/heads/release/${tag%.*} refs/tags/${tag}"
