from __future__ import annotations

try:
    from file_tools_core_pyd import (  # type: ignore
        create_file,
        find_files,
        list_files,
        read_file,
        replace_text,
        search_text,
        write_file,
    )
except ImportError:
    from file_tools_core import (
        create_file,
        find_files,
        list_files,
        read_file,
        replace_text,
        search_text,
        write_file,
    )

from fastmcp import FastMCP


mcp = FastMCP("ollama-model-creator-file-tools")


def guard_tool(callable_, *args, **kwargs) -> str:
    try:
        return callable_(*args, **kwargs)
    except Exception as exc:
        return f"[ERR] {exc}"


@mcp.tool()
def list_workspace(folder: str = ".", limit: int = 500) -> str:
    """List files and folders inside the selected workspace."""
    return guard_tool(list_files, folder, limit)


@mcp.tool()
def read_workspace_file(path: str, offset: int = 1, limit: int = 0) -> str:
    """Read a UTF-8 text file inside the selected workspace."""
    return guard_tool(read_file, path, offset, limit)


@mcp.tool()
def create_workspace_file(path: str, content: str) -> str:
    """Create a new UTF-8 file. Refuses to overwrite existing files."""
    return guard_tool(create_file, path, content)


@mcp.tool()
def write_workspace_file(path: str, content: str) -> str:
    """Write a UTF-8 file inside the selected workspace."""
    return guard_tool(write_file, path, content)


@mcp.tool()
def replace_workspace_text(path: str, old_text: str, new_text: str) -> str:
    """Replace one unique text block inside a workspace file."""
    return guard_tool(replace_text, path, old_text, new_text)


@mcp.tool()
def find_workspace_files(pattern: str, folder: str = ".", limit: int = 1000) -> str:
    """Find workspace files by glob pattern."""
    return guard_tool(find_files, pattern, folder, limit)


@mcp.tool()
def search_workspace_text(pattern: str, path: str = ".", limit: int = 100) -> str:
    """Search literal text inside workspace files."""
    return guard_tool(search_text, pattern, path, limit)


if __name__ == "__main__":
    mcp.run(transport="stdio", show_banner=False)
