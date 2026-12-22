"""Read redacted timing state or reserve writes on the disposable SQLite fixture."""

import json
from pathlib import Path
import sqlite3
import sys
import time


def main():
    path = Path(sys.argv[1]).resolve(strict=True)
    mode = sys.argv[2]
    writable = mode == "hold"
    uri = path.as_uri() + ("?mode=rw" if writable else "?mode=ro")
    with sqlite3.connect(uri, uri=True, timeout=8) as db:
        if mode == "queue":
            queued = db.execute("SELECT Id, QueuedAtUtc FROM Deployments").fetchall()
            targets = db.execute("SELECT TargetName, StartedAt FROM DeploymentTargetStatuses").fetchall()
            print(json.dumps({"queued": {key.lower(): value for key, value in queued}, "targets": dict(targets)}))
            return
        if mode == "hold":
            db.execute("BEGIN IMMEDIATE")
        states = [state for (state,) in db.execute(
            "SELECT State FROM DeploymentSteps WHERE upper(DeploymentId)=upper(?)", (sys.argv[3],)
        )]
        if mode == "step":
            print(json.dumps(states))
            return
        if not writable or states != ["Running"]:
            raise RuntimeError("Expected one unfinished journal step in the disposable fixture")
        signal, release = map(Path, sys.argv[4:])
        pending = signal.with_suffix(".tmp")
        pending.write_text("{}", encoding="utf-8")
        pending.replace(signal)
        deadline = time.monotonic() + 40
        while not release.exists() and time.monotonic() < deadline:
            time.sleep(0.05)
        if not release.exists():
            raise TimeoutError("The controller did not release the SQLite reservation")


if __name__ == "__main__":
    main()
