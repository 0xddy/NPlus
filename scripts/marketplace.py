#!/usr/bin/env python3
"""NPlus 插件集合应用市场管理与发布工具（仅依赖 Python 3.9+ 标准库）。

支持检查发布状态、三处版本号同步递增、容器/本机测试与打包、静态安全审计、
导出扩展市场目录元数据以及一键上架/更新到 NetPress 官方应用市场（0xddy/NetPress-Marketplace）。
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import io
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tarfile
import tempfile
import time
import unicodedata
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from dataclasses import dataclass
from datetime import datetime, timezone
from functools import total_ordering
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Set, Tuple

REPO_ROOT = Path(__file__).resolve().parents[1]
MARKETPLACE_JSON = REPO_ROOT / "plugins" / "marketplace.json"

SEMVER_RE = re.compile(
    r"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)"
    r"(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?"
    r"(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$"
)
PLUGIN_ID_RE = re.compile(r"^[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+$")
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
CSPROJ_VERSION_RE = re.compile(r"(<Version>)([^<]+)(</Version>)")

MAX_PACKAGE_BYTES = 50 * 1024 * 1024
MAX_PACKAGE_ENTRIES = 20_000
MAX_ICON_BYTES = 128 * 1024
MAX_ICON_DIMENSION = 512

# 与 NetPress build/NetPress.Plugin.Sdk/Sdk/NetPress.Plugin.Common.targets 保持严格一致
SHARED_ASSEMBLY_PREFIXES: Tuple[str, ...] = (
    "NetPress.Sdk",
    "NetPress.Testing",
    "NetPress.UI",
    "Microsoft.Extensions.Caching.Hybrid",
    "Microsoft.EntityFrameworkCore",
    "Microsoft.Data.Sqlite",
    "SQLitePCLRaw.",
    "Npgsql",
    "MySql.EntityFrameworkCore",
    "MySql.Data",
    "Fluid",
    "NuGet.Versioning",
    "Microsoft.CodeAnalysis",
    "Microsoft.CSharp",
    "Microsoft.Win32.",
    "Microsoft.JSInterop",
    "Microsoft.Net.Http.Headers",
    "netstandard",
    "mscorlib",
)


@total_ordering
@dataclass(frozen=True)
class SemVer:
    major: int
    minor: int
    patch: int
    prerelease: Tuple[str, ...]
    raw: str

    @classmethod
    def parse(cls, value: str) -> "SemVer":
        cleaned = value.strip()
        match = SEMVER_RE.match(cleaned)
        if not match:
            raise ValueError(f"非法的语义化版本：{value}")
        pre = tuple(match.group(4).split(".")) if match.group(4) else ()
        return cls(int(match.group(1)), int(match.group(2)), int(match.group(3)), pre, cleaned)

    def normalized(self) -> str:
        core = f"{self.major}.{self.minor}.{self.patch}"
        return f"{core}-{'.'.join(self.prerelease)}" if self.prerelease else core

    def sort_key(self) -> Tuple[Any, ...]:
        if not self.prerelease:
            return (self.major, self.minor, self.patch, 1, ())
        parts = tuple((0, int(p), "") if p.isdigit() else (1, 0, p.lower()) for p in self.prerelease)
        return (self.major, self.minor, self.patch, 0, parts)

    def __lt__(self, other: object) -> bool:
        if not isinstance(other, SemVer):
            return NotImplemented
        return self.sort_key() < other.sort_key()

    def __eq__(self, other: object) -> bool:
        return isinstance(other, SemVer) and self.sort_key() == other.sort_key()


def load_marketplace(repo_root: Path = REPO_ROOT) -> Dict[str, Any]:
    path = repo_root / "plugins" / "marketplace.json"
    return json.loads(path.read_text(encoding="utf-8"))


def save_marketplace(data: Dict[str, Any], repo_root: Path = REPO_ROOT) -> None:
    path = repo_root / "plugins" / "marketplace.json"
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def plugin_dir_of(entry: Dict[str, Any], repo_root: Path = REPO_ROOT) -> Path:
    return repo_root / Path(entry["project"]).parent


def read_plugin_versions(entry: Dict[str, Any], repo_root: Path = REPO_ROOT) -> Dict[str, Optional[str]]:
    mp_ver = entry.get("version")
    pdir = plugin_dir_of(entry, repo_root)
    manifest_path = pdir / "plugin.json"
    csproj_path = repo_root / entry["project"]

    manifest_ver: Optional[str] = None
    if manifest_path.is_file():
        manifest_ver = json.loads(manifest_path.read_text(encoding="utf-8-sig")).get("version")

    csproj_ver: Optional[str] = None
    if csproj_path.is_file():
        m = CSPROJ_VERSION_RE.search(csproj_path.read_text(encoding="utf-8"))
        if m:
            csproj_ver = m.group(2).strip()

    return {
        "marketplace": mp_ver,
        "pluginJson": manifest_ver,
        "csproj": csproj_ver,
    }


def versions_aligned(versions: Dict[str, Optional[str]]) -> bool:
    vals = [versions.get("marketplace"), versions.get("pluginJson"), versions.get("csproj")]
    if any(not v for v in vals):
        return False
    try:
        norm = [SemVer.parse(str(v)).normalized() for v in vals]
    except ValueError:
        return False
    return len(set(norm)) == 1


def resolve_plugins(data: Dict[str, Any], spec: str) -> List[Dict[str, Any]]:
    all_plugins = [p for p in data.get("plugins", []) if p.get("channel", "marketplace") == "marketplace"]
    if not spec or spec.strip().lower() == "all":
        return all_plugins

    lookup: Dict[str, Dict[str, Any]] = {}
    for p in all_plugins:
        pid = p["id"]
        slug = pid.split(".", 1)[-1]
        dirname = Path(p["project"]).parent.name
        lookup[pid.lower()] = p
        lookup[slug.lower()] = p
        lookup[dirname.lower()] = p

    selected: List[Dict[str, Any]] = []
    seen: Set[str] = set()
    for raw in spec.split(","):
        token = raw.strip()
        if not token:
            continue
        matched = lookup.get(token.lower())
        if matched is None:
            valid = ", ".join(p["id"] for p in all_plugins)
            raise SystemExit(f"ERROR: 未知插件 '{token}'。可选插件：{valid}")
        if matched["id"] not in seen:
            seen.add(matched["id"])
            selected.append(matched)

    if not selected:
        raise SystemExit("ERROR: 未匹配到任何插件。")
    return selected


def run_git(repo_root: Path, *args: str, check: bool = True) -> subprocess.CompletedProcess:
    return subprocess.run(
        ["git", "-C", str(repo_root), *args],
        capture_output=True,
        text=True,
        check=check,
    )


def git_show_bytes(repo_root: Path, rev: str, rel_path: str) -> Optional[bytes]:
    proc = subprocess.run(
        ["git", "-C", str(repo_root), "show", f"{rev}:{rel_path}"],
        capture_output=True,
    )
    if proc.returncode != 0:
        return None
    return proc.stdout


def is_ignored_rel_path(rel_path: str) -> bool:
    for part in rel_path.replace("\\", "/").split("/"):
        if part in ("bin", "obj", ".DS_Store", "__pycache__") or part.startswith("._"):
            return True
    return False


def parse_csproj_package_refs(xml_bytes: Optional[bytes]) -> List[Tuple[str, str]]:
    if not xml_bytes:
        return []
    root = ET.fromstring(xml_bytes)
    refs: List[Tuple[str, str]] = []
    for elem in root.iter():
        if elem.tag.endswith("PackageReference"):
            inc = elem.attrib.get("Include", "").strip()
            ver = elem.attrib.get("Version", "").strip()
            if inc:
                refs.append((inc.lower(), ver))
    return sorted(set(refs))


def compute_input_fingerprint(repo_root: Path, plugin: Dict[str, Any], rev: Optional[str] = "HEAD") -> str:
    watch_paths = [p.replace("\\", "/").rstrip("/") for p in plugin.get("watchPaths", [])]
    if not watch_paths:
        watch_paths = [str(Path(plugin["project"]).parent).replace("\\", "/")]

    hasher = hashlib.sha256()
    hasher.update(b"nplus-plugin-fingerprint/v1\n")
    csproj_blobs: List[bytes] = []

    if rev is not None:
        proc = run_git(repo_root, "ls-tree", "-r", "--full-tree", rev, "--", *watch_paths, check=False)
        entries: List[Tuple[str, str, str]] = []
        if proc.returncode == 0:
            for line in proc.stdout.splitlines():
                if not line.strip():
                    continue
                meta, rel = line.split("\t", 1)
                if is_ignored_rel_path(rel):
                    continue
                mode, _kind, oid = meta.split(" ", 2)
                entries.append((rel, mode, oid))
        entries.sort()
        for rel, mode, oid in entries:
            hasher.update(f"file:{rel}:{mode}:{oid}\n".encode("utf-8"))
            if rel.endswith(".csproj"):
                blob = git_show_bytes(repo_root, rev, rel)
                if blob:
                    csproj_blobs.append(blob)
        props_blob = git_show_bytes(repo_root, rev, "Directory.Build.props")
        if props_blob is not None:
            hasher.update(f"build:Directory.Build.props={hashlib.sha256(props_blob).hexdigest()}\n".encode("utf-8"))
    else:
        disk_files: List[Tuple[str, Path]] = []
        for wp in watch_paths:
            base = repo_root / wp
            if base.is_file():
                disk_files.append((wp, base))
            elif base.is_dir():
                for root_dir, dirnames, filenames in os.walk(base):
                    dirnames[:] = sorted(d for d in dirnames if d not in ("bin", "obj", "__pycache__") and not d.startswith("._"))
                    for fname in sorted(filenames):
                        if fname == ".DS_Store" or fname.startswith("._"):
                            continue
                        full = Path(root_dir) / fname
                        rel = full.relative_to(repo_root).as_posix()
                        disk_files.append((rel, full))
        disk_files.sort(key=lambda x: x[0])
        for rel, full in disk_files:
            content = full.read_bytes()
            blob_sha = hashlib.sha1(f"blob {len(content)}\0".encode("utf-8") + content).hexdigest()
            mode = "100755" if os.access(full, os.X_OK) and not full.is_dir() else "100644"
            hasher.update(f"file:{rel}:{mode}:{blob_sha}\n".encode("utf-8"))
            if rel.endswith(".csproj"):
                csproj_blobs.append(content)
        props_path = repo_root / "Directory.Build.props"
        if props_path.is_file():
            hasher.update(f"build:Directory.Build.props={hashlib.sha256(props_path.read_bytes()).hexdigest()}\n".encode("utf-8"))

    pkg_refs: Dict[str, str] = {}
    for blob in csproj_blobs:
        for pkg, ver in parse_csproj_package_refs(blob):
            pkg_refs[pkg] = ver
    for pkg in sorted(pkg_refs):
        hasher.update(f"pkg:{pkg}={pkg_refs[pkg]}\n".encode("utf-8"))

    return hasher.hexdigest()


def detect_dirty_paths(repo_root: Path) -> Dict[str, List[str]]:
    proc = run_git(repo_root, "status", "--porcelain=v1", "-uall", check=False)
    modified: List[str] = []
    untracked: List[str] = []
    if proc.returncode == 0:
        for line in proc.stdout.splitlines():
            if len(line) < 4:
                continue
            code = line[:2]
            rel = line[3:].strip()
            if " -> " in rel:
                rel = rel.split(" -> ", 1)[1]
            if is_ignored_rel_path(rel):
                continue
            if code == "??":
                untracked.append(rel)
            else:
                modified.append(rel)
    return {"modified": sorted(modified), "untracked": sorted(untracked)}


def suggest_next_version(version_str: str, mode: str = "patch") -> str:
    sv = SemVer.parse(version_str)
    if mode == "patch":
        return f"{sv.major}.{sv.minor}.{sv.patch + 1}"
    if mode == "minor":
        return f"{sv.major}.{sv.minor + 1}.0"
    if mode == "major":
        return f"{sv.major + 1}.0.0"
    if mode == "next-preview":
        if sv.prerelease and sv.prerelease[-1].isdigit():
            bumped = list(sv.prerelease)
            bumped[-1] = str(int(bumped[-1]) + 1)
            return f"{sv.major}.{sv.minor}.{sv.patch}-{'.'.join(bumped)}"
        return f"{sv.major}.{sv.minor}.{sv.patch + 1}"
    raise ValueError(f"未知递增模式：{mode}")


def resolve_github_token(required: bool = False) -> Optional[str]:
    for env_key in ("MARKETPLACE_RELEASE_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"):
        val = os.environ.get(env_key, "").strip()
        if val:
            return val

    gh_bin = os.environ.get("GH_BIN", "").strip() or shutil.which("gh") or ""
    if gh_bin:
        proc = subprocess.run([gh_bin, "auth", "token"], capture_output=True, text=True, check=False)
        token = proc.stdout.strip()
        if proc.returncode == 0 and token:
            return token

    if required:
        raise SystemExit(
            "ERROR: 未找到 GitHub 凭证。请设置 MARKETPLACE_RELEASE_TOKEN / GH_TOKEN / GITHUB_TOKEN，"
            "或先登录 gh CLI（也可通过 GH_BIN 指定 gh 路径）。"
        )
    return None


def github_request_json(
    method: str,
    url: str,
    token: Optional[str] = None,
    payload: Optional[Dict[str, Any]] = None,
    timeout: int = 30,
) -> Any:
    headers = {
        "Accept": "application/vnd.github+json",
        "User-Agent": "NPlus-Marketplace-Tool/1.0",
    }
    if token:
        headers["Authorization"] = f"Bearer {token}"
    body_bytes: Optional[bytes] = None
    if payload is not None:
        body_bytes = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json"

    req = urllib.request.Request(url, data=body_bytes, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read()
            if not raw:
                return None
            return json.loads(raw.decode("utf-8"))
    except urllib.error.HTTPError as exc:
        err_body = exc.read().decode("utf-8", errors="replace")[:500]
        raise RuntimeError(f"GitHub API {method} {url} 返回 HTTP {exc.code}: {err_body}") from exc


def github_upload_asset(upload_url: str, file_path: Path, content_type: str, token: str) -> Dict[str, Any]:
    data = file_path.read_bytes()
    headers = {
        "Accept": "application/vnd.github+json",
        "Authorization": f"Bearer {token}",
        "Content-Type": content_type,
        "Content-Length": str(len(data)),
        "User-Agent": "NPlus-Marketplace-Tool/1.0",
    }
    req = urllib.request.Request(upload_url, data=data, headers=headers, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=180) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        err_body = exc.read().decode("utf-8", errors="replace")[:500]
        raise RuntimeError(f"上传 Release 资产 {file_path.name} 失败 HTTP {exc.code}: {err_body}") from exc


def list_github_releases(repo_slug: str, token: Optional[str]) -> List[Dict[str, Any]]:
    releases: List[Dict[str, Any]] = []
    page = 1
    while True:
        url = f"https://api.github.com/repos/{repo_slug}/releases?per_page=100&page={page}"
        batch = github_request_json("GET", url, token=token)
        if not isinstance(batch, list) or not batch:
            break
        releases.extend(batch)
        if len(batch) < 100:
            break
        page += 1
    return releases


def fetch_json_public(url: str, timeout: int = 20) -> Any:
    headers = {
        "Accept": "application/json",
        "Cache-Control": "no-cache",
        "User-Agent": "NPlus-Marketplace-Tool/1.0",
    }
    req = urllib.request.Request(url, headers=headers, method="GET")
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def fetch_online_state(repo_slug: str, marketplace_base_url: str, token: Optional[str]) -> Dict[str, Any]:
    releases = list_github_releases(repo_slug, token)
    released_items: Dict[Tuple[str, str], Dict[str, Any]] = {}
    release_tags: Set[str] = set()
    for rel in releases:
        tag = rel.get("tag_name", "")
        if not (tag.startswith("marketplace-") or tag.startswith("plugin-")):
            continue
        if rel.get("draft"):
            continue
        release_tags.add(tag)
        asset = next((a for a in rel.get("assets", []) if a.get("name") == "release-manifest.json"), None)
        if asset is None:
            continue
        manifest = github_request_json("GET", asset["browser_download_url"], token=token)
        for item in manifest.get("items", []):
            key = (item["id"], SemVer.parse(item["version"]).normalized())
            released_items[key] = {**item, "tag": tag}

    pages_index: Optional[Dict[str, Any]] = None
    pages_versions: Dict[Tuple[str, str], Dict[str, Any]] = {}
    index_url = f"{marketplace_base_url.rstrip('/')}/index.json?ts={int(time.time())}"
    try:
        pages_index = fetch_json_public(index_url)
        for pkg in pages_index.get("packages", []):
            for ver in pkg.get("versions", []):
                key = (pkg["id"], SemVer.parse(ver["version"]).normalized())
                pages_versions[key] = ver
    except Exception:
        pages_index = None

    return {
        "releases": releases,
        "releaseTags": release_tags,
        "releasedItems": released_items,
        "pagesIndex": pages_index,
        "pagesVersions": pages_versions,
    }


def is_shared_assembly(name: str) -> bool:
    low = name.lower()
    for prefix in SHARED_ASSEMBLY_PREFIXES:
        plow = prefix.lower()
        if prefix.endswith("."):
            if low.startswith(plow):
                return True
        else:
            if low == plow or low.startswith(plow + "."):
                return True
    return False


_PO_ESCAPE_MAP = {"n": "\n", "t": "\t", "r": "\r", '"': '"', "\\": "\\"}


class _PoFormatError(Exception):
    pass


def _is_cs_whitespace(ch: str) -> bool:
    return (
        len(ch) == 1
        and ord(ch) <= 0xFFFF
        and (ch in ("\t", "\n", "\x0b", "\x0c", "\r", "\x85") or unicodedata.category(ch) in ("Zs", "Zl", "Zp"))
    )


def _strip_cs_ws(text: str) -> str:
    start = 0
    end = len(text)
    while start < end and _is_cs_whitespace(text[start]):
        start += 1
    while end > start and _is_cs_whitespace(text[end - 1]):
        end -= 1
    return text[start:end]


def _read_po_string(line: str, start: int) -> str:
    pos = start
    n = len(line)
    while pos < n and _is_cs_whitespace(line[pos]):
        pos += 1
    if pos >= n or line[pos] != '"':
        raise _PoFormatError("Expected quoted string")
    pos += 1
    out: List[str] = []
    closed = False
    while pos < n:
        ch = line[pos]
        pos += 1
        if ch == '"':
            closed = True
            break
        if ch != "\\":
            out.append(ch)
            continue
        if pos >= n:
            raise _PoFormatError("Incomplete escape sequence")
        esc = line[pos]
        pos += 1
        out.append(_PO_ESCAPE_MAP.get(esc, esc))
    if not closed:
        raise _PoFormatError("Unterminated quoted string")
    while pos < n and _is_cs_whitespace(line[pos]):
        pos += 1
    if pos < n:
        raise _PoFormatError("Trailing content after quoted string")
    return "".join(out)


def _is_po_keyword(line: str, keyword: str) -> bool:
    return line.startswith(keyword) and (
        len(line) == len(keyword) or line[len(keyword)] == '"' or _is_cs_whitespace(line[len(keyword)])
    )


def extract_en_description_from_po_text(text: str, description: str) -> Optional[str]:
    if not description:
        return None
    content = text[1:] if text.startswith("\ufeff") else text

    class _Pending:
        __slots__ = ("ctx", "msgid", "plural_id", "translations", "has_id", "obsolete", "fuzzy", "target")

        def __init__(self) -> None:
            self.ctx: Optional[str] = None
            self.msgid: str = ""
            self.plural_id: Optional[str] = None
            self.translations: List[str] = []
            self.has_id: bool = False
            self.obsolete: bool = False
            self.fuzzy: bool = False
            self.target: Optional[str] = None

    pending: Optional[_Pending] = None
    header_seen = False
    by_key: Dict[Tuple[str, str], Tuple[List[str], bool]] = {}

    def flush() -> None:
        nonlocal pending, header_seen
        cur = pending
        pending = None
        if cur is None or cur.obsolete or not cur.has_id:
            return
        if not header_seen and cur.msgid == "" and cur.ctx is None:
            header_seen = True
            return
        by_key[(cur.ctx or "", cur.msgid)] = (cur.translations, cur.fuzzy)

    def current(keyword: str) -> _Pending:
        if pending is None or not pending.has_id:
            raise _PoFormatError(f"{keyword} without preceding msgid")
        return pending

    try:
        for raw_line in content.split("\n"):
            s = _strip_cs_ws(raw_line)
            if not s:
                flush()
                continue
            if s[0] == "#":
                marker = s[1] if len(s) > 1 else " "
                if marker == "~":
                    if pending is not None and pending.has_id:
                        flush()
                    if pending is None:
                        pending = _Pending()
                    pending.obsolete = True
                    pending.target = None
                    continue
                if pending is not None and (pending.has_id or pending.obsolete):
                    flush()
                if pending is None:
                    pending = _Pending()
                pending.target = None
                if marker == "," and any(_strip_cs_ws(flag) == "fuzzy" for flag in s[2:].split(",")):
                    pending.fuzzy = True
                continue
            if s[0] == '"':
                if pending is not None and pending.obsolete:
                    continue
                if pending is None or pending.target is None:
                    raise _PoFormatError("Orphan continuation line")
                val = _read_po_string(s, 0)
                if pending.target == "ctx":
                    pending.ctx = (pending.ctx or "") + val
                elif pending.target == "id":
                    pending.msgid += val
                elif pending.target == "plural":
                    pending.plural_id = (pending.plural_id or "") + val
                else:
                    pending.translations[-1] += val
                continue
            if pending is not None and pending.obsolete:
                flush()
            if _is_po_keyword(s, "msgctxt"):
                if pending is not None and pending.has_id:
                    flush()
                if pending is None:
                    pending = _Pending()
                if pending.ctx is not None:
                    raise _PoFormatError("Duplicate msgctxt")
                pending.ctx = _read_po_string(s, len("msgctxt"))
                pending.target = "ctx"
            elif _is_po_keyword(s, "msgid_plural"):
                cur = current("msgid_plural")
                if cur.plural_id is not None or cur.translations:
                    raise _PoFormatError("Invalid msgid_plural")
                cur.plural_id = _read_po_string(s, len("msgid_plural"))
                cur.target = "plural"
            elif _is_po_keyword(s, "msgid"):
                if pending is not None and pending.has_id:
                    flush()
                if pending is None:
                    pending = _Pending()
                pending.msgid = _read_po_string(s, len("msgid"))
                pending.has_id = True
                pending.target = "id"
            elif s.startswith("msgstr["):
                close = s.find("]", len("msgstr["))
                if close < 0:
                    raise _PoFormatError("Missing ]")
                digits = _strip_cs_ws(s[len("msgstr["):close])
                if not digits or not all("0" <= ch <= "9" for ch in digits):
                    raise _PoFormatError("Invalid index")
                ordinal = int(digits.lstrip("0") or "0")
                cur = current("msgstr")
                if cur.plural_id is None or ordinal != len(cur.translations):
                    raise _PoFormatError("Invalid msgstr[n]")
                cur.translations.append(_read_po_string(s, close + 1))
                cur.target = "str"
            elif _is_po_keyword(s, "msgstr"):
                cur = current("msgstr")
                if cur.plural_id is not None or cur.translations:
                    raise _PoFormatError("Invalid msgstr")
                cur.translations.append(_read_po_string(s, len("msgstr")))
                cur.target = "str"
            else:
                raise _PoFormatError("Unknown PO keyword")
        flush()
    except _PoFormatError:
        return None

    matched = by_key.get(("", description))
    if matched is None:
        return None
    translations, is_fuzzy = matched
    if is_fuzzy or not translations or not translations[0]:
        return None
    return translations[0]


def extract_en_description_from_nupkg(zf: zipfile.ZipFile, names: List[str], pid: str, description: str) -> Optional[str]:
    if not description:
        return None
    target_suffix = f"languages/{pid}-en-us.po"
    po_name = next((n for n in names if n.lower() == target_suffix), None)
    if po_name is None:
        return None
    try:
        text = zf.read(po_name).decode("utf-8-sig")
    except Exception:
        return None
    return extract_en_description_from_po_text(text, description)


def validate_png_icon(icon_path: Path) -> bytes:
    raw = icon_path.read_bytes()
    if len(raw) > MAX_ICON_BYTES:
        raise ValueError(f"图标文件超过 {MAX_ICON_BYTES} 字节：{icon_path}")
    if len(raw) < 24 or raw[:8] != b"\x89PNG\r\n\x1a\n" or raw[12:16] != b"IHDR":
        raise ValueError(f"市场图标仅接受 PNG 文件：{icon_path}")
    width, height = struct.unpack(">II", raw[16:24])
    if width <= 0 or height <= 0 or width > MAX_ICON_DIMENSION or height > MAX_ICON_DIMENSION:
        raise ValueError(f"PNG 图标尺寸超出 {MAX_ICON_DIMENSION}x{MAX_ICON_DIMENSION} 限制：{width}x{height}")
    return raw


def audit_single_nupkg(path: Path, expected_id: Optional[str] = None, expected_version: Optional[str] = None) -> Dict[str, Any]:
    if not path.is_file():
        raise ValueError(f"包文件不存在：{path}")
    size = path.stat().st_size
    if size <= 0 or size > MAX_PACKAGE_BYTES:
        raise ValueError(f"包大小不合法：{size} 字节（上限 {MAX_PACKAGE_BYTES}）")
    sha256 = hashlib.sha256(path.read_bytes()).hexdigest()

    with zipfile.ZipFile(path, "r") as zf:
        infos = zf.infolist()
        if len(infos) > MAX_PACKAGE_ENTRIES:
            raise ValueError(f"包条目数超限：{len(infos)}")

        names: List[str] = []
        nuspec_entries: List[str] = []
        for info in infos:
            norm = info.filename.replace("\\", "/")
            if norm.endswith("/"):
                continue
            if norm.startswith("/") or ":" in norm or any(seg in (".", "..") for seg in norm.split("/")):
                raise ValueError(f"包内路径不合法：{info.filename}")
            names.append(norm)
            if "/" not in norm and norm.lower().endswith(".nuspec"):
                nuspec_entries.append(norm)

        if "plugin.json" not in names:
            raise ValueError("包根目录缺少 plugin.json")
        manifest = json.loads(zf.read("plugin.json").decode("utf-8-sig"))
        pid = manifest.get("id", "")
        ver = manifest.get("version", "")
        assembly = manifest.get("assembly", "")
        if not PLUGIN_ID_RE.match(pid):
            raise ValueError(f"plugin.json 中 id 不合法：{pid}")
        norm_ver = SemVer.parse(ver).normalized()
        if not assembly or not assembly.lower().endswith(".dll") or "/" in assembly or "\\" in assembly:
            raise ValueError(f"plugin.json 中 assembly 不合法：{assembly}")
        if expected_id and pid != expected_id:
            raise ValueError(f"plugin.json id={pid} 与期望 {expected_id} 不一致")
        if expected_version and norm_ver != SemVer.parse(expected_version).normalized():
            raise ValueError(f"plugin.json version={norm_ver} 与期望 {expected_version} 不一致")

        if len(nuspec_entries) != 1:
            raise ValueError(f"期望恰好 1 个根 .nuspec，实际为 {len(nuspec_entries)}")
        nuspec_root = ET.fromstring(zf.read(nuspec_entries[0]))
        ns_id = next((e.text.strip() for e in nuspec_root.iter() if (e.tag.endswith("}id") or e.tag == "id") and e.text), "")
        ns_ver = next((e.text.strip() for e in nuspec_root.iter() if (e.tag.endswith("}version") or e.tag == "version") and e.text), "")
        if ns_id != pid:
            raise ValueError(f"nuspec id={ns_id} 与 plugin.json id={pid} 不一致")
        if SemVer.parse(ns_ver).normalized() != norm_ver:
            raise ValueError(f"nuspec version={ns_ver} 与 plugin.json version={norm_ver} 不一致")

        tfms: Set[str] = set()
        found_main = False
        for name in names:
            if name.lower().startswith("lib/"):
                parts = name.split("/")
                if len(parts) < 3:
                    raise ValueError(f"非法的 lib 布局：{name}")
                tfms.add(parts[1])
                if len(parts) == 3 and parts[2].lower() == assembly.lower():
                    found_main = True
                if name.lower().endswith(".dll"):
                    dll_name = Path(name).stem
                    if is_shared_assembly(dll_name):
                        raise ValueError(f"包内包含宿主共享程序集私有副本：{name}")
            elif name.lower().endswith(".dll") and not name.lower().startswith("runtimes/"):
                raise ValueError(f"lib/ 与 runtimes/ 之外发现游离程序集：{name}")

        if len(tfms) != 1:
            raise ValueError(f"v1 仅允许单一 TFM，实际检测到：{sorted(tfms)}")
        if not found_main:
            raise ValueError(f"未在 lib/{next(iter(tfms))}/ 下找到主程序集 {assembly}")

        description_en = extract_en_description_from_nupkg(zf, names, pid, manifest.get("description") or "")

        return {
            "kind": "plugin",
            "id": pid,
            "version": norm_ver,
            "sha256": sha256,
            "size": size,
            "tfm": next(iter(tfms)),
            "manifest": manifest,
            "descriptionEn": description_en or "",
        }


def should_use_local_dotnet(args: argparse.Namespace) -> Tuple[bool, str, str]:
    container = getattr(args, "container", None) or os.environ.get("NETPRESS_CONTAINER", "netpress-tt5-dev-1")
    runtime_dir = getattr(args, "runtime_dir", None) or os.environ.get("NETPRESS_RUNTIME_DIR", "/lab/sites/tt5/runtime")
    local_dotnet = bool(getattr(args, "local_dotnet", False))
    if local_dotnet:
        if not shutil.which("dotnet"):
            raise SystemExit("ERROR: 指定了 --local-dotnet，但本机未找到 dotnet 命令。")
        return True, container, runtime_dir
    if shutil.which("dotnet") and Path(runtime_dir).is_dir():
        return True, container, runtime_dir
    return False, container, runtime_dir


def stage_paths_to_container(container: str, rel_paths: Sequence[str], prefix: str) -> str:
    stage = subprocess.run(
        ["docker", "exec", container, "mktemp", "-d", f"/var/tmp/{prefix}.XXXXXXXX"],
        capture_output=True,
        text=True,
        check=True,
    ).stdout.strip()
    env = dict(os.environ)
    env["COPYFILE_DISABLE"] = "1"
    tar_proc = subprocess.Popen(
        [
            "tar",
            "-C",
            str(REPO_ROOT),
            "--exclude=._*",
            "--exclude=.DS_Store",
            "--exclude=bin",
            "--exclude=obj",
            "-cf",
            "-",
            *rel_paths,
        ],
        stdout=subprocess.PIPE,
        env=env,
    )
    assert tar_proc.stdout is not None
    extract_proc = subprocess.run(
        ["docker", "exec", "-i", container, "tar", "-C", stage, "-xf", "-"],
        stdin=tar_proc.stdout,
        stderr=subprocess.DEVNULL,
        check=False,
    )
    tar_proc.stdout.close()
    tar_rc = tar_proc.wait()
    if tar_rc != 0 or extract_proc.returncode != 0:
        cleanup_container_stage(container, stage)
        raise RuntimeError(f"打包源码发送到容器 {container} 失败（tar={tar_rc}, extract={extract_proc.returncode}）")
    return stage


def cleanup_container_stage(container: str, stage: str) -> None:
    subprocess.run(
        ["docker", "exec", container, "rm", "-rf", "--", stage],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        check=False,
    )


def check_vulnerabilities_json(raw_json: str, project_rel: str) -> None:
    data = json.loads(raw_json)
    severe: List[str] = []
    for proj in data.get("projects", []):
        for fw in proj.get("frameworks", []):
            for group in ("topLevelPackages", "transitivePackages"):
                for pkg in fw.get(group, []) or []:
                    for vuln in pkg.get("vulnerabilities", []) or []:
                        sev = str(vuln.get("severity", "")).lower()
                        if sev in ("high", "critical"):
                            severe.append(f"{pkg.get('id')}@{pkg.get('resolvedVersion')} ({sev}): {vuln.get('advisoryurl')}")
    if severe:
        raise RuntimeError(f"{project_rel} 检测到高危/严重传递漏洞：\n" + "\n".join(severe))


def run_plugin_tests(plugins: Sequence[Dict[str, Any]], use_local: bool, container: str, runtime_dir: str) -> None:
    test_plugins = [p for p in plugins if p.get("testProject")]
    if not test_plugins:
        return
    if use_local:
        for p in test_plugins:
            tp = p["testProject"]
            print(f"=== 测试 {p['id']} ({tp}) ===", flush=True)
            subprocess.run(
                ["dotnet", "test", str(REPO_ROOT / tp), "-c", "Release", f"-p:NetPressRuntimeDir={runtime_dir}"],
                check=True,
            )
        return

    rel_paths: List[str] = ["Directory.Build.props"]
    seen: Set[str] = set(rel_paths)
    for p in test_plugins:
        for rel in (Path(p["project"]).parent.as_posix(), Path(p["testProject"]).parent.as_posix()):
            if rel not in seen:
                seen.add(rel)
                rel_paths.append(rel)

    stage = stage_paths_to_container(container, rel_paths, "nplus-test")
    try:
        for p in test_plugins:
            tp = p["testProject"]
            print(f"=== 容器测试 {p['id']} ({tp}) ===", flush=True)
            subprocess.run(
                [
                    "docker",
                    "exec",
                    "-w",
                    stage,
                    container,
                    "dotnet",
                    "test",
                    tp,
                    "-c",
                    "Release",
                    f"-p:NetPressRuntimeDir={runtime_dir}",
                ],
                check=True,
            )
    finally:
        cleanup_container_stage(container, stage)


def pack_and_audit_plugins(
    plugins: Sequence[Dict[str, Any]],
    output_dir: Path,
    use_local: bool,
    container: str,
    runtime_dir: str,
    skip_vuln: bool = False,
) -> Dict[str, Tuple[Path, Dict[str, Any]]]:
    output_dir.mkdir(parents=True, exist_ok=True)
    # 清理目标插件旧临时输出，防止混包
    for old_pkg in output_dir.glob("*.nupkg"):
        old_pkg.unlink()

    if use_local:
        for p in plugins:
            pid = p["id"]
            ver = SemVer.parse(p["version"]).normalized()
            proj = p["project"]
            print(f"=== 本机打包 {pid} ({ver}) ===", flush=True)
            subprocess.run(
                [
                    "dotnet",
                    "pack",
                    str(REPO_ROOT / proj),
                    "-c",
                    "Release",
                    f"-p:Version={ver}",
                    f"-p:NetPressRuntimeDir={runtime_dir}",
                    "-p:ContinuousIntegrationBuild=true",
                    "-o",
                    str(output_dir),
                ],
                check=True,
            )
            if not skip_vuln:
                vuln_proc = subprocess.run(
                    [
                        "dotnet",
                        "list",
                        str(REPO_ROOT / proj),
                        "package",
                        "--vulnerable",
                        "--include-transitive",
                        "--format",
                        "json",
                    ],
                    capture_output=True,
                    text=True,
                    check=True,
                )
                check_vulnerabilities_json(vuln_proc.stdout, proj)
    else:
        rel_paths: List[str] = ["Directory.Build.props"]
        seen: Set[str] = set(rel_paths)
        for p in plugins:
            rel = Path(p["project"]).parent.as_posix()
            if rel not in seen:
                seen.add(rel)
                rel_paths.append(rel)

        stage = stage_paths_to_container(container, rel_paths, "nplus-pack")
        try:
            subprocess.run(["docker", "exec", container, "mkdir", "-p", f"{stage}/out"], check=True)
            for p in plugins:
                pid = p["id"]
                ver = SemVer.parse(p["version"]).normalized()
                proj = p["project"]
                print(f"=== 容器打包 {pid} ({ver}) ===", flush=True)
                subprocess.run(
                    [
                        "docker",
                        "exec",
                        "-w",
                        stage,
                        container,
                        "dotnet",
                        "pack",
                        proj,
                        "-c",
                        "Release",
                        f"-p:Version={ver}",
                        f"-p:NetPressRuntimeDir={runtime_dir}",
                        "-p:ContinuousIntegrationBuild=true",
                        "-o",
                        f"{stage}/out",
                    ],
                    check=True,
                )
                if not skip_vuln:
                    vuln_proc = subprocess.run(
                        [
                            "docker",
                            "exec",
                            "-w",
                            stage,
                            container,
                            "dotnet",
                            "list",
                            proj,
                            "package",
                            "--vulnerable",
                            "--include-transitive",
                            "--format",
                            "json",
                        ],
                        capture_output=True,
                        text=True,
                        check=True,
                    )
                    check_vulnerabilities_json(vuln_proc.stdout, proj)

            tar_bytes = subprocess.run(
                ["docker", "exec", container, "tar", "-C", f"{stage}/out", "-cf", "-", "."],
                capture_output=True,
                check=True,
            ).stdout
            with tarfile.open(fileobj=io.BytesIO(tar_bytes), mode="r:") as tf:
                for member in tf.getmembers():
                    if not member.isfile() or not member.name.endswith(".nupkg"):
                        continue
                    safe_name = Path(member.name).name
                    extracted = tf.extractfile(member)
                    if extracted is None:
                        continue
                    (output_dir / safe_name).write_bytes(extracted.read())
        finally:
            cleanup_container_stage(container, stage)

    results: Dict[str, Tuple[Path, Dict[str, Any]]] = {}
    for p in plugins:
        pid = p["id"]
        ver = SemVer.parse(p["version"]).normalized()
        pkg_path = output_dir / f"{pid}.{ver}.nupkg"
        if not pkg_path.is_file():
            raise SystemExit(f"ERROR: 未找到预期产物 {pkg_path}")
        audited = audit_single_nupkg(pkg_path, expected_id=pid, expected_version=ver)
        print(f"AUDIT OK  {audited['id']} {audited['version']} ({audited['tfm']}, {audited['size']} B) sha256={audited['sha256']}")
        results[pid] = (pkg_path, audited)
    return results


def build_extra_catalog(data: Dict[str, Any], icons_dir: Optional[Path] = None) -> Tuple[Dict[str, Any], List[Tuple[str, bytes]]]:
    source_repo = data.get("sourceRepository", "0xddy/NPlus")
    verified = bool(data.get("verified", True))
    exported_icons: List[Tuple[str, bytes]] = []
    if icons_dir is not None:
        icons_dir.mkdir(parents=True, exist_ok=True)

    plugins_out: List[Dict[str, Any]] = []
    for p in data.get("plugins", []):
        if p.get("channel", "marketplace") != "marketplace":
            continue
        item: Dict[str, Any] = {
            "id": p["id"],
            "category": p["category"],
            "tags": p.get("tags") or [],
            "featured": bool(p.get("featured", False)),
            "repository": p.get("repository") or source_repo,
            "verified": bool(p.get("verified", verified)),
        }
        if p.get("homepage"):
            item["homepage"] = p["homepage"]
        if p.get("icon"):
            icon_src = REPO_ROOT / p["icon"]
            if not icon_src.is_file():
                raise SystemExit(f"ERROR: 插件 {p['id']} 声明的图标不存在：{p['icon']}")
            png_bytes = validate_png_icon(icon_src)
            item["icon"] = f"icons/{p['id']}.png"
            exported_icons.append((f"catalog/icons/{p['id']}.png", png_bytes))
            if icons_dir is not None:
                (icons_dir / f"{p['id']}.png").write_bytes(png_bytes)
        plugins_out.append(item)

    doc = {
        "schema": "netpress-marketplace-extra-catalog/v1",
        "sourceRepository": source_repo,
        "verified": verified,
        "categories": data.get("categories") or [],
        "plugins": plugins_out,
    }
    return doc, exported_icons


def sync_github_file(repo_slug: str, repo_path: str, content_bytes: bytes, message: str, token: str) -> bool:
    quoted_path = "/".join(urllib.parse.quote(seg, safe="") for seg in repo_path.split("/"))
    url = f"https://api.github.com/repos/{repo_slug}/contents/{quoted_path}"
    existing_sha: Optional[str] = None
    existing_bytes: Optional[bytes] = None
    headers = {
        "Accept": "application/vnd.github+json",
        "Authorization": f"Bearer {token}",
        "User-Agent": "NPlus-Marketplace-Tool/1.0",
    }
    try:
        req = urllib.request.Request(url, headers=headers, method="GET")
        with urllib.request.urlopen(req, timeout=20) as resp:
            meta = json.loads(resp.read().decode("utf-8"))
            existing_sha = meta.get("sha")
            raw_b64 = meta.get("content", "")
            if raw_b64:
                existing_bytes = base64.b64decode(raw_b64)
    except urllib.error.HTTPError as exc:
        if exc.code != 404:
            err_body = exc.read().decode("utf-8", errors="replace")[:500]
            raise RuntimeError(f"读取 {repo_slug}/{repo_path} 失败 HTTP {exc.code}: {err_body}") from exc

    if existing_bytes == content_bytes:
        return False

    payload: Dict[str, Any] = {
        "message": message,
        "content": base64.b64encode(content_bytes).decode("ascii"),
        "branch": "main",
    }
    if existing_sha:
        payload["sha"] = existing_sha
    github_request_json("PUT", url, token=token, payload=payload)
    return True


def make_release_tag(plugins: Sequence[Dict[str, Any]], existing_tags: Set[str], explicit_tag: Optional[str]) -> str:
    if explicit_tag:
        tag = explicit_tag.strip()
        if "/" in tag or tag.startswith("v"):
            raise SystemExit(f"ERROR: 发布标签不得包含 '/' 或以 'v' 开头：{tag}")
        if not (tag.startswith("marketplace-") or tag.startswith("plugin-")):
            raise SystemExit(f"ERROR: 发布标签必须以 'marketplace-' 或 'plugin-' 开头：{tag}")
        return tag

    if len(plugins) == 1:
        p = plugins[0]
        return f"plugin-{p['id']}-{SemVer.parse(p['version']).normalized()}"

    date_str = datetime.now(timezone.utc).strftime("%Y.%m.%d")
    prefix = f"marketplace-nplus-{date_str}."
    seq = 1
    while f"{prefix}{seq}" in existing_tags:
        seq += 1
    return f"{prefix}{seq}"


def canonical_release_download_url(repo_slug: str, tag: str, filename: str) -> str:
    return f"https://github.com/{repo_slug}/releases/download/{tag}/{urllib.parse.quote(filename)}"


def is_untagged_download_url(url: Optional[str]) -> bool:
    return "/releases/download/untagged-" in (url or "")


def build_release_manifest(
    repo_slug: str,
    tag: str,
    commit: str,
    published_at: str,
    plugins: Sequence[Dict[str, Any]],
    packed: Dict[str, Tuple[Path, Dict[str, Any]]],
    assets_by_name: Optional[Dict[str, Dict[str, Any]]] = None,
) -> Dict[str, Any]:
    items: List[Dict[str, Any]] = []
    for p in plugins:
        pid = p["id"]
        pkg_path, audited = packed[pid]
        filename = pkg_path.name
        asset_info = (assets_by_name or {}).get(filename) or {}
        # Draft Release 阶段 GitHub API 返回的 browser_download_url 含临时 untagged-<hash>，
        # Release 转正式发布后该地址立即失效（HTTP 404）；仅复用真实 assetId，下载地址必须按正式 tag 拼接。
        download_url = canonical_release_download_url(repo_slug, tag, filename)
        notes_path = plugin_dir_of(p) / "CHANGELOG.md"
        release_notes = notes_path.read_text(encoding="utf-8")[:16384] if notes_path.is_file() else ""

        items.append(
            {
                "kind": "plugin",
                "id": pid,
                "version": audited["version"],
                "filename": filename,
                "downloadUrl": download_url,
                "sha256": audited["sha256"],
                "size": audited["size"],
                "tfm": audited["tfm"],
                "tag": tag,
                "commit": commit,
                "inputFingerprint": compute_input_fingerprint(REPO_ROOT, p, rev="HEAD"),
                "publishedAt": published_at,
                "assetId": asset_info.get("id"),
                "manifest": audited["manifest"],
                "descriptionEn": audited.get("descriptionEn") or "",
                "releaseNotes": release_notes,
            }
        )

    return {
        "schema": "netpress-release-manifest/v1",
        "repository": repo_slug,
        "tag": tag,
        "commit": commit,
        "generatedAt": published_at,
        "items": items,
    }


def wait_for_pages_and_verify(
    repo_slug: str,
    marketplace_base_url: str,
    token: str,
    dispatched_at_epoch: float,
    expected_items: Sequence[Dict[str, Any]],
    timeout_sec: int,
    expected_generation: Optional[str] = None,
    expected_icon_ids: Sequence[str] = (),
) -> None:
    deadline = time.time() + timeout_sec
    print(f"等待 {repo_slug} 的 deploy-pages.yml 完成并校验线上索引（超时 {timeout_sec}s）...", flush=True)

    run_done = False
    while time.time() < deadline:
        runs_resp = github_request_json(
            "GET",
            f"https://api.github.com/repos/{repo_slug}/actions/workflows/deploy-pages.yml/runs?per_page=10",
            token=token,
        )
        matching_runs = []
        for r in runs_resp.get("workflow_runs", []):
            created = r.get("created_at", "")
            try:
                dt = datetime.strptime(created, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
            except ValueError:
                continue
            if dt.timestamp() >= dispatched_at_epoch - 15 and r.get("event") == "workflow_dispatch":
                matching_runs.append(r)

        if matching_runs:
            latest = matching_runs[0]
            status = latest.get("status")
            conclusion = latest.get("conclusion")
            if status == "completed":
                if conclusion != "success":
                    raise RuntimeError(f"deploy-pages.yml 失败：conclusion={conclusion} url={latest.get('html_url')}")
                print(f"deploy-pages.yml 成功完成：{latest.get('html_url')}", flush=True)
                run_done = True
                break
        time.sleep(5)

    if not run_done:
        raise RuntimeError(f"等待 deploy-pages.yml 完成超时（>{timeout_sec}s）")

    # 校验 GitHub Pages 线上 index.json 与对应 detailUrl 摘要
    base = marketplace_base_url.rstrip("/")
    while time.time() < deadline:
        try:
            index_doc = fetch_json_public(f"{base}/index.json?ts={int(time.time())}")
            if expected_generation and index_doc.get("generation") != expected_generation:
                time.sleep(4)
                continue
            by_id = {pkg["id"]: pkg for pkg in index_doc.get("packages", [])}
            all_ok = True
            for item in expected_items:
                pid = item["id"]
                ver = item["version"]
                sha = item["sha256"]
                pkg = by_id.get(pid)
                if not pkg:
                    all_ok = False
                    break
                ver_entry = next((v for v in pkg.get("versions", []) if v.get("version") == ver), None)
                if (
                    not ver_entry
                    or ver_entry.get("sha256") != sha
                    or ver_entry.get("downloadUrl") != item["downloadUrl"]
                    or is_untagged_download_url(ver_entry.get("downloadUrl"))
                ):
                    all_ok = False
                    break
                detail_url = f"{base}/{pkg['detailUrl']}?ts={int(time.time())}"
                req = urllib.request.Request(detail_url, headers={"Cache-Control": "no-cache", "User-Agent": "NPlus-Marketplace-Tool/1.0"})
                with urllib.request.urlopen(req, timeout=20) as resp:
                    detail_bytes = resp.read()
                if hashlib.sha256(detail_bytes).hexdigest() != pkg.get("detailSha256"):
                    all_ok = False
                    break
                detail_doc = json.loads(detail_bytes.decode("utf-8"))
                detail_ver = next((v for v in detail_doc.get("versions", []) if v.get("version") == ver), None)
                if (
                    not detail_ver
                    or detail_ver.get("downloadUrl") != item["downloadUrl"]
                    or is_untagged_download_url(detail_ver.get("downloadUrl"))
                ):
                    all_ok = False
                    break
            if all_ok:
                for icon_pid in expected_icon_ids:
                    pkg = by_id.get(icon_pid)
                    icon_rel = pkg.get("iconUrl") if pkg else None
                    if not icon_rel:
                        all_ok = False
                        break
                    icon_url = f"{base}/{icon_rel}?ts={int(time.time())}"
                    req = urllib.request.Request(icon_url, headers={"Cache-Control": "no-cache", "User-Agent": "NPlus-Marketplace-Tool/1.0"})
                    with urllib.request.urlopen(req, timeout=20) as resp:
                        icon_bytes = resp.read()
                    if len(icon_bytes) < 24 or icon_bytes[:8] != b"\x89PNG\r\n\x1a\n":
                        all_ok = False
                        break
            if all_ok:
                print(f"线上索引校验通过：共 {len(index_doc.get('packages', []))} 个插件，generation={index_doc.get('generation')}")
                return
        except Exception:
            pass
        time.sleep(4)

    raise RuntimeError("deploy-pages.yml 已成功，但在超时时间内未能从 GitHub Pages 读取到全部新发布插件。")


def cmd_status(args: argparse.Namespace) -> int:
    data = load_marketplace()
    head_proc = run_git(REPO_ROOT, "rev-parse", "HEAD", check=False)
    head = head_proc.stdout.strip() if head_proc.returncode == 0 else None
    dirty = detect_dirty_paths(REPO_ROOT)

    online: Optional[Dict[str, Any]] = None
    if args.online:
        token = resolve_github_token(required=False)
        online = fetch_online_state(data["repository"], data["marketplaceBaseUrl"], token)

    rows: List[Dict[str, Any]] = []
    for entry in data.get("plugins", []):
        if entry.get("channel", "marketplace") != "marketplace":
            continue
        pid = entry["id"]
        vers = read_plugin_versions(entry)
        aligned = versions_aligned(vers)
        desired_ver = SemVer.parse(entry["version"]).normalized()
        head_fp = compute_input_fingerprint(REPO_ROOT, entry, rev="HEAD") if head else None
        watch_prefixes = [w.replace("\\", "/").rstrip("/") + "/" for w in entry.get("watchPaths", [])]
        dirty_files = [
            p for p in dirty["modified"] + dirty["untracked"]
            if any(p.startswith(prefix) or p == prefix.rstrip("/") for prefix in watch_prefixes)
        ]

        baseline_ver: Optional[str] = None
        if not aligned:
            status = "VERSION_MISMATCH"
            note = f"版本号不一致（marketplace={vers['marketplace']}, plugin.json={vers['pluginJson']}, csproj={vers['csproj']}）"
        elif online is not None:
            rel_items = [v for (k_id, _), v in online["releasedItems"].items() if k_id == pid]
            rel_items.sort(key=lambda x: SemVer.parse(x["version"]).sort_key())
            latest_rel = rel_items[-1] if rel_items else None
            exact_rel = online["releasedItems"].get((pid, desired_ver))
            exact_page = online["pagesVersions"].get((pid, desired_ver))
            baseline_ver = latest_rel["version"] if latest_rel else None

            if exact_rel is not None:
                if is_untagged_download_url(exact_rel.get("downloadUrl")) or is_untagged_download_url(
                    (exact_page or {}).get("downloadUrl")
                ):
                    status = "BROKEN_DOWNLOAD_URL"
                    note = f"线上 downloadUrl 含失效 Draft 路径 untagged-*（{exact_rel['tag']}），下载将 404"
                elif exact_rel.get("inputFingerprint") and head_fp and exact_rel["inputFingerprint"] != head_fp:
                    status = "NEEDS_BUMP" if exact_page is not None else "DRIFT_OR_REGRESSION"
                    note = f"相对线上 {desired_ver} 输入指纹已变化，建议升至 {suggest_next_version(desired_ver)}"
                elif exact_page is not None and exact_page.get("sha256") == exact_rel.get("sha256"):
                    status = "PUBLISHED"
                    note = f"已上架（{exact_rel['tag']}）"
                else:
                    status = "RELEASED_PENDING_INDEX"
                    note = f"Release 已发（{exact_rel['tag']}），待 Pages 索引同步"
            elif latest_rel is None:
                status = "NEW_FIRST_RELEASE"
                note = f"线上无历史版本，待首发 {desired_ver}"
            else:
                if SemVer.parse(desired_ver) < SemVer.parse(latest_rel["version"]):
                    status = "DRIFT_OR_REGRESSION"
                    note = f"目标版本 {desired_ver} 低于线上最新 {latest_rel['version']}"
                else:
                    status = "READY_TO_PUBLISH"
                    note = f"已涨版（{latest_rel['version']} -> {desired_ver}），可发布上架"
        else:
            status = "LOCAL_ONLY"
            note = "版本一致（添加 --online 核对线上市场状态）"

        rows.append(
            {
                "id": pid,
                "version": desired_ver,
                "versions": vers,
                "baselineVersion": baseline_ver,
                "headFingerprint": head_fp[:12] if head_fp else None,
                "status": status,
                "dirtyFiles": dirty_files,
                "note": note,
            }
        )

    payload = {
        "mode": "online" if online is not None else "offline",
        "head": head,
        "dirtyWorkspace": dirty,
        "plugins": rows,
    }
    if args.json:
        print(json.dumps(payload, ensure_ascii=False, indent=2))
        return 0

    head_label = head[:10] if head else "(no commit)"
    print(f"模式: {'在线权威核对' if online is not None else '离线本地校验'} | HEAD: {head_label}")
    print(f"{'插件 ID':<24} {'目标版本':<16} {'基线版本':<16} {'状态':<24} 说明")
    print("-" * 112)
    for r in rows:
        base = r["baselineVersion"] or "-"
        suffix = f" [工作区未提交:{len(r['dirtyFiles'])}文件]" if r["dirtyFiles"] else ""
        print(f"{r['id']:<24} {r['version']:<16} {base:<16} {r['status']:<24} {r['note']}{suffix}")
    return 0


def cmd_bump(args: argparse.Namespace) -> int:
    data = load_marketplace()
    targets = resolve_plugins(data, args.plugins)
    changes: List[Tuple[str, str, str]] = []
    planned: List[Tuple[Dict[str, Any], str, str]] = []

    for entry in targets:
        old = SemVer.parse(entry["version"]).normalized()
        new = SemVer.parse(args.to).normalized() if args.to else suggest_next_version(old, args.mode)
        if SemVer.parse(new) <= SemVer.parse(old):
            raise SystemExit(f"ERROR: {entry['id']} 新版本 {new} 必须严格大于当前版本 {old}")
        planned.append((entry, old, new))

    for entry, old, new in planned:
        entry["version"] = new
        pdir = plugin_dir_of(entry)

        manifest_path = pdir / "plugin.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
        manifest["version"] = new
        manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

        csproj_path = REPO_ROOT / entry["project"]
        csproj_text = csproj_path.read_text(encoding="utf-8")
        new_csproj_text, count = CSPROJ_VERSION_RE.subn(rf"\g<1>{new}\g<3>", csproj_text, count=1)
        if count != 1:
            raise SystemExit(f"ERROR: 未在 {entry['project']} 中找到唯一的 <Version> 标签")
        csproj_path.write_text(new_csproj_text, encoding="utf-8")

        changes.append((entry["id"], old, new))

    save_marketplace(data)
    for pid, old, new in changes:
        print(f"  {pid}: {old} -> {new}")
    print("已同步更新 plugins/marketplace.json、plugin.json 与 .csproj。")
    return 0


def cmd_audit(args: argparse.Namespace) -> int:
    target = Path(args.target)
    files = sorted(target.glob("*.nupkg")) if target.is_dir() else [target]
    if not files:
        raise SystemExit(f"ERROR: 未找到 .nupkg：{target}")
    results = []
    for f in files:
        res = audit_single_nupkg(f, expected_id=args.expected_id, expected_version=args.expected_version)
        results.append(res)
        if not args.json:
            print(f"OK  {res['id']} {res['version']} ({res['tfm']}, {res['size']} B) sha256={res['sha256']}")
    if args.json:
        print(json.dumps(results, ensure_ascii=False, indent=2))
    return 0


def cmd_pack(args: argparse.Namespace) -> int:
    data = load_marketplace()
    targets = resolve_plugins(data, args.plugins)
    for entry in targets:
        vers = read_plugin_versions(entry)
        if not versions_aligned(vers):
            raise SystemExit(f"ERROR: {entry['id']} 版本号不一致：{vers}，请先运行 bump 或手动对齐。")
    use_local, container, runtime_dir = should_use_local_dotnet(args)
    out_dir = Path(args.output_dir).resolve()
    pack_and_audit_plugins(targets, out_dir, use_local, container, runtime_dir, skip_vuln=args.skip_vuln)
    print(f"全部打包与审计完成 -> {out_dir}")
    return 0


def cmd_export_catalog(args: argparse.Namespace) -> int:
    data = load_marketplace()
    icons_dir = Path(args.icons_dir).resolve() if args.icons_dir else None
    doc, exported_icons = build_extra_catalog(data, icons_dir=icons_dir)
    rendered = json.dumps(doc, ensure_ascii=False, indent=2) + "\n"
    if args.output:
        out = Path(args.output)
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_text(rendered, encoding="utf-8")
        print(f"已导出扩展市场目录（{len(doc['plugins'])} 个插件，{len(exported_icons)} 张图标）-> {out}")
    else:
        print(rendered, end="")
    return 0


def cmd_publish(args: argparse.Namespace) -> int:
    data = load_marketplace()
    repo_slug = data["repository"]
    marketplace_base_url = data["marketplaceBaseUrl"]
    catalog_path = data.get("catalogPath", "catalog/extra/nplus.json")
    explicit_all = (not args.plugins) or args.plugins.strip().lower() == "all"
    requested = resolve_plugins(data, args.plugins)

    # 1. 工作区与三处版本号检查
    dirty = detect_dirty_paths(REPO_ROOT)
    has_dirty = bool(dirty["modified"] or dirty["untracked"])
    if has_dirty and not args.allow_dirty and not args.dry_run:
        items = dirty["modified"] + dirty["untracked"]
        raise SystemExit(
            "ERROR: 检测到未提交改动，请先提交到 git 或加 --allow-dirty / --dry-run：\n  " + "\n  ".join(items[:20])
        )

    for entry in requested:
        vers = read_plugin_versions(entry)
        if not versions_aligned(vers):
            raise SystemExit(f"ERROR: {entry['id']} 三处版本号不一致：{vers}")

    head_proc = run_git(REPO_ROOT, "rev-parse", "HEAD", check=False)
    head_commit = head_proc.stdout.strip() if head_proc.returncode == 0 else "uncommitted"

    # 2. 在线核对不可变锁
    token = resolve_github_token(required=not args.dry_run)
    online: Optional[Dict[str, Any]] = None
    if token or not args.dry_run:
        online = fetch_online_state(repo_slug, marketplace_base_url, token)
    else:
        try:
            online = fetch_online_state(repo_slug, marketplace_base_url, None)
        except Exception as exc:
            print(f"提示：dry-run 离线跳过在线锁检查（{exc}）")

    released_items = online["releasedItems"] if online else {}
    existing_tags = online["releaseTags"] if online else set()

    to_publish: List[Dict[str, Any]] = []
    for entry in requested:
        pid = entry["id"]
        ver = SemVer.parse(entry["version"]).normalized()
        if (pid, ver) in released_items:
            rel_item = released_items[(pid, ver)]
            head_fp = compute_input_fingerprint(REPO_ROOT, entry, rev="HEAD") if head_commit != "uncommitted" else None
            drifted = bool(rel_item.get("inputFingerprint") and head_fp and rel_item["inputFingerprint"] != head_fp)
            if not explicit_all and not args.dry_run:
                hint = "（且源码已变化）" if drifted else ""
                raise SystemExit(
                    f"ERROR: {pid} {ver} 已在 {rel_item['tag']} 正式发布{hint}，不可变资产禁止覆盖。"
                    f"请先运行：python3 scripts/marketplace.py bump {pid}"
                )
            if drifted:
                print(f"警告：{pid} {ver} 已发布但源码已变化，建议先运行 bump {pid}。")
            else:
                print(f"跳过已发布版本：{pid} {ver}（{rel_item['tag']}）")
        else:
            to_publish.append(entry)

    if not to_publish:
        if args.dry_run:
            print("全部请求插件均已在线发布；dry-run 仍继续执行本地打包与审计演练。")
            to_publish = list(requested)
        else:
            assert token is not None
            catalog_doc, exported_icons = build_extra_catalog(data)
            catalog_bytes = (json.dumps(catalog_doc, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
            changed = False
            for icon_repo_path, png_bytes in exported_icons:
                if sync_github_file(repo_slug, icon_repo_path, png_bytes, f"同步 NPlus 插件图标 {Path(icon_repo_path).name}", token):
                    print(f"已同步更新 {icon_repo_path}")
                    changed = True
            if sync_github_file(repo_slug, catalog_path, catalog_bytes, "同步 NPlus 扩展市场目录元数据", token):
                print(f"已同步更新 {catalog_path}")
                changed = True
            if changed and not args.skip_pages:
                gen = f"nplus-{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}"
                dispatched_at = time.time()
                github_request_json(
                    "POST",
                    f"https://api.github.com/repos/{repo_slug}/actions/workflows/deploy-pages.yml/dispatches",
                    token=token,
                    payload={"ref": "main", "inputs": {"generation": gen}},
                )
                print(f"已触发 deploy-pages.yml（generation={gen}）")
                if args.wait_pages and online:
                    wait_for_pages_and_verify(
                        repo_slug,
                        marketplace_base_url,
                        token,
                        dispatched_at,
                        [],
                        args.wait_timeout,
                        expected_generation=gen,
                        expected_icon_ids=[p["id"] for p in catalog_doc["plugins"] if p.get("icon")],
                    )
            else:
                print("所有目标版本与目录元数据均为最新，无需发布。")
            return 0

    tag = make_release_tag(to_publish, existing_tags, args.tag)
    use_local, container, runtime_dir = should_use_local_dotnet(args)

    # 3. 执行单元测试、打包与静态安全审计
    if not args.skip_tests:
        run_plugin_tests(to_publish, use_local, container, runtime_dir)

    if args.dry_run:
        out_root = REPO_ROOT / "artifacts" / "marketplace-dry-run" / tag
        packed = pack_and_audit_plugins(to_publish, out_root, use_local, container, runtime_dir, skip_vuln=args.skip_vuln)
        published_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        manifest_doc = build_release_manifest(repo_slug, tag, head_commit, published_at, to_publish, packed)
        (out_root / "release-manifest.json").write_text(json.dumps(manifest_doc, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        catalog_doc, _ = build_extra_catalog(data, icons_dir=out_root / "icons")
        (out_root / "nplus.json").write_text(json.dumps(catalog_doc, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(f"\n[DRY-RUN] 完成！目标仓库={repo_slug}，Tag={tag}，插件={len(to_publish)} 个")
        print(f"[DRY-RUN] 预览产物目录：{out_root}")
        return 0

    assert token is not None
    assert online is not None

    with tempfile.TemporaryDirectory(prefix="nplus-pub-") as td:
        pkg_dir = Path(td) / "packages"
        packed = pack_and_audit_plugins(to_publish, pkg_dir, use_local, container, runtime_dir, skip_vuln=args.skip_vuln)

        # 4. 检查同名 Release（清理旧 Draft，禁止覆盖正式 Release）
        for rel in online["releases"]:
            if rel.get("tag_name") == tag:
                if not rel.get("draft"):
                    raise SystemExit(f"ERROR: 市场仓库 {repo_slug} 的 Release {tag} 已正式发布，禁止覆写！")
                github_request_json("DELETE", f"https://api.github.com/repos/{repo_slug}/releases/{rel['id']}", token=token)
                print(f"已清理历史未完成的同名 Draft Release：{tag}")

        is_prerelease = any("-" in SemVer.parse(p["version"]).normalized() for p in to_publish)
        plugin_list_md = "\n".join(f"- `{p['id']}` `{SemVer.parse(p['version']).normalized()}`" for p in to_publish)
        release_body = (
            f"NPlus 第三方扩展插件发布批次 `{tag}`（来源仓库：`{data.get('sourceRepository', '0xddy/NPlus')}`，`{head_commit[:10]}`）。\n\n"
            f"{plugin_list_md}"
        )

        # 5. 创建 Draft Release -> 上传 .nupkg -> 回读真实 assetId -> 生成并上传 release-manifest.json -> 原子发布
        print(f"创建 Draft Release {repo_slug}@{tag} ...", flush=True)
        draft = github_request_json(
            "POST",
            f"https://api.github.com/repos/{repo_slug}/releases",
            token=token,
            payload={
                "tag_name": tag,
                "target_commitish": "main",
                "name": f"NPlus Marketplace {tag}",
                "body": release_body,
                "draft": True,
                "prerelease": is_prerelease,
                "make_latest": "false",
            },
        )
        release_id = draft["id"]

        try:
            for p in to_publish:
                pkg_path, _audited = packed[p["id"]]
                print(f"上传资产 {pkg_path.name} ...", flush=True)
                github_upload_asset(
                    f"https://uploads.github.com/repos/{repo_slug}/releases/{release_id}/assets?name={urllib.parse.quote(pkg_path.name)}",
                    pkg_path,
                    "application/octet-stream",
                    token,
                )

            draft_assets = github_request_json(
                "GET",
                f"https://api.github.com/repos/{repo_slug}/releases/{release_id}/assets",
                token=token,
            )
            assets_by_name = {a["name"]: a for a in draft_assets if isinstance(a, dict) and a.get("name")}
            published_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
            manifest_doc = build_release_manifest(
                repo_slug,
                tag,
                head_commit,
                published_at,
                to_publish,
                packed,
                assets_by_name=assets_by_name,
            )
            manifest_path = Path(td) / "release-manifest.json"
            manifest_path.write_text(json.dumps(manifest_doc, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
            print("上传资产 release-manifest.json ...", flush=True)
            github_upload_asset(
                f"https://uploads.github.com/repos/{repo_slug}/releases/{release_id}/assets?name=release-manifest.json",
                manifest_path,
                "application/json",
                token,
            )

            published_rel = github_request_json(
                "PATCH",
                f"https://api.github.com/repos/{repo_slug}/releases/{release_id}",
                token=token,
                payload={"draft": False, "make_latest": "false"},
            )
            print(f"Release 已正式发布：{published_rel.get('html_url')}", flush=True)
        except Exception:
            try:
                github_request_json("DELETE", f"https://api.github.com/repos/{repo_slug}/releases/{release_id}", token=token)
                print(f"发布中途失败，已清理未完成的 Draft Release（id={release_id}）", file=sys.stderr)
            except Exception:
                pass
            raise

        published_assets = {
            a["name"]: a for a in (published_rel.get("assets") or []) if isinstance(a, dict) and a.get("name")
        }
        for item in manifest_doc["items"]:
            actual_url = (published_assets.get(item["filename"]) or {}).get("browser_download_url")
            if actual_url and actual_url != item["downloadUrl"]:
                raise RuntimeError(
                    f"发布后资产下载地址与 release-manifest.json 不一致：{item['filename']} "
                    f"manifest={item['downloadUrl']} actual={actual_url}"
                )

    # 6. 同步扩展市场目录 catalog/extra/nplus.json 与可选图标
    catalog_doc, exported_icons = build_extra_catalog(data)
    catalog_bytes = (json.dumps(catalog_doc, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    for icon_repo_path, png_bytes in exported_icons:
        if sync_github_file(repo_slug, icon_repo_path, png_bytes, f"同步 NPlus 插件图标 {Path(icon_repo_path).name}（{tag}）", token):
            print(f"已同步更新 {repo_slug}/{icon_repo_path}")

    if sync_github_file(repo_slug, catalog_path, catalog_bytes, f"同步 NPlus 扩展市场目录元数据（{tag}）", token):
        print(f"已同步更新 {repo_slug}/{catalog_path}")
    else:
        print(f"{repo_slug}/{catalog_path} 无变化，跳过写入")

    # 7. 触发公开市场仓 deploy-pages.yml 全量重建静态索引
    if not args.skip_pages:
        gen = f"nplus-{datetime.now(timezone.utc).strftime('%Y%m%d%H%M%S')}"
        dispatched_at = time.time()
        github_request_json(
            "POST",
            f"https://api.github.com/repos/{repo_slug}/actions/workflows/deploy-pages.yml/dispatches",
            token=token,
            payload={"ref": "main", "inputs": {"generation": gen}},
        )
        print(f"已触发 {repo_slug} 的 deploy-pages.yml（generation={gen}）", flush=True)
        if args.wait_pages:
            wait_for_pages_and_verify(
                repo_slug,
                marketplace_base_url,
                token,
                dispatched_at,
                manifest_doc["items"],
                args.wait_timeout,
                expected_generation=gen,
                expected_icon_ids=[p["id"] for p in catalog_doc["plugins"] if p.get("icon")],
            )

    print("上架/更新流程完成。")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="NPlus 插件应用市场管理工具")
    sub = parser.add_subparsers(dest="command", required=True)

    p_status = sub.add_parser("status", help="查看插件版本号一致性与线上市场发布状态")
    p_status.add_argument("--online", action="store_true", help="联网核对 0xddy/NetPress-Marketplace Releases 与 Pages 索引")
    p_status.add_argument("--json", action="store_true", help="输出 JSON 格式")
    p_status.set_defaults(func=cmd_status)

    p_bump = sub.add_parser("bump", help="同步递增 marketplace.json / plugin.json / .csproj 版本号")
    p_bump.add_argument("plugins", help="插件 ID/短名/目录名（逗号分隔），或 all")
    p_bump.add_argument("--mode", choices=["patch", "minor", "major", "next-preview"], default="patch")
    p_bump.add_argument("--to", help="显式指定目标语义化版本")
    p_bump.set_defaults(func=cmd_bump)

    p_pack = sub.add_parser("pack", help="打包并静态审计插件（自动选择本机 dotnet 或 Docker 容器）")
    p_pack.add_argument("plugins", nargs="?", default="all", help="插件 ID/短名/目录名（逗号分隔），默认 all")
    p_pack.add_argument("--output-dir", default="artifacts/packages", help="产物输出目录")
    p_pack.add_argument("--container", help="Docker 容器名（默认读取 NETPRESS_CONTAINER 或 netpress-tt5-dev-1）")
    p_pack.add_argument("--runtime-dir", help="NetPress 运行时 DLL 目录（默认 /lab/sites/tt5/runtime）")
    p_pack.add_argument("--local-dotnet", action="store_true", help="强制使用本机 dotnet 构建")
    p_pack.add_argument("--skip-vuln", action="store_true", help="跳过高危传递依赖漏洞检查")
    p_pack.set_defaults(func=cmd_pack)

    p_audit = sub.add_parser("audit", help="对 .nupkg 执行静态安全与身份审计")
    p_audit.add_argument("target", help=".nupkg 文件或目录")
    p_audit.add_argument("--expected-id", help="期望的插件 ID")
    p_audit.add_argument("--expected-version", help="期望的版本号")
    p_audit.add_argument("--json", action="store_true", help="输出 JSON 格式")
    p_audit.set_defaults(func=cmd_audit)

    p_cat = sub.add_parser("export-catalog", help="导出扩展市场目录 catalog/extra/nplus.json")
    p_cat.add_argument("--output", help="输出路径；省略打印到 stdout")
    p_cat.add_argument("--icons-dir", help="可选：校验并导出 PNG 图标到目录")
    p_cat.set_defaults(func=cmd_export_catalog)

    p_pub = sub.add_parser("publish", help="测试、打包、审计并上架/更新插件到 NetPress 应用市场")
    p_pub.add_argument("plugins", nargs="?", default="all", help="插件 ID/短名/目录名（逗号分隔），默认 all")
    p_pub.add_argument("--tag", help="显式指定发布 Tag（禁止 '/' 或以 'v' 开头）")
    p_pub.add_argument("--dry-run", action="store_true", help="仅本地演练，不向 GitHub 执行任何写操作")
    p_pub.add_argument("--allow-dirty", action="store_true", help="允许工作区存在未提交改动时发布")
    p_pub.add_argument("--skip-tests", action="store_true", help="跳过单元测试")
    p_pub.add_argument("--skip-vuln", action="store_true", help="跳过高危传递依赖漏洞检查")
    p_pub.add_argument("--skip-pages", action="store_true", help="跳过触发 GitHub Pages 索引重建")
    p_pub.add_argument("--wait-pages", action="store_true", help="等待 deploy-pages.yml 完成并校验线上索引")
    p_pub.add_argument("--wait-timeout", type=int, default=300, help="等待 Pages 部署超时秒数（默认 300）")
    p_pub.add_argument("--container", help="Docker 容器名（默认读取 NETPRESS_CONTAINER 或 netpress-tt5-dev-1）")
    p_pub.add_argument("--runtime-dir", help="NetPress 运行时 DLL 目录（默认 /lab/sites/tt5/runtime）")
    p_pub.add_argument("--local-dotnet", action="store_true", help="强制使用本机 dotnet 构建")
    p_pub.set_defaults(func=cmd_publish)

    args = parser.parse_args()
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
