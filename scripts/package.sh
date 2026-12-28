#!/bin/bash
# Makes the NuGet packages of the waymark command (Waymark.Local and one package per system) and checks them. See docs/packaging.md.
#
#   bash scripts/package.sh           builds the packages into artifacts/package and checks them; nothing leaves this computer
#   bash scripts/package.sh --push    then publishes them to nuget.org with the key in NUGET_API_KEY. A published version cannot be replaced.
#
# Run it on a Mac: the programs for macOS must be signed (ad hoc) to start on Apple silicon, and the build does that.

set -euo pipefail

cd "$(dirname "$0")/.."
ID="Waymark.Local"
OUT="artifacts/package"
APPS="${OUT}/apps"
PROJECT="packaging/${ID}"
SYSTEMS="win-x64 win-arm64 osx-x64 osx-arm64"

fail() {
    printf '\n%s\n' "$1" >&2
    exit 1
}

PUSH=0
case "${1:-}" in
    "") ;;
    --push) PUSH=1 ;;
    *) fail "Unknown option: $1" ;;
esac

[ "$(uname -s)" = "Darwin" ] || fail "Run this on a Mac."
if [ "${PUSH}" = "1" ]; then
    [ -n "${NUGET_API_KEY:-}" ] || fail "Set NUGET_API_KEY to a key from https://www.nuget.org/account/apikeys first."
    # What is published must be what the repository holds: the version and the commit are stamped into the program.
    [ -z "$(git status --porcelain)" ] || fail "There are changes that are not committed. Commit them first."
fi

VERSION="$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props)"
[ -n "${VERSION}" ] || fail "Directory.Build.props has no <Version>."
[ "$(grep -c "\"version\": \"${VERSION}\"" "${PROJECT}/.mcp/server.json")" = "2" ] || fail "${PROJECT}/.mcp/server.json must say version ${VERSION} in both places."

rm -rf "${OUT}"
for system in ${SYSTEMS}; do
    printf '\n==> Building Waymark %s for %s\n' "${VERSION}" "${system}"
    dotnet publish src/Waymark.Host -c Release -r "${system}" --self-contained false -o "${APPS}/${system}" --nologo -v quiet
done
printf '\n==> Packing\n'
dotnet pack "${PROJECT}" -c Release -o "${OUT}" --nologo -v minimal

WORK="$(mktemp -d -t waymark-package)"
trap 'rm -rf "${WORK}"' EXIT

has() {
    grep -qx "$2" "${WORK}/$1.list" || fail "$1 lacks $2"
}

for package in "${ID}" $(for system in ${SYSTEMS}; do printf '%s.%s ' "${ID}" "${system}"; done); do
    [ -f "${OUT}/${package}.${VERSION}.nupkg" ] || fail "${package}.${VERSION}.nupkg was not made."
    unzip -Z1 "${OUT}/${package}.${VERSION}.nupkg" >"${WORK}/${package}.list"
done

has "${ID}" "README.md"
has "${ID}" ".mcp/server.json"
for system in ${SYSTEMS}; do
    root="tools/net10.0/${system}"
    case "${system}" in
        win-*) program="Waymark.Host.exe" ;;
        *) program="Waymark.Host" ;;
    esac
    for file in "${program}" Waymark.Host.dll Waymark.Host.runtimeconfig.json DotnetToolSettings.xml appsettings.json scripts/waymark.sh scripts/waymark.ps1 wwwroot/Waymark.Host.styles.css; do
        has "${ID}.${system}" "${root}/${file}"
    done
    if [ "${program}" = "Waymark.Host" ]; then
        unzip -p "${OUT}/${ID}.${system}.${VERSION}.nupkg" "${root}/${program}" >"${WORK}/${system}"
        codesign --verify "${WORK}/${system}" || fail "The program for ${system} is not signed."
    fi
done

printf '\nChecked: %s %s\n' "${ID}" "${VERSION}"
rm -rf "${APPS}"
ls -lh "${OUT}"

if [ "${PUSH}" = "0" ]; then
    printf '\nTry it: dotnet tool install -g %s --version %s --add-source "%s"\n' "${ID}" "${VERSION}" "$(pwd)/${OUT}"
    exit 0
fi

# The package people install points to the others, so it goes last: nobody can install a version that is half there.
for package in $(for system in ${SYSTEMS}; do printf '%s.%s ' "${ID}" "${system}"; done) "${ID}"; do
    dotnet nuget push "${OUT}/${package}.${VERSION}.nupkg" --api-key "${NUGET_API_KEY}" --source https://api.nuget.org/v3/index.json --skip-duplicate
done
printf '\nPublished. When nuget.org shows it, list it in the MCP registry: mcp-publisher publish %s/.mcp/server.json\n' "${PROJECT}"
