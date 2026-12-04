#!/usr/bin/env python3
"""Generates src/Waymark.Core/Security/Rules/ProviderRules.g.cs and its ProviderRules.N.g.cs parts from a pinned Betterleaks rule file.

Usage:  python3 tools/redaction-rules/generate_provider_rules.py [path/to/betterleaks.toml]

Without a path the script downloads the pinned release below and checks its SHA-256, so the output only changes when
PINNED_TAG and PINNED_SHA256 are changed on purpose. Betterleaks is MIT licensed (see THIRD-PARTY-NOTICES.md).

What is kept from each rule, and why:
  * regex     - converted from RE2 to .NET syntax: (?P<name> becomes a plain group so the group numbers stay those of RE2,
                and POSIX classes ([[:alnum:]]) become ranges. Everything else in these patterns means the same in .NET.
  * keywords  - the rule only runs when one of them is in the text (case-insensitive), which keeps 400+ rules fast.
  * the secret group - the explicit secretGroup, else the first non-empty group (Betterleaks' own choice); only that part is hidden.
  * the entropy floor - the first 'entropy(...) <= N' or '< N' of the rule's filter; a lower-entropy value is not hidden.
Everything else in a filter (token ratios, example lists, path checks, CEL logic) is dropped. Each of those only ever *removes*
findings, so dropping them can only hide more, never less: the direction Waymark wants for what an agent reads.

Rules left out: rules without a regex (file-name rules), and component-only rules that find a URL, host, domain, user name or
account name rather than a credential: hiding those would make ordinary output unreadable without protecting anything.
"""
from __future__ import annotations

import hashlib
import re
import sys
import tomllib
import urllib.request
from pathlib import Path

PINNED_TAG = "v1.10.1"
PINNED_SHA256 = "3489c5044d3a6e5abfd17a381e9de188b6f4fdee49f7f44bae89e2f8932464fa"
PINNED_URL = f"https://raw.githubusercontent.com/betterleaks/betterleaks/{PINNED_TAG}/config/betterleaks.toml"

REPO_ROOT = Path(__file__).resolve().parents[2]
OUTPUT = REPO_ROOT / "src" / "Waymark.Core" / "Security" / "Rules" / "ProviderRules.g.cs"

# Component-only rules whose match is an address or a name, not a credential.
NOT_A_CREDENTIAL = re.compile(r"(?:url|host|domain|username|cloud-name|account-name|address)(?:\.\d+)?$")

POSIX_CLASSES = {
    "alnum": "a-zA-Z0-9",
    "alpha": "a-zA-Z",
    "digit": "0-9",
    "lower": "a-z",
    "upper": "A-Z",
    "xdigit": "0-9a-fA-F",
    "space": r"\s",
    "word": r"\w",
    "punct": r"!-/:-@\[-`{-~",
}

ENTROPY = re.compile(r"entropy\(finding\[\"secret\"\]\)\s*(<=|<)\s*([0-9]+(?:\.[0-9]+)?)")
MAX_KIND_LENGTH = 40
PART_SIZE = 115


def to_dotnet(pattern: str) -> str:
    converted = re.sub(r"\(\?P<[A-Za-z_][A-Za-z0-9_]*>", "(", pattern)
    for name, replacement in POSIX_CLASSES.items():
        converted = converted.replace(f"[:{name}:]", replacement)
    if "[:" in converted and ":]" in converted:
        raise ValueError(f"unconverted POSIX class in {pattern!r}")
    return converted


def kind_of(rule_id: str) -> str:
    kind = re.sub(r"[^a-z0-9]+", "-", rule_id.lower()).strip("-")
    kind = kind[:MAX_KIND_LENGTH].rstrip("-")
    if not kind:
        raise ValueError(f"rule id {rule_id!r} gives no kind")
    return kind


def entropy_floor(filter_text: str | None) -> tuple[str, str]:
    """('null', 'false') when there is none; otherwise the threshold and whether equal counts as too low."""
    if not filter_text:
        return "null", "false"
    match = ENTROPY.search(filter_text)
    if match is None:
        return "null", "false"
    return match.group(2), "true" if match.group(1) == "<=" else "false"


def number_text(literal: str) -> str:
    """The entropy floor as .NET prints a double with the invariant culture ("4" for 4.0), or "null"."""
    if literal == "null":
        return literal
    value = float(literal)
    return str(int(value)) if value.is_integer() else repr(value)


def csharp_string(text: str) -> str:
    if any(ord(c) > 126 or (ord(c) < 32 and c not in "\t") for c in text):
        escaped = "".join(c if 32 <= ord(c) <= 126 and c not in '"\\' else f"\\u{ord(c):04x}" for c in text)
        return f'"{escaped}"'
    return '@"' + text.replace('"', '""') + '"'


def load(path: str | None) -> bytes:
    if path is not None:
        return Path(path).read_bytes()
    with urllib.request.urlopen(PINNED_URL, timeout=60) as response:  # noqa: S310 - fixed https address
        data = response.read()
    digest = hashlib.sha256(data).hexdigest()
    if digest != PINNED_SHA256:
        raise SystemExit(f"{PINNED_URL} has SHA-256 {digest}, expected {PINNED_SHA256}. Update the pin on purpose, not by accident.")
    return data


def main() -> int:
    data = load(sys.argv[1] if len(sys.argv) > 1 else None)
    digest = hashlib.sha256(data).hexdigest()
    config = tomllib.loads(data.decode("utf-8"))
    lines: list[str] = []
    kinds: set[str] = set()
    skipped: list[str] = []
    fingerprint_parts: list[str] = []
    for rule in config["rules"]:
        rule_id = rule["id"]
        if "regex" not in rule:
            skipped.append(f"{rule_id} (file-name rule)")
            continue
        if rule.get("skipReport") and NOT_A_CREDENTIAL.search(rule_id):
            skipped.append(f"{rule_id} (address or name, not a credential)")
            continue
        kind = kind_of(rule_id)
        kinds.add(kind)
        pattern = to_dotnet(rule["regex"])
        keywords = ", ".join(csharp_string(k.lower()) for k in sorted(set(rule.get("keywords", []))))
        group = int(rule.get("secretGroup", 0))
        floor, inclusive = entropy_floor(rule.get("filter"))
        fingerprint_parts.append(
            f"{rule_id}\n{pattern}\n{','.join(sorted(set(k.lower() for k in rule.get('keywords', []))))}\n{group}\n{number_text(floor)}\n{inclusive}"
        )
        lines.append(
            f"        new({csharp_string(rule_id)}, {csharp_string(pattern)}, [{keywords}], {group}, {floor}, {inclusive}),"
        )

    fingerprint = hashlib.sha256("\n\n".join(fingerprint_parts).encode("utf-8")).hexdigest()
    parts = [lines[index * PART_SIZE:(index + 1) * PART_SIZE] for index in range((len(lines) + PART_SIZE - 1) // PART_SIZE)]
    notice = f"""// <auto-generated>
// Generated by tools/redaction-rules/generate_provider_rules.py from Betterleaks {PINNED_TAG} (config/betterleaks.toml,
// SHA-256 {digest}). MIT licensed, see THIRD-PARTY-NOTICES.md. Do not edit: change the script or the pin and run it again.
"""
    part_calls = ", ".join(f"..Part{index + 1}()" for index in range(len(parts)))
    main = notice + f"""// {len(lines)} rules kept; left out: {len(skipped)}:
{chr(10).join('//   ' + item for item in skipped)}
// </auto-generated>
#nullable enable

namespace Waymark.Core.Security.Rules;

internal static partial class ProviderRules
{{
    public const string Source = "Betterleaks {PINNED_TAG}";

    /// <summary>SHA-256 of every rule's id, pattern, keywords, group and entropy floor, as the generator wrote them; a test recomputes it.</summary>
    public const string Fingerprint = "{fingerprint}";

    private static ProviderRuleDefinition[]? _all;

    /// <summary>Every provider rule, in the order of the Betterleaks catalog.</summary>
    public static IReadOnlyList<ProviderRuleDefinition> All => _all ??= [{part_calls}];
}}
"""
    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    for old in OUTPUT.parent.glob("ProviderRules*.g.cs"):
        old.unlink()
    OUTPUT.write_text(main, encoding="utf-8", newline="\n")
    for index, part in enumerate(parts):
        body = notice + f"""// Part {index + 1} of {len(parts)}.
// </auto-generated>
#nullable enable

namespace Waymark.Core.Security.Rules;

internal static partial class ProviderRules
{{
    private static ProviderRuleDefinition[] Part{index + 1}() =>
    [
""" + "\n".join(part) + """
    ];
}
"""
        (OUTPUT.parent / f"ProviderRules.{index + 1}.g.cs").write_text(body, encoding="utf-8", newline="\n")
    print(f"wrote {OUTPUT} and {len(parts)} parts with {len(lines)} rules, {len(kinds)} kinds; skipped {len(skipped)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
