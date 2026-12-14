# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Compare Mojang's bedrock-protocol-docs against what BedrockLan implements.

Lists the protocols published since the newest one BedrockLan knows (BedrockDocs.NewestKnown in the tests) and,
for each step from one protocol to the next, every change to the packets BedrockLan sends or reads and to the
types they use (followed through $ref): fields added, removed, reordered or retyped, enum values, packet ids.

Usage:
    git clone --bare https://github.com/Mojang/bedrock-protocol-docs.git docs.git
    python3 tools/protocol-check/protocol_check.py --docs docs.git [--since 2259] [--to 2269] [--json]

Exit codes: 0 nothing newer than --since; 10 newer protocols, but no change to anything BedrockLan uses;
20 changes to report; 1 error. Standard library only (Python 3.8+); needs git on PATH.
"""

from __future__ import annotations

import argparse
import difflib
import json
import re
import subprocess
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
DEFINITIONS = Path("src/BedrockLan.Protocol.Definitions")
BEDROCK_DOCS = Path("tests/BedrockLan.Tests/BedrockDocs.cs")

# Keys that change with every release or only carry prose; everything else can affect the wire.
NOISE = {"x-minecraft-version", "x-protocol-version", "x-format-version", "description", "$schema", "$id",
         "title", "examples", "$comment"}


def git(docs: Path, *args: str) -> str:
    return subprocess.run(["git", "-C", str(docs), *args], check=True, capture_output=True, text=True).stdout


def newest_known(repo: Path) -> int:
    text = (repo / BEDROCK_DOCS).read_text(encoding="utf-8-sig")
    match = re.search(r"NewestKnown\s*=\s*(\d+)", text)
    if not match:
        sys.exit(f"NewestKnown not found in {BEDROCK_DOCS}")
    return int(match.group(1))


def roots(repo: Path) -> list[str]:
    """Every packet BedrockLan sends or reads: the PacketId names used by the protocol definitions."""
    names: set[str] = set()
    for path in (repo / DEFINITIONS).rglob("*.cs"):
        names.update(re.findall(r"PacketId\.(\w+)", path.read_text(encoding="utf-8-sig")))
    if not names:
        sys.exit(f"no PacketId references found under {DEFINITIONS}")
    return sorted(names)


def id_only(repo: Path) -> set[str]:
    """Packets the session only waits for, reading none of their fields: only their packet id matters."""
    text = "".join(p.read_text(encoding="utf-8-sig") for p in (repo / DEFINITIONS).rglob("*.cs"))
    stages = re.findall(r'new StageDefinition\("[^"]+", PacketId\.(\w+)\)\s*\{(.*?)\n        \}', text, re.S)
    built = set(re.findall(r"\[Packet\(\(int\)PacketId\.(\w+)\)\]", text))
    read = {name for name, body in stages if "Read =" in body}
    return {name for name, _ in stages} - read - built


def tags_by_protocol(docs: Path) -> dict[int, str]:
    """Protocol number -> the newest docs tag that documents it (tags are per game version)."""
    result: dict[int, str] = {}
    for tag in git(docs, "tag", "--sort=creatordate").split():
        try:
            head = json.loads(git(docs, "show", f"{tag}:json/NetworkSettingsPacket.json"))
        except (subprocess.CalledProcessError, json.JSONDecodeError):
            continue
        protocol = head.get("x-protocol-version")
        if isinstance(protocol, int):
            result[protocol] = tag  # later tags overwrite earlier ones with the same protocol
    return result


class Snapshot:
    """The schemas reachable from the root packets at one docs tag, normalized for comparison."""

    def __init__(self, docs: Path, tag: str, protocol: int, root_names: list[str], ids_only: set[str] = frozenset()):
        self.docs, self.tag, self.protocol = docs, tag, protocol
        self.files = set(git(docs, "ls-tree", "--name-only", f"{tag}:json").split())
        self.raw: dict[str, dict] = {}
        self.ids: dict[str, int | None] = {}
        self.missing: list[str] = []
        for name in root_names:
            if name in ids_only:
                schema = self._load(f"{name}.json")
                if schema is None:
                    self.missing.append(f"{name}.json")
                self.ids[f"{name}.json"] = (schema or {}).get("$metaProperties", {}).get("[cereal:packet]")
            else:
                self._walk(f"{name}.json", root=True)

    def _load(self, file: str) -> dict | None:
        if file not in self.files:
            return None
        return json.loads(git(self.docs, "show", f"{self.tag}:json/{file}"))

    def _walk(self, file: str, root: bool = False) -> None:
        if file in self.raw:
            return
        schema = self._load(file)
        if schema is None:
            if root:
                self.missing.append(file)
            return
        self.raw[file] = schema
        for ref in _refs(schema):
            self._walk(ref)

    def packet_id(self, file: str) -> int | None:
        if file in self.ids:
            return self.ids[file]
        meta = self.raw.get(file, {}).get("$metaProperties", {})
        return meta.get("[cereal:packet]")

    def is_enum(self, file: str) -> bool:
        return "enum" in self.raw.get(file, {})

    def normalized(self, file: str) -> str:
        return json.dumps(_normalize(self._inline_enums(self.raw[file]), self.protocol), indent=2, sort_keys=False)

    def _inline_enums(self, node):
        """Replaces a $ref to an enum schema with the enum itself: Mojang moves enums between inline and their own
        file from release to release, which changes nothing on the wire."""
        if isinstance(node, dict):
            ref = node.get("$ref")
            if isinstance(ref, str) and self.is_enum(ref.split("/")[-1]):
                target = {k: v for k, v in self.raw[ref.split("/")[-1]].items() if k not in NOISE}
                rest = {k: v for k, v in node.items() if k != "$ref"}
                return self._inline_enums({**target, **rest})
            return {k: self._inline_enums(v) for k, v in node.items()}
        if isinstance(node, list):
            return [self._inline_enums(item) for item in node]
        return node


def _refs(node) -> list[str]:
    found: list[str] = []
    if isinstance(node, dict):
        for key, value in node.items():
            if key == "$ref" and isinstance(value, str) and value.endswith(".json"):
                found.append(value.split("/")[-1])
            else:
                found.extend(_refs(value))
    elif isinstance(node, list):
        for item in node:
            found.extend(_refs(item))
    return found


def _normalize(node, protocol: int):
    """Drops prose/version keys; lists object properties in wire order (x-ordinal-index), then by name.

    A minimum/maximum equal to the snapshot's own protocol (RequestNetworkSettings' ClientNetworkVersion) becomes
    "$protocol", so it doesn't show up as a change in every release.
    """
    if isinstance(node, dict):
        out = {}
        for key in sorted(node):
            if key in NOISE:
                continue
            value = node[key]
            if key == "properties" and isinstance(value, dict):
                ordered = sorted(value.items(), key=lambda kv: (_ordinal(kv[1]), kv[0]))
                out[key] = [{"name": name, **_normalize(prop, protocol)} for name, prop in ordered]
            elif key == "required" and isinstance(value, list):
                out[key] = sorted(value)
            elif key in ("minimum", "maximum") and value == protocol:
                out[key] = "$protocol"
            else:
                out[key] = _normalize(value, protocol)
        return out
    if isinstance(node, list):
        return [_normalize(item, protocol) for item in node]
    return node


def _ordinal(prop) -> float:
    if isinstance(prop, dict) and isinstance(prop.get("x-ordinal-index"), (int, float)):
        return prop["x-ordinal-index"]
    return float("inf")


def compare(old: Snapshot, new: Snapshot, root_names: list[str]) -> dict:
    changed, added, removed, ids = [], [], [], []
    for name in root_names:
        file = f"{name}.json"
        before, after = old.packet_id(file), new.packet_id(file)
        if before != after:
            ids.append({"packet": name, "from": before, "to": after})
    for file in sorted(set(old.raw) | set(new.raw)):
        if old.is_enum(file) or new.is_enum(file):
            continue  # shown inline, in the schemas that use them
        if file not in old.raw:
            added.append({"schema": file, "body": new.normalized(file)})
        elif file not in new.raw:
            removed.append(file)
        else:
            a, b = old.normalized(file), new.normalized(file)
            if a != b:
                diff = difflib.unified_diff(a.splitlines(), b.splitlines(), f"{old.tag}/{file}",
                                            f"{new.tag}/{file}", n=3, lineterm="")
                changed.append({"schema": file, "diff": "\n".join(diff)})
    return {"packetIds": ids, "changed": changed, "added": added, "removed": removed,
            "missingRoots": sorted(set(new.missing) - set(old.missing))}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--docs", type=Path, required=True, help="clone (bare or not) of Mojang/bedrock-protocol-docs, with tags")
    parser.add_argument("--repo", type=Path, default=REPO, help="BedrockLan checkout (default: this script's repo)")
    parser.add_argument("--since", type=int, help="protocol to compare from (default: BedrockDocs.NewestKnown)")
    parser.add_argument("--to", type=int, help="newest protocol to compare to (default: newest published)")
    parser.add_argument("--json", action="store_true", help="print JSON instead of Markdown")
    args = parser.parse_args()

    since = args.since or newest_known(args.repo)
    root_names = roots(args.repo)
    waited_for = id_only(args.repo)
    tags = tags_by_protocol(args.docs)
    if since not in tags:
        print(f"protocol {since} has no tag in the docs; known: {sorted(tags)}", file=sys.stderr)
        return 1
    newer = [p for p in sorted(tags) if p > since and (args.to is None or p <= args.to)]

    steps = []
    previous = Snapshot(args.docs, tags[since], since, root_names, waited_for)
    for protocol in newer:
        current = Snapshot(args.docs, tags[protocol], protocol, root_names, waited_for)
        steps.append({"from": since if not steps else steps[-1]["to"], "to": protocol,
                      "fromTag": previous.tag, "toTag": current.tag, **compare(previous, current, root_names)})
        previous = current

    relevant = any(s["packetIds"] or s["changed"] or s["added"] or s["removed"] or s["missingRoots"] for s in steps)
    report = {"since": since, "sinceTag": tags[since], "newest": max(tags), "newestTag": tags[max(tags)],
              "roots": root_names, "steps": steps}
    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print(markdown(report))
    return 0 if not steps else (20 if relevant else 10)


def markdown(report: dict) -> str:
    lines = [f"# Bedrock protocol check",
             "",
             f"BedrockLan knows up to **{report['since']}** ({report['sinceTag']}). "
             f"Newest in the docs: **{report['newest']}** ({report['newestTag']}).",
             "",
             f"Compared: {', '.join(report['roots'])} and every type they reference.",
             ""]
    if not report["steps"]:
        lines.append("Nothing newer to check.")
        return "\n".join(lines)
    for step in report["steps"]:
        lines += [f"## {step['from']} → {step['to']} ({step['fromTag']} → {step['toTag']})", ""]
        quiet = True
        for item in step["packetIds"]:
            quiet = False
            lines.append(f"- Packet id of **{item['packet']}**: {item['from']} → {item['to']}")
        for file in step["missingRoots"]:
            quiet = False
            lines.append(f"- **{file}** is no longer in the docs")
        for file in step["removed"]:
            quiet = False
            lines.append(f"- No longer referenced: `{file}`")
        for item in step["added"]:
            quiet = False
            lines += [f"- Newly referenced: `{item['schema']}`", "", "```json", item["body"], "```", ""]
        for item in step["changed"]:
            quiet = False
            lines += [f"### {item['schema']}", "", "```diff", item["diff"], "```", ""]
        if quiet:
            lines += ["No change to anything BedrockLan sends or reads.", ""]
    return "\n".join(lines)


if __name__ == "__main__":
    sys.exit(main())
