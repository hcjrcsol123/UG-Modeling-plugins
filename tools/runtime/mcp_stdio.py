"""Source-tree launcher for the stdlib MCP server."""

from __future__ import annotations

from pathlib import Path
import sys


def main() -> int:
    launcher_dir = Path(__file__).resolve().parent
    if launcher_dir.name == "runtime" and launcher_dir.parent.name == "tools":
        project_root = launcher_dir.parent.parent
    elif launcher_dir.name == "tools":
        project_root = launcher_dir.parent
    else:
        raise SystemExit("Unsupported MCP launcher location")
    source_root = project_root / "src"
    package_root = source_root / "nx_sketch_mcp"
    if not (package_root / "__init__.py").is_file() or not (package_root / "server.py").is_file():
        raise SystemExit(f"MCP server package missing from selected source directory: {source_root}")
    sys.path.insert(0, str(source_root))

    from nx_sketch_mcp.server import main as server_main

    return server_main()


if __name__ == "__main__":
    raise SystemExit(main())

