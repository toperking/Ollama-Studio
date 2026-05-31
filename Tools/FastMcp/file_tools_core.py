from __future__ import annotations

import fnmatch
import os
from pathlib import Path


SKIP_NAMES = {".git", "bin", "obj", "node_modules", ".vs"}


def workspace_root() -> Path:
    root = os.environ.get("OLLAMA_MODEL_CREATOR_WORKSPACE", "").strip()
    if not root:
        raise ValueError("Open a workspace folder first.")

    resolved = Path(root).resolve()
    if not resolved.exists() or not resolved.is_dir():
        raise ValueError("Workspace folder does not exist.")

    return resolved


def safe_path(path: str = ".") -> Path:
    root = workspace_root()
    relative = (path or ".").strip().strip("\"'")
    candidate = (root / relative).resolve()
    if candidate != root and root not in candidate.parents:
        raise ValueError("Path escapes the workspace.")
    return candidate


def list_files(folder: str = ".", limit: int = 500) -> str:
    target = safe_path(folder)
    if not target.exists() or not target.is_dir():
        return f"[ERR] Directory not found: {folder or '.'}"

    effective_limit = max(1, min(int(limit or 500), 5000))
    names = []
    for child in sorted(target.iterdir(), key=lambda item: item.name.lower()):
        if child.name in SKIP_NAMES or child.name.startswith("."):
            continue
        suffix = "/" if child.is_dir() else ""
        names.append(child.name + suffix)
        if len(names) > effective_limit:
            break

    if not names:
        return f"[OK] list {folder or '.'}\n(empty directory)"

    truncated = len(names) > effective_limit
    if truncated:
        names = names[:effective_limit]

    output = f"[OK] list {folder or '.'}\n" + "\n".join(names)
    if truncated:
        output += f"\n\n[{effective_limit} entries limit reached.]"
    return output


def read_file(path: str, offset: int = 1, limit: int = 0) -> str:
    target = safe_path(path)
    if not target.exists() or not target.is_file():
        return f"[ERR] File not found: {path}"
    if target.stat().st_size > 1024 * 1024:
        return f"[ERR] File too large to read: {path}"

    content = target.read_text(encoding="utf-8")
    lines = content.replace("\r\n", "\n").replace("\r", "\n").split("\n")
    start = max(1, int(offset or 1))
    if start > len(lines):
        return f"[ERR] Offset {start} is beyond end of file ({len(lines)} lines total): {path}"

    selected = lines[start - 1 :]
    if limit and int(limit) > 0:
        selected = selected[: int(limit)]

    return f"[OK] read {path}\n```text\n" + "\n".join(selected) + "\n```"


def write_file(path: str, content: str) -> str:
    target = safe_path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(content or "", encoding="utf-8")
    return f"[OK] wrote {path}"


def create_file(path: str, content: str) -> str:
    target = safe_path(path)
    if target.exists():
        return f"[ERR] File already exists: {path}"
    if not (content or "").strip():
        return f"[ERR] create requires complete content: {path}"

    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(content, encoding="utf-8")
    return f"[OK] created {path}"


def replace_text(path: str, old_text: str, new_text: str) -> str:
    if not old_text:
        return "[ERR] replace requires old_text."

    target = safe_path(path)
    if not target.exists() or not target.is_file():
        return f"[ERR] File not found: {path}"

    content = target.read_text(encoding="utf-8")
    count = content.count(old_text)
    if count == 0:
        return f"[ERR] old_text not found in {path}"
    if count > 1:
        return f"[ERR] old_text is not unique in {path} ({count} matches)"

    target.write_text(content.replace(old_text, new_text or ""), encoding="utf-8")
    return f"[OK] replaced text in {path}"


def find_files(pattern: str, folder: str = ".", limit: int = 1000) -> str:
    if not pattern:
        return "[ERR] find requires pattern."

    root = safe_path(folder)
    if not root.exists() or not root.is_dir():
        return f"[ERR] Directory not found: {folder or '.'}"

    effective_limit = max(1, min(int(limit or 1000), 10000))
    results: list[str] = []
    for current_root, dirs, files in os.walk(root):
        dirs[:] = [name for name in dirs if name not in SKIP_NAMES and not name.startswith(".")]
        for name in files:
            relative = Path(current_root, name).relative_to(root).as_posix()
            if fnmatch.fnmatch(relative, pattern) or fnmatch.fnmatch(name, pattern):
                results.append(relative)
                if len(results) >= effective_limit:
                    break
        if len(results) >= effective_limit:
            break

    if not results:
        return "[OK] find\nNo files found matching pattern"
    return "[OK] find\n" + "\n".join(sorted(results, key=str.lower))


def search_text(pattern: str, path: str = ".", limit: int = 100) -> str:
    if not pattern:
        return "[ERR] search requires pattern."

    target = safe_path(path)
    if not target.exists():
        return f"[ERR] Path not found: {path or '.'}"

    files = [target] if target.is_file() else [
        item
        for item in target.rglob("*")
        if item.is_file() and not any(part in SKIP_NAMES for part in item.parts)
    ]

    effective_limit = max(1, min(int(limit or 100), 5000))
    lines_out: list[str] = []
    for file in files:
        try:
            text = file.read_text(encoding="utf-8")
        except Exception:
            continue
        for index, line in enumerate(text.splitlines(), start=1):
            if pattern in line:
                rel = file.relative_to(target if target.is_dir() else target.parent).as_posix()
                lines_out.append(f"{rel}:{index}: {line[:500]}")
                if len(lines_out) >= effective_limit:
                    return "[OK] search\n" + "\n".join(lines_out)

    if not lines_out:
        return "[OK] search\nNo matches found"
    return "[OK] search\n" + "\n".join(lines_out)
