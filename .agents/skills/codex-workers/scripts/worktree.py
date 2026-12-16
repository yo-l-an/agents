"""Runs the shared worktree.py in this repo's .agents/shared, with the same arguments: see its docstring.

The skill folder is often a link, so the shared folder is found from this file's real path.
"""
import runpy
import sys
from pathlib import Path

shared_script = Path(__file__).resolve().parents[3] / "shared" / "worktree.py"
sys.argv[0] = str(shared_script)
runpy.run_path(str(shared_script), run_name="__main__")
