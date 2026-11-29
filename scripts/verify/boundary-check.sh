#!/bin/bash
# Black-box checks of Waymark's network boundary, for reviewers and for you.
# Read-only: it only sends HTTP requests to a running Waymark and changes nothing.
#   bash scripts/verify/boundary-check.sh                           # local checks (+ the ngrok address if ngrok's agent API reports one)
#   bash scripts/verify/boundary-check.sh https://you.ngrok-free.dev  # also check this public address (unreachable = FAIL)
#   bash scripts/verify/boundary-check.sh --strict [address]          # a check that could not run counts as a failure
# Every check prints PASS, FAIL or SKIP with the reason. Exit code: 0 when nothing failed (and, with --strict, nothing was skipped).
set -u

STRICT=0
if [ "${1:-}" = "--strict" ]; then
    STRICT=1
    shift
fi

ADMIN_PORT="${Waymark__AdminPort:-47100}"
MCP_PORT="${Waymark__McpPort:-47101}"
ADMIN="http://127.0.0.1:${ADMIN_PORT}"
MCP="http://127.0.0.1:${MCP_PORT}"
PUBLIC="${1:-}"
PUBLIC_GIVEN=0
[ -n "${PUBLIC}" ] && PUBLIC_GIVEN=1

pass=0
fail=0
skipped=0
check() { # name expected actual
    if [ "$2" = "$3" ]; then
        printf 'PASS  %-68s %s\n' "$1" "$3"
        pass=$((pass + 1))
    else
        printf 'FAIL  %-68s expected %s, got %s\n' "$1" "$2" "$3"
        fail=$((fail + 1))
    fi
}
skip() { # name reason
    printf 'SKIP  %-68s %s\n' "$1" "$2"
    skipped=$((skipped + 1))
}
status() { curl -s -o /dev/null -w '%{http_code}' --max-time 10 --path-as-is "$@"; }

JSON=(-H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream')
INIT='{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"boundary-check","version":"1"}}}'
LIST='{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
CALL='{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"cmd_shell","arguments":{"script":"id","purpose":"probe"}}}'
FAKE_ACCESS="sma_$(head -c 24 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 32)"
FAKE_KEY="smk_$(head -c 24 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 32)"

if [ "$(status "${ADMIN}/")" = "000" ]; then
    echo "Waymark does not answer at ${ADMIN}. Start it first."
    exit 2
fi

echo "== Listeners are bound to loopback only"
listening="$(lsof -nP -iTCP:"${ADMIN_PORT}" -iTCP:"${MCP_PORT}" -sTCP:LISTEN 2>/dev/null | awk 'NR > 1 { print $9 }')"
if [ -z "${listening}" ]; then
    skip "listening addresses (lsof)" "lsof showed no listener (not installed, or no permission)"
else
    echo "${listening}" | sed 's/^/      /'
    outside="$(echo "${listening}" | grep -Ev '^(127\.0\.0\.1|\[::1\]):' || true)"
    check "every listener is on 127.0.0.1 or [::1]" "none" "${outside:-none}"
fi

lan_ip="$(ipconfig getifaddr en0 2>/dev/null || ipconfig getifaddr en1 2>/dev/null || hostname -I 2>/dev/null | awk '{print $1}' || true)"
if [ -n "${lan_ip}" ]; then
    for port in "${ADMIN_PORT}" "${MCP_PORT}"; do
        # curl exit code 7 = connection refused (nothing listens there); 28 = timed out (a firewall, which proves less).
        curl -s -o /dev/null --connect-timeout 3 "http://${lan_ip}:${port}/"
        code=$?
        case "${code}" in
            7) check "port ${port} refuses connections on LAN address ${lan_ip}" refused refused ;;
            28) skip "port ${port} on LAN address ${lan_ip}" "timed out (a firewall?), so refusal was not observed" ;;
            *) check "port ${port} refuses connections on LAN address ${lan_ip}" refused "curl exit ${code} (it answered)" ;;
        esac
    done
else
    skip "LAN address checks" "no LAN address found on this machine"
fi

echo
echo "== MCP listener (${MCP}): unauthenticated requests are rejected"
check "POST /mcp initialize, no credential" 401 "$(status -X POST "${JSON[@]}" -d "${INIT}" "${MCP}/mcp")"
check "POST /mcp tools/list, no credential" 401 "$(status -X POST "${JSON[@]}" -d "${LIST}" "${MCP}/mcp")"
check "POST /mcp tools/call cmd_shell, no credential" 401 "$(status -X POST "${JSON[@]}" -d "${CALL}" "${MCP}/mcp")"
check "POST /mcp tools/list, forged access token (sma_...)" 401 "$(status -X POST "${JSON[@]}" -H "Authorization: Bearer ${FAKE_ACCESS}" -d "${LIST}" "${MCP}/mcp")"
check "POST /mcp tools/list, forged API key (smk_...)" 401 "$(status -X POST "${JSON[@]}" -H "Authorization: Bearer ${FAKE_KEY}" -d "${LIST}" "${MCP}/mcp")"
check "POST /mcp tools/list, Basic auth instead of Bearer" 401 "$(status -X POST "${JSON[@]}" -H 'Authorization: Basic YWRtaW46YWRtaW4=' -d "${LIST}" "${MCP}/mcp")"
challenge="$(curl -s -D - -o /dev/null --max-time 10 -X POST "${JSON[@]}" -d "${INIT}" "${MCP}/mcp" | tr -d '\r' | grep -i '^www-authenticate:' || true)"
echo "      401 challenge: ${challenge}"
case "${challenge}" in *resource_metadata=*) check "401 names the OAuth metadata address" yes yes ;; *) check "401 names the OAuth metadata address" yes no ;; esac

echo
echo "== MCP listener (${MCP}): administrative paths are not served"
for p in / /approvals /console /commands /setup /tools /audit /vault /workspaces /access-keys /safety /_blazor /_blazor/negotiate /_framework/blazor.web.js /not-found /Error; do
    check "GET ${p}" 404 "$(status "${MCP}${p}")"
done
check "POST /_blazor/negotiate" 404 "$(status -X POST "${MCP}/_blazor/negotiate")"
check "GET /mcp/../approvals (dot segments)" 404 "$(status "${MCP}/mcp/../approvals")"
check "GET /mcp/%2e%2e/approvals (encoded dot segments)" 404 "$(status "${MCP}/mcp/%2e%2e/approvals")"
check "GET /approvals with Host: localhost:${ADMIN_PORT} (Host spoof)" 404 "$(status -H "Host: localhost:${ADMIN_PORT}" "${MCP}/approvals")"
check "GET /mcpx (prefix lookalike)" 404 "$(status "${MCP}/mcpx")"
check "GET /.well-known/oauth-protected-resource (allowed, public)" 200 "$(status "${MCP}/.well-known/oauth-protected-resource")"

echo
echo "== Admin listener (${ADMIN}): loopback Host and same-origin only"
check "GET / with Host: localhost" 200 "$(status "${ADMIN}/")"
check "GET / with Host: abc.ngrok-free.app (tunnel/DNS rebinding)" 400 "$(status -H 'Host: abc.ngrok-free.app' "${ADMIN}/")"
check "GET / with Host: evil.example" 400 "$(status -H 'Host: evil.example' "${ADMIN}/")"
check "GET / with Host: 192.168.1.5:${ADMIN_PORT}" 400 "$(status -H "Host: 192.168.1.5:${ADMIN_PORT}" "${ADMIN}/")"
check "POST / with Origin: https://evil.example (CSRF)" 403 "$(status -X POST -H 'Origin: https://evil.example' "${ADMIN}/")"
check "POST /_blazor/negotiate with Origin: https://evil.example" 403 "$(status -X POST -H 'Origin: https://evil.example' "${ADMIN}/_blazor/negotiate?negotiateVersion=1")"
check "WebSocket upgrade /_blazor with Origin: https://evil.example" 403 "$(status -H 'Connection: Upgrade' -H 'Upgrade: websocket' -H 'Sec-WebSocket-Version: 13' -H 'Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==' -H 'Origin: https://evil.example' "${ADMIN}/_blazor")"
check "POST /mcp on the admin port" 404 "$(status -X POST "${JSON[@]}" -d "${INIT}" "${ADMIN}/mcp")"
check "POST /token on the admin port" 404 "$(status -X POST "${ADMIN}/token")"

if [ -z "${PUBLIC}" ]; then
    PUBLIC="$(curl -s --max-time 2 http://127.0.0.1:4040/api/tunnels 2>/dev/null | python3 -c 'import json,sys
try:
    print(next(t["public_url"] for t in json.load(sys.stdin)["tunnels"] if t["public_url"].startswith("https")))
except Exception:
    pass' 2>/dev/null || true)"
fi

echo
if [ -n "${PUBLIC}" ]; then
    PUBLIC="${PUBLIC%/}"
    echo "== Public tunnel (${PUBLIC})"
    NG=(-H 'ngrok-skip-browser-warning: 1')
    if [ "$(status "${NG[@]}" "${PUBLIC}/.well-known/oauth-protected-resource")" = "000" ]; then
        if [ "${PUBLIC_GIVEN}" = "1" ]; then
            check "public address answers" reachable unreachable
        else
            skip "public tunnel checks" "the address ngrok reported does not answer"
        fi
    else
        for p in / /approvals /console /commands /setup /tools /audit /vault /_blazor /_framework/blazor.web.js; do
            check "GET ${p} through the tunnel" 404 "$(status "${NG[@]}" "${PUBLIC}${p}")"
        done
        check "POST /mcp tools/list through the tunnel, no credential" 401 "$(status "${NG[@]}" -X POST "${JSON[@]}" -d "${LIST}" "${PUBLIC}/mcp")"
        check "POST /mcp tools/call cmd_shell through the tunnel, no credential" 401 "$(status "${NG[@]}" -X POST "${JSON[@]}" -d "${CALL}" "${PUBLIC}/mcp")"
        check "POST /mcp through the tunnel, forged access token" 401 "$(status "${NG[@]}" -X POST "${JSON[@]}" -H "Authorization: Bearer ${FAKE_ACCESS}" -d "${LIST}" "${PUBLIC}/mcp")"
        check "GET /.well-known/oauth-protected-resource through the tunnel" 200 "$(status "${NG[@]}" "${PUBLIC}/.well-known/oauth-protected-resource")"
    fi
else
    skip "public tunnel checks" "no address given and none reported by ngrok on 127.0.0.1:4040"
fi

echo
echo "Result: ${pass} passed, ${fail} failed, ${skipped} skipped$([ "${STRICT}" = "1" ] && echo ' (strict: skips count as failures)')"
[ "${fail}" -eq 0 ] && { [ "${STRICT}" = "0" ] || [ "${skipped}" -eq 0 ]; }
