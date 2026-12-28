#!/bin/bash
# Makes the release page on GitHub, with its tag, from the version's section in CHANGELOG.md. See docs/packaging.md.
#
#   bash scripts/github-release.sh --show [commit]   prints the text; nothing leaves this computer
#   bash scripts/github-release.sh [commit]          makes the release, for a commit that is on GitHub's main (default: the one checked out)
#
# It needs GitHub's gh tool, signed in.

set -euo pipefail

cd "$(dirname "$0")/.."

fail() {
    printf '\n%s\n' "$1" >&2
    exit 1
}

SHOW=0
if [ "${1:-}" = "--show" ]; then
    SHOW=1
    shift
fi
case "${1:-}" in -*) fail "Unknown option: $1" ;; esac

COMMIT="$(git rev-parse --verify --quiet "${1:-HEAD}^{commit}")" || fail "There is no commit '${1:-HEAD}'."
VERSION="$(git show "${COMMIT}:Directory.Build.props" | sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p')"
[ -n "${VERSION}" ] || fail "That commit has no <Version> in Directory.Build.props."
case "${VERSION}" in *-*) fail "${VERSION} is a preview. Only a release gets a page on GitHub." ;; esac
TAG="v${VERSION}"
REPO="$(git config --get remote.origin.url | sed -e 's#^.*github\.com[:/]##' -e 's#\.git$##')"

TEXT="$(mktemp -t waymark-release)"
trap 'rm -f "${TEXT}"' EXIT

# The changelog says 1.0 for 1.0.0, and the whole number for a fix such as 1.0.1. Its links are relative to the repository, which a release page is not.
CHANGES="$(git show "${COMMIT}:CHANGELOG.md" \
    | awk -v full="${VERSION}" -v short="${VERSION%.0}" '/^## / { inside = ($2 == full || $2 == short); next } inside' \
    | sed "s#](docs/#](https://github.com/${REPO}/blob/${TAG}/docs/#g")"
[ -n "${CHANGES}" ] || fail "CHANGELOG.md has no section for ${VERSION}."

{
    printf 'Install it (Windows or macOS, with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)):\n\n'
    printf '```bash\ndotnet tool install -g Waymark.Local\nwaymark install\n```\n\n'
    printf 'Already installed that way? Run `waymark update`.\n\n## What changed\n'
    printf '%s\n' "${CHANGES}"
} >"${TEXT}"

if [ "${SHOW}" = "1" ]; then
    printf '%s for commit %s of %s\n\n' "${TAG}" "$(git rev-parse --short "${COMMIT}")" "${REPO}"
    cat "${TEXT}"
    exit 0
fi

command -v gh >/dev/null 2>&1 || fail "GitHub's gh tool is missing. Run: brew install gh, then gh auth login"
git fetch -q origin main
git merge-base --is-ancestor "${COMMIT}" origin/main || fail "That commit is not on GitHub's main yet. Merge it first."
if gh release view "${TAG}" --repo "${REPO}" >/dev/null 2>&1; then
    fail "${TAG} already has a release page."
fi
gh release create "${TAG}" --repo "${REPO}" --target "${COMMIT}" --title "Waymark ${VERSION}" --notes-file "${TEXT}"
