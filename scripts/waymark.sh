#!/bin/bash
# Installs, updates, starts, stops and removes Waymark for the current macOS user. The macOS counterpart of waymark.ps1.
#
#   install    builds Waymark from this repository into ~/Library/Application Support/Waymark/app, starts it when you sign in, and opens it.
#   update     pulls the latest version of the repository and installs it. Your data is not touched.
#   uninstall  stops and removes Waymark. Your data stays unless --remove-data is given.
#   start, stop, open, status   do what they say.
#   run        is what launchd calls at sign-in: it starts the program and keeps a short last-run log.
#
# Your data (database, encrypted key ring, secrets) lives in ~/Library/Application Support/Waymark and is never part of the app folder.
# Waymark runs as you, as a LaunchAgent, not as a system daemon: its Keychain, folders and git credentials belong to your account.
#
# Written for the bash 3.2 that macOS ships: no associative arrays, no ${var,,}, no mapfile, and no empty "${array[@]}" under set -u.

set -euo pipefail

ADMIN_PORT="${Waymark__AdminPort:-47100}"
MCP_PORT="${Waymark__McpPort:-47101}"
ADMIN_URL="http://localhost:${ADMIN_PORT}"

LABEL="com.waymark.host"
DATA_DIR="${HOME}/Library/Application Support/Waymark"
APP_DIR="${DATA_DIR}/app"
STAGING_DIR="${DATA_DIR}/app.new"
LOG_DIR="${DATA_DIR}/logs"
EXE="${APP_DIR}/Waymark.Host"
INSTALLED_SCRIPT="${DATA_DIR}/waymark.sh"
REPO_FILE="${DATA_DIR}/repo.path"
VERSION_FILE="${DATA_DIR}/version.txt"
PLIST="${HOME}/Library/LaunchAgents/${LABEL}.plist"
DOMAIN="gui/$(id -u)"
SERVICE="${DOMAIN}/${LABEL}"
APP_BUNDLE="${HOME}/Applications/Waymark.app"
KEYCHAIN_SERVICE="waymark-data-protection"
KEYCHAIN_ACCOUNT="waymark"
NUGET_ORG="https://api.nuget.org/v3/index.json"
# Set by the NuGet check when the clone cannot see nuget.org through its NuGet.Config files; the build then names it directly.
BUILD_SOURCE=""

# The .NET SDK, Homebrew and a per-user SDK are often not on the PATH of a fresh terminal or of launchd.
export PATH="${PATH}:${HOME}/.dotnet:/usr/local/share/dotnet:/opt/homebrew/bin:/usr/local/bin"

step() { printf '\033[36m==> %s\033[0m\n' "$1"; }
good() { printf '\033[32m    %s\033[0m\n' "$1"; }
note() { printf '\033[33m    %s\033[0m\n' "$1"; }
fail() {
    printf '\n\033[31mWaymark: %s\033[0m\n' "$1" >&2
    exit 1
}

assert_macos() {
    if [ "$(uname -s)" != "Darwin" ]; then
        fail "This script is for macOS. On Windows use install.cmd."
    fi
}

# Any answer from the admin address, even an error page, means the program is up.
test_up() {
    curl -s -o /dev/null --max-time 2 "${ADMIN_URL}"
}

wait_up() {
    local deadline=$(( $(date +%s) + $1 ))
    while [ "$(date +%s)" -lt "${deadline}" ]; do
        if test_up; then
            return 0
        fi
        sleep 0.5
    done
    return 1
}

# The full path of a program, following every link (macOS readlink has no -f before 12.3).
resolve_path() {
    local path="$1" target
    while [ -L "${path}" ]; do
        target="$(readlink "${path}")"
        case "${target}" in
            /*) path="${target}" ;;
            *) path="$(dirname "${path}")/${target}" ;;
        esac
    done
    printf '%s/%s' "$(cd -P "$(dirname "${path}")" && pwd -P)" "$(basename "${path}")"
}

xml_escape() {
    printf '%s' "$1" | sed -e 's/&/\&amp;/g' -e 's/</\&lt;/g' -e 's/>/\&gt;/g' -e 's/"/\&quot;/g'
}

is_loaded() {
    launchctl print "${SERVICE}" >/dev/null 2>&1
}

# Running copies of the installed program, also one started by hand outside launchd.
running_pids() {
    local pid
    for pid in $(pgrep -x Waymark.Host 2>/dev/null || true); do
        if [ "$(ps -p "${pid}" -o comm= 2>/dev/null || true)" = "${EXE}" ]; then
            printf '%s\n' "${pid}"
        fi
    done
}

assert_ports_free() {
    local port pid owner name
    for port in "${ADMIN_PORT}" "${MCP_PORT}"; do
        pid="$(lsof -nP -iTCP:"${port}" -sTCP:LISTEN -t 2>/dev/null | head -n 1 || true)"
        if [ -z "${pid}" ]; then
            continue
        fi
        owner="$(ps -p "${pid}" -o comm= 2>/dev/null || true)"
        if [ "${owner}" = "${EXE}" ]; then
            continue
        fi
        name="$(basename "${owner:-another program}")"
        fail "Port ${port} is already used by ${name} (pid ${pid}). Close it, or give Waymark other ports with the environment variables Waymark__AdminPort and Waymark__McpPort, and run this again."
    done
}

has_sdk() {
    command -v dotnet >/dev/null 2>&1 && dotnet --list-sdks 2>/dev/null | grep -q '^10\.'
}

# Microsoft's own script installs the SDK for this user into ~/.dotnet: no administrator rights, and exactly the 10.0 channel
# (Homebrew's dotnet-sdk cask follows the newest release, which global.json does not accept).
install_sdk() {
    if has_sdk; then
        good ".NET 10 SDK found."
        return
    fi

    note "The .NET 10 SDK is missing. Installing it into ~/.dotnet with Microsoft's dotnet-install.sh (this can take a few minutes)..."
    local installer
    installer="$(mktemp -t dotnet-install)"
    if ! curl -fsSL https://dot.net/v1/dotnet-install.sh -o "${installer}"; then
        rm -f "${installer}"
        fail "dotnet-install.sh could not be downloaded. Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and run this again."
    fi
    if ! bash "${installer}" --channel 10.0 --install-dir "${HOME}/.dotnet" --no-path; then
        rm -f "${installer}"
        fail "The .NET 10 SDK could not be installed. Install it from https://dotnet.microsoft.com/download/dotnet/10.0 and run this again."
    fi
    rm -f "${installer}"

    export DOTNET_ROOT="${HOME}/.dotnet"
    export PATH="${HOME}/.dotnet:${PATH}"
    has_sdk || fail "The .NET 10 SDK was installed but cannot be used. Open a new terminal and run this again."
    good ".NET 10 SDK installed in ~/.dotnet."
}

find_repo() {
    local candidate
    for candidate in "$(cd "$(dirname "$0")/.." && pwd)" "$(cat "${REPO_FILE}" 2>/dev/null || true)"; do
        if [ -n "${candidate}" ] && [ -f "${candidate}/src/Waymark.Host/Waymark.Host.csproj" ]; then
            printf '%s' "${candidate}"
            return
        fi
    done
    fail "The Waymark repository was not found. Run install.sh from the cloned repository."
}

# The PATH of the user's own interactive login shell, so a program launchd starts finds what a terminal finds (Homebrew, nvm, pyenv).
# It runs in the foreground on purpose: an interactive shell sent to the background is stopped as soon as it touches the terminal.
# Its input is empty, so a profile that asks a question reads end-of-file instead of waiting. If it fails, the current PATH is used.
login_path() {
    local output found
    output="$(mktemp -t waymark-path)"
    "${SHELL:-/bin/zsh}" -ilc 'printf "\n__WAYMARK_PATH__%s\n" "$PATH"' </dev/null >"${output}" 2>/dev/null || true
    found="$(sed -n 's/^__WAYMARK_PATH__//p' "${output}" | tail -n 1)"
    rm -f "${output}"
    printf '%s' "${found:-${PATH}}"
}

# Waymark starts ngrok as a child program. These are the ngrok programs Waymark itself started ("http <MCP port> ... --log=stdout");
# an ngrok you started by hand does not match and is left alone.
tunnel_pids() {
    pgrep -f "ngrok http ${MCP_PORT} .*--log=stdout" 2>/dev/null || true
}

stop_tunnel() {
    local pid
    for pid in $(tunnel_pids); do
        kill "${pid}" 2>/dev/null || true
    done
}

stop_waymark() {
    local pid waited
    if is_loaded; then
        launchctl bootout "${SERVICE}" 2>/dev/null || true
    fi

    for pid in $(running_pids); do
        kill "${pid}" 2>/dev/null || true
        waited=0
        while kill -0 "${pid}" 2>/dev/null && [ "${waited}" -lt 30 ]; do
            sleep 0.5
            waited=$(( waited + 1 ))
        done
        kill -9 "${pid}" 2>/dev/null || true
    done

    stop_tunnel
}

# ---- Checks before anything is built or changed ----------------------------------------------------------------------
# Each check says what it found, fixes what it safely can, and stops with the exact fix when it cannot. A warning does not stop.

# Installing stops Waymark. Started from a Waymark terminal or tool, this script would be stopped with it, halfway through.
assert_not_inside_waymark() {
    local pid="$$" parent name depth=0
    while [ "${depth}" -lt 32 ]; do
        parent="$(ps -o ppid= -p "${pid}" 2>/dev/null | tr -d ' ' || true)"
        case "${parent}" in
            '' | *[!0-9]* | 0 | 1) return 0 ;;
        esac
        name="$(ps -o comm= -p "${parent}" 2>/dev/null || true)"
        case "${name}" in
            Waymark.Host | */Waymark.Host)
                fail "This was started from inside Waymark (one of its terminals or tools). Installing stops Waymark, and this script would stop with it halfway. Run it from a normal terminal window."
                ;;
        esac
        pid="${parent}"
        depth=$(( depth + 1 ))
    done
}

# update runs git pull --ff-only; these are the reasons it would refuse, found before anything else happens.
assert_can_pull() {
    local repo="$1" branch changed
    command -v git >/dev/null 2>&1 || fail "git is needed to update. Run xcode-select --install (or install git with Homebrew) and run this again."
    branch="$(git -C "${repo}" rev-parse --abbrev-ref HEAD 2>/dev/null || true)"
    if [ -z "${branch}" ]; then
        fail "${repo} is not a git clone, so it cannot be updated. Clone the repository and run update.sh from the clone."
    fi
    if [ "${branch}" = "HEAD" ]; then
        fail "The clone is not on a branch (detached HEAD), so there is nothing to pull. Run  git -C \"${repo}\" switch main  and run update again."
    fi
    if ! git -C "${repo}" rev-parse --abbrev-ref --symbolic-full-name '@{u}' >/dev/null 2>&1; then
        fail "The branch ${branch} has no remote branch to pull from. Switch to main ( git -C \"${repo}\" switch main ) or set one ( git -C \"${repo}\" branch --set-upstream-to=origin/${branch} ), then run update again."
    fi
    # git pull refuses only when the update changes the same files, so local changes are a warning here, not a stop.
    changed="$(git -C "${repo}" status --porcelain --untracked-files=no 2>/dev/null | wc -l | tr -d ' ' || true)"
    if [ "${changed:-0}" -gt 0 ]; then
        note "git: on ${branch}, with ${changed} changed file(s). If the update changes the same files, git refuses: then commit them, or put them aside with  git -C \"${repo}\" stash , and run update again."
        return
    fi
    good "git: on ${branch}, nothing changed locally."
}

# The build needs about 1 GB: NuGet packages in your home folder and the build output next to the clone.
assert_disk_space() {
    local repo="$1" path line device free_kb gb checked=""
    for path in "${HOME}" "${repo}"; do
        line="$(df -Pk "${path}" 2>/dev/null | awk 'NR == 2 { print $1 " " $4 }' || true)"
        device="${line%% *}"
        free_kb="${line##* }"
        case "${free_kb}" in
            '' | *[!0-9]*) continue ;;
        esac
        case " ${checked} " in
            *" ${device} "*) continue ;;
        esac
        checked="${checked} ${device}"
        gb="$(awk -v k="${free_kb}" 'BEGIN { printf "%.1f", k / 1048576 }')"
        if [ "${free_kb}" -lt 1048576 ]; then
            fail "Only ${gb} GB is free on the disk of ${path}. The build needs about 1 GB (packages and build output). Free some space and run this again."
        fi
        if [ "${free_kb}" -lt 3145728 ]; then
            note "Only ${gb} GB is free on the disk of ${path}; the build needs about 1 GB."
        else
            good "Disk: ${gb} GB free for ${path}."
        fi
    done
}

# What a build in the clone sees for nuget.org: enabled, disabled or missing. dotnet reads every NuGet.Config from the clone up,
# then the user's. The short list ('E <address>' or 'D <address>') is not translated, so it is the one parsed.
nuget_org_state() {
    (cd "$1" && dotnet nuget list source --format Short 2>/dev/null || true) | awk -v url="${NUGET_ORG}" '
        NF >= 2 {
            s = $2
            sub(/\/$/, "", s)
            if (tolower(s) == tolower(url)) {
                if (substr($1, 1, 1) == "E") state = "enabled"
                else if (state != "enabled") state = "disabled"
            }
        }
        END { if (state == "") state = "missing"; print state }'
}

# The name a source is registered under, from the detailed list ('  1.  nuget.org [Disabled]' and its address below); enabling needs it.
# awk reads to the end on purpose: stopping early would break the pipe while dotnet still writes.
nuget_source_name() {
    (cd "$1" && dotnet nuget list source --format Detailed 2>/dev/null || true) | awk -v url="$2" '
        /^[[:space:]]*[0-9]+\.[[:space:]]/ {
            name = $0
            sub(/^[[:space:]]*[0-9]+\.[[:space:]]+/, "", name)
            sub(/[[:space:]]+\[.*$/, "", name)
            next
        }
        {
            s = $0
            gsub(/^[[:space:]]+|[[:space:]]+$/, "", s)
            sub(/\/$/, "", s)
            if (found == "" && name != "" && tolower(s) == tolower(url)) found = name
        }
        END { print found }'
}

# Adds nuget.org to the user's own NuGet.Config, creating the file on a computer that never had one.
add_nuget_org() {
    local config="${HOME}/.nuget/NuGet/NuGet.Config" name
    if [ ! -f "${config}" ]; then
        mkdir -p "$(dirname "${config}")"
        printf '%s\n' '<?xml version="1.0" encoding="utf-8"?>' '<configuration>' '  <packageSources>' '  </packageSources>' '</configuration>' >"${config}"
    fi
    # The name nuget.org may already be taken by another address in that file.
    for name in nuget.org nuget.org-v3; do
        if dotnet nuget add source "${NUGET_ORG}" --name "${name}" --configfile "${config}" >/dev/null 2>&1; then
            return 0
        fi
    done
    return 1
}

# Every package Waymark uses comes from nuget.org. A fresh computer, or a NuGet.Config that lists other sources only,
# makes every package fail to restore (NU1100). nuget.org is only added or enabled when it answers: on a network that blocks it
# a company mirror usually serves the packages, and a source that cannot be reached would make the build fail (NU1301).
repair_nuget_source() {
    local repo="$1" state name paths reachable=1
    state="$(nuget_org_state "${repo}")"
    curl -fsS -o /dev/null --max-time 15 "${NUGET_ORG}" 2>/dev/null || reachable=0
    if [ "${state}" = "enabled" ]; then
        if [ "${reachable}" = "1" ]; then
            good "NuGet: nuget.org is set up."
        else
            note "NuGet: nuget.org is set up but did not answer. The build downloads its packages from there: check the internet connection, VPN, proxy or firewall if it fails."
        fi
        return
    fi
    if [ "${reachable}" = "0" ]; then
        note "NuGet: nuget.org is ${state} and did not answer, so the package sources were left as they are. With a company package mirror that is fine; otherwise check the internet connection, VPN, proxy or firewall."
        return
    fi

    if [ "${state}" = "disabled" ]; then
        name="$(nuget_source_name "${repo}" "${NUGET_ORG}")"
        if [ -n "${name}" ]; then
            (cd "${repo}" && dotnet nuget enable source "${name}" >/dev/null 2>&1) || true
        fi
    else
        add_nuget_org || true
    fi

    if [ "$(nuget_org_state "${repo}")" = "enabled" ]; then
        if [ "${state}" = "disabled" ]; then
            good "NuGet: nuget.org was disabled; it is enabled now."
        else
            good "NuGet: nuget.org was missing; it was added to ~/.nuget/NuGet/NuGet.Config."
        fi
        return
    fi

    # A NuGet.Config in the clone or a folder above it (one with <clear />, say) hides the user's. This install uses nuget.org directly.
    BUILD_SOURCE="${NUGET_ORG}"
    paths="$( (cd "${repo}" && dotnet nuget config paths 2>/dev/null || true) | tr '\n' ' ')"
    note "NuGet: nuget.org stays hidden for builds in this folder; one of these files overrides it: ${paths}. This install uses nuget.org directly; other builds of the clone need nuget.org added to that file."
}

# claude.ai reaches Waymark through ngrok; Claude Code does not need it. It is installed the way the Setup page installs it
# (Homebrew), and a failure only warns.
install_ngrok() {
    local found
    found="$(command -v ngrok 2>/dev/null || true)"
    if [ -n "${found}" ]; then
        good "ngrok: found (${found})."
        return
    fi
    if ! command -v brew >/dev/null 2>&1; then
        note "ngrok: not installed, and Homebrew is not available to install it. Only claude.ai needs it: install it from https://ngrok.com/downloads/mac-os before you set up the tunnel."
        return
    fi

    note "ngrok: not installed. Installing it with Homebrew (only claude.ai needs it)..."
    if NONINTERACTIVE=1 HOMEBREW_NO_ENV_HINTS=1 HOMEBREW_NO_INSTALL_CLEANUP=1 brew install ngrok; then
        found="$(command -v ngrok 2>/dev/null || true)"
    fi
    if [ -n "${found}" ]; then
        good "ngrok: installed (${found})."
    else
        note "ngrok: Homebrew could not install it. Only claude.ai needs it: install it from https://ngrok.com/downloads/mac-os before you set up the tunnel."
    fi
}

# The build's own output can be hundreds of lines; these name the usual causes in one line each.
build_hints() {
    local log="$1"
    if grep -q 'NU1301' "${log}"; then
        note "NuGet could not reach its package source (NU1301): check the internet connection, VPN, proxy or firewall, then run this again."
    fi
    if grep -qE 'NU110[0-2]' "${log}"; then
        note "NuGet found no source with the packages (NU1100). In the clone, dotnet nuget list source must show ${NUGET_ORG} as Enabled; dotnet nuget config paths lists the NuGet.Config files that decide it."
    fi
    if grep -q 'NETSDK1045' "${log}"; then
        note "This .NET SDK is older than the project needs: install the latest .NET 10 SDK (https://dotnet.microsoft.com/download/dotnet/10.0)."
    fi
    if grep -qE 'MSB302[67]|being used by another process' "${log}"; then
        note "A file of the build is in use by another program (an IDE, a copy of Waymark started from the clone). Close it and run this again."
    fi
    if grep -qE 'error CS[0-9]{4}' "${log}"; then
        note "The code itself does not compile at this version. Update the clone (git pull) or report the error above."
    fi
}

# Builds into a side folder first, so a failed build leaves the working install exactly as it was.
publish_waymark() {
    local repo="$1" log
    rm -rf "${STAGING_DIR}"
    mkdir -p "${STAGING_DIR}"

    step "Building Waymark (the first time takes a minute or two)"
    log="$(mktemp -t waymark-build)"
    # Warnings are not errors here: a newer SDK may report warnings the project was not written against.
    # tee keeps a copy of the output so a failure can be explained in one line.
    if ! (cd "${repo}" && dotnet publish "src/Waymark.Host/Waymark.Host.csproj" -c Release -o "${STAGING_DIR}" --nologo -v minimal -p:TreatWarningsAsErrors=false ${BUILD_SOURCE:+--source "${BUILD_SOURCE}"}) 2>&1 | tee "${log}"; then
        rm -rf "${STAGING_DIR}"
        build_hints "${log}"
        rm -f "${log}"
        fail "The build failed. Nothing was changed: the installed version, if there is one, still works."
    fi
    rm -f "${log}"
}

# The LaunchAgent: started at sign-in as you, started again after a crash (not after a clean stop), at most once a minute.
# AbandonProcessGroup lets a detached update script outlive the Waymark it restarts. DOTNET_ROOT tells the program where its runtime is.
write_plist() {
    local service_path dotnet_root extra name value
    service_path="$(login_path):/usr/bin:/bin:/usr/sbin:/sbin:${HOME}/.dotnet:/usr/local/share/dotnet:/opt/homebrew/bin:/usr/local/bin"
    dotnet_root="$(dirname "$(resolve_path "$(command -v dotnet)")")"

    extra=""
    for name in Waymark__AdminPort Waymark__McpPort Waymark__DataDirectory LANG LC_ALL LC_CTYPE; do
        value="$(printenv "${name}" 2>/dev/null || true)"
        if [ -n "${value}" ]; then
            extra="${extra}        <key>${name}</key><string>$(xml_escape "${value}")</string>
"
        fi
    done

    mkdir -p "$(dirname "${PLIST}")"
    cat >"${PLIST}" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>${LABEL}</string>
    <key>ProgramArguments</key>
    <array>
        <string>/bin/bash</string>
        <string>$(xml_escape "${INSTALLED_SCRIPT}")</string>
        <string>run</string>
    </array>
    <key>WorkingDirectory</key><string>$(xml_escape "${APP_DIR}")</string>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
    <key>ThrottleInterval</key><integer>60</integer>
    <key>ProcessType</key><string>Interactive</string>
    <key>AbandonProcessGroup</key><true/>
    <key>EnvironmentVariables</key>
    <dict>
        <key>PATH</key><string>$(xml_escape "${service_path}")</string>
        <key>DOTNET_ROOT</key><string>$(xml_escape "${dotnet_root}")</string>
${extra}    </dict>
</dict>
</plist>
EOF
    plutil -lint "${PLIST}" >/dev/null || fail "The LaunchAgent file ${PLIST} is not valid; nothing was started."
    good "Waymark will start when you sign in (LaunchAgent ${LABEL})."
}

# A small app in ~/Applications that opens the admin page, so Waymark can be found in Spotlight and Launchpad. Best effort.
write_app_bundle() {
    local source
    source="do shell script \"/bin/bash \" & quoted form of \"${INSTALLED_SCRIPT}\" & \" open > /dev/null 2>&1 &\""
    mkdir -p "$(dirname "${APP_BUNDLE}")"
    rm -rf "${APP_BUNDLE}"
    if osacompile -o "${APP_BUNDLE}" -e "${source}" >/dev/null 2>&1; then
        good "App added: ~/Applications/Waymark.app (opens the admin page)."
    else
        note "The Waymark app in ~/Applications could not be created; use the open command instead."
    fi
}

start_waymark() {
    if test_up; then
        return
    fi
    assert_ports_free
    if [ ! -f "${PLIST}" ]; then
        fail "The LaunchAgent is missing. Run install.sh from the repository."
    fi
    if is_loaded; then
        launchctl kickstart "${SERVICE}" >/dev/null 2>&1 || true
    else
        launchctl bootstrap "${DOMAIN}" "${PLIST}" || fail "launchd refused to load ${PLIST}."
    fi
}

show_log() {
    local name file
    for name in host.err.log host.log; do
        file="${LOG_DIR}/${name}"
        if [ -s "${file}" ]; then
            printf '\033[33m--- %s (last lines) ---\033[0m\n' "${name}"
            tail -n 20 "${file}"
        fi
    done
}

# Why the program did not answer: its own log, then how launchd saw its last start end.
show_start_problem() {
    local last
    show_log
    last="$(launchctl print "${SERVICE}" 2>/dev/null | awk -F'= ' '/last exit code/ { code = $2 } END { print code }' || true)"
    case "${last}" in
        [1-9]* | -*) note "launchd: the last start of Waymark ended with exit code ${last}." ;;
    esac
}

invoke_install() {
    local pull="$1" repo version had_tunnel=0
    assert_macos
    repo="$(find_repo)"

    step "Checking this computer"
    assert_not_inside_waymark
    if [ "${pull}" = "1" ]; then
        assert_can_pull "${repo}"
    fi
    assert_disk_space "${repo}"
    assert_ports_free
    good "Ports ${ADMIN_PORT} and ${MCP_PORT}: free, or used by Waymark itself."
    install_sdk
    repair_nuget_source "${repo}"
    install_ngrok

    if [ "${pull}" = "1" ]; then
        step "Getting the latest version"
        git -C "${repo}" pull --ff-only || fail "git pull did not finish cleanly; the lines above say why. Fix that and run update again."
    fi

    mkdir -p "${DATA_DIR}"
    chmod 700 "${DATA_DIR}"
    publish_waymark "${repo}"

    step "Installing"
    if [ -n "$(tunnel_pids)" ]; then
        had_tunnel=1
    fi
    stop_waymark
    rm -rf "${APP_DIR}"
    mv "${STAGING_DIR}" "${APP_DIR}"
    cp "${repo}/scripts/waymark.sh" "${INSTALLED_SCRIPT}"
    chmod 755 "${INSTALLED_SCRIPT}"
    printf '%s\n' "${repo}" >"${REPO_FILE}"

    version="unknown"
    if command -v git >/dev/null 2>&1; then
        version="$(git -C "${repo}" rev-parse --short HEAD 2>/dev/null || printf 'unknown')"
    fi
    printf '%s\n' "${version}" >"${VERSION_FILE}"

    write_plist
    write_app_bundle

    step "Starting Waymark"
    start_waymark
    if ! wait_up 90; then
        show_start_problem
        fail "Waymark did not answer at ${ADMIN_URL} within 90 seconds. The last lines of its log are above (folder: ${LOG_DIR})."
    fi

    good "Waymark is running at ${ADMIN_URL} (version ${version})."
    if [ "${had_tunnel}" = "1" ]; then
        good "The ngrok tunnel was stopped for the update and Waymark starts it again by itself; the Setup page shows when it is online."
    fi
    note "macOS asks before a program reads Documents, Desktop, Downloads or iCloud Drive. Keep your projects elsewhere (~/source, say),"
    note "or give Waymark.Host Full Disk Access in System Settings > Privacy & Security."
    open "${ADMIN_URL}"
}

invoke_uninstall() {
    local remove_data="$1" answer
    assert_macos
    step "Stopping Waymark"
    stop_waymark

    rm -f "${PLIST}"
    rm -rf "${APP_BUNDLE}" "${APP_DIR}" "${STAGING_DIR}"
    rm -f "${REPO_FILE}" "${VERSION_FILE}"
    good "Waymark was removed."

    if [ "${remove_data}" = "1" ]; then
        printf 'This deletes the database, the key ring and every stored secret in %s. Type DELETE to continue: ' "${DATA_DIR}"
        read -r answer || answer=""
        if [ "${answer}" = "DELETE" ]; then
            rm -rf "${DATA_DIR}"
            # Without the data the master key opens nothing, so it goes too.
            security delete-generic-password -s "${KEYCHAIN_SERVICE}" -a "${KEYCHAIN_ACCOUNT}" >/dev/null 2>&1 || true
            good "Your data and the Waymark master key in the login Keychain were deleted."
            return
        fi
        note "Nothing was typed that matches, so your data was kept."
    fi

    rm -f "${INSTALLED_SCRIPT}"
    good "Your data is kept in ${DATA_DIR} (database, key ring, secrets), and its master key in your login Keychain. Run uninstall.sh --remove-data to delete them as well."
}

invoke_open() {
    [ -x "${EXE}" ] || fail "Waymark is not installed. Run install.sh from the repository."
    start_waymark
    if ! wait_up 60; then
        show_start_problem
        fail "Waymark did not answer at ${ADMIN_URL} within 60 seconds."
    fi
    open "${ADMIN_URL}"
}

# What launchd runs at sign-in. Only warnings, errors and the start-up lines reach the log, which keeps it small; the Live page is not affected.
# exec hands the process over, so launchd watches Waymark itself and its stop signal reaches it directly.
invoke_run() {
    [ -x "${EXE}" ] || fail "Waymark is not installed. Run install.sh from the repository."
    mkdir -p "${LOG_DIR}"
    local out="${LOG_DIR}/host.log" err="${LOG_DIR}/host.err.log"
    if [ -f "${out}" ]; then mv -f "${out}" "${LOG_DIR}/host.previous.log"; fi
    if [ -f "${err}" ]; then mv -f "${err}" "${LOG_DIR}/host.err.previous.log"; fi

    cd "${APP_DIR}"
    # A name with dots cannot be exported by bash, so env sets the Microsoft.Hosting.Lifetime level for the program alone.
    exec env "Logging__LogLevel__Default=Warning" "Logging__LogLevel__Microsoft.Hosting.Lifetime=Information" "${EXE}" >>"${out}" 2>>"${err}"
}

show_status() {
    local autostart="none" running="no"
    if [ -x "${EXE}" ]; then printf 'Installed:   yes\n'; else printf 'Installed:   no\n'; fi
    if [ -f "${VERSION_FILE}" ]; then printf 'Version:     %s\n' "$(cat "${VERSION_FILE}")"; fi
    if [ -f "${PLIST}" ]; then
        if is_loaded; then autostart="LaunchAgent ${LABEL} (loaded)"; else autostart="LaunchAgent ${LABEL} (not loaded)"; fi
    fi
    printf 'Autostart:   %s\n' "${autostart}"
    if test_up; then running="yes, at ${ADMIN_URL}"; fi
    printf 'Running:     %s\n' "${running}"
    printf 'Data folder: %s\n' "${DATA_DIR}"
}

COMMAND="${1:-status}"
if [ "$#" -gt 0 ]; then
    shift
fi

REMOVE_DATA=0
for argument in "$@"; do
    case "${argument}" in
        --remove-data | -RemoveData) REMOVE_DATA=1 ;;
        *) fail "Unknown option: ${argument}" ;;
    esac
done

case "${COMMAND}" in
    install) invoke_install 0 ;;
    update) invoke_install 1 ;;
    uninstall) invoke_uninstall "${REMOVE_DATA}" ;;
    start)
        [ -x "${EXE}" ] || fail "Waymark is not installed. Run install.sh from the repository."
        start_waymark
        if ! wait_up 60; then
            show_start_problem
            fail "Waymark did not answer within 60 seconds."
        fi
        good "Waymark is running at ${ADMIN_URL}"
        ;;
    stop)
        stop_waymark
        good "Waymark was stopped."
        ;;
    open) invoke_open ;;
    status) show_status ;;
    run) invoke_run ;;
    *) fail "Unknown command '${COMMAND}'. Use install, update, uninstall, start, stop, open, status or run." ;;
esac
