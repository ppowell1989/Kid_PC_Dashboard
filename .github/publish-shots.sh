#!/usr/bin/env bash
# publish-shots.sh <folder> <name on the branch> <title>: puts a folder of pictures on the ci-screenshots branch.
# Several jobs push that one branch at the same time, so a push can lose the race. It fetches only the list of
# files, never the other branches' pictures (that took 3 minutes a try, and every try lost), and tries again.
set -euo pipefail
from="$(cd "$1" && pwd)"; slug="$2"; title="$3"
url="${SHOTS_URL:-https://x-access-token:${GH_TOKEN}@github.com/${GITHUB_REPOSITORY}.git}"
work="$(mktemp -d)"; cd "$work"
git init -q .
git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"
git config core.autocrlf false
git remote add origin "$url"
mkdir -p "$slug" && cp -r "$from"/. "$slug/"

for try in 1 2 3 4 5 6 7 8; do
  parent=()
  if git ls-remote --exit-code origin refs/heads/ci-screenshots >/dev/null; then
    git fetch -q --depth 1 --filter=blob:none origin ci-screenshots
    parent=(-p "$(git rev-parse FETCH_HEAD)")
    git read-tree FETCH_HEAD
    git rm -r -f -q --cached --ignore-unmatch -- "$slug"
  fi
  git add -- "$slug"
  tree="$(git write-tree)"
  if [ ${#parent[@]} -gt 0 ] && [ "$tree" = "$(git rev-parse 'FETCH_HEAD^{tree}')" ]; then echo "No change"; exit 0; fi
  commit="$(git commit-tree "$tree" ${parent[@]+"${parent[@]}"} -m "$title")"
  if git push -q origin "$commit:refs/heads/ci-screenshots"; then echo "Published $slug (try $try)"; exit 0; fi
  sleep $((RANDOM % 5 + try))
done
exit 1
