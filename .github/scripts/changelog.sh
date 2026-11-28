#!/usr/bin/env bash
# Markdown changelog for a release: commits since the previous tag, grouped by subject prefix
# (feat/add -> Features, fix -> Fixes, i18n -> Translations, perf -> Performance, rest -> Other).
# Usage: .github/scripts/changelog.sh <tag>   (needs full history: actions/checkout fetch-depth: 0)
set -euo pipefail
TAG=${1:?tag}
PREV=$(git describe --tags --abbrev=0 "$TAG^" 2>/dev/null || true)
RANGE=${PREV:+$PREV..}$TAG

declare -A groups=()
order=(Features Fixes Performance Translations Other)
while IFS=$'\t' read -r sha subject; do
  [ -n "$sha" ] || continue
  lower=$(printf '%s' "$subject" | tr '[:upper:]' '[:lower:]')
  case "$lower" in
    feat*|add*) g=Features ;;
    fix*) g=Fixes ;;
    perf*) g=Performance ;;
    i18n*) g=Translations ;;
    *) g=Other ;;
  esac
  groups[$g]+="- ${subject} (${sha})"$'\n'
done < <(git log --no-merges --format='%h%x09%s' "$RANGE")

for g in "${order[@]}"; do
  [ -n "${groups[$g]:-}" ] || continue
  printf '### %s\n\n%s\n' "$g" "${groups[$g]}"
done
if [ -n "$PREV" ]; then
  echo "**Full diff:** https://github.com/${GITHUB_REPOSITORY:-OWNER/REPO}/compare/$PREV...$TAG"
else
  echo "First release."
fi
