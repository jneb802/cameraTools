"""Integration test. Open a replay over loaded terrain, then pass the CLI wrapper,
its local shots directory, x, ground y and z. The wrapper takes one console command.
"""
import json
from pathlib import Path
import subprocess
import sys
import tempfile


def test_path(command, shots, x, y, z):
    with tempfile.TemporaryDirectory(dir=shots) as folder:
        path = Path(folder) / "ridge.json"

        def run(heights):
            keys = [dict(t=i / 30, position=[x, y + height, z],
                         lookAt=[x, y + height, z + 3], ease="linear", fov=50)
                    for i, height in enumerate(heights)]
            shot = dict(name="ridge", start=0, end=0.1, camera=keys)
            path.write_text(json.dumps(shot))
            name = path.relative_to(shots).with_suffix("").as_posix()
            subprocess.run([command, f"ct_shot check {name} 0.5625"], check=True)
            issues = json.loads(path.with_suffix(".check.json").read_text())["issues"]
            return [issue["frame"] for issue in issues if issue["type"] == "below_ground"]

        assert run([4, 4, 4, 4]) == []
        # All four keys clear the floor. Catmull-Rom dips below it only at frame 3.
        assert run([12, 1, 1, 12]) == [3]
        assert run([1, 0.2, 0.2, 1]) == [2, 3, 4]


if __name__ == "__main__":
    test_path(sys.argv[1], Path(sys.argv[2]), *map(float, sys.argv[3:]))
