"""Compatibility launcher for clients registered to the original source path."""
from pathlib import Path
from runpy import run_path

if __name__ == "__main__":
    run_path(str(Path(__file__).resolve().parent / "runtime" / "mcp_stdio.py"), run_name="__main__")
