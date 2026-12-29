"""Exercise the catalog builder's dotnet run command after a Debug server build."""

import argparse
from pathlib import Path
import sqlite3
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--artifacts-path", help="Use the same artifacts path as dotnet build.")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    scratch = root / "artifacts" / "test-data"
    scratch.mkdir(parents=True, exist_ok=True)
    command = ["dotnet", "run", "--no-build", "--project", str(root / "src/Eden.Server")]
    if args.artifacts_path:
        command.extend(["--artifacts-path", args.artifacts_path])
    with tempfile.TemporaryDirectory(dir=scratch) as directory:
        candidate = Path(directory) / "catalog.sqlite"
        subprocess.run([*command, "--", "--create-catalog", str(candidate)], cwd=root, check=True)
        database = sqlite3.connect(candidate.as_uri() + "?mode=ro", uri=True)
        try:
            if not database.execute("SELECT 1 FROM sqlite_master WHERE type = 'table' LIMIT 1").fetchone():
                raise RuntimeError("The server created no catalog tables.")
        finally:
            database.close()


if __name__ == "__main__":
    main()
