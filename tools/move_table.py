#!/usr/bin/env -S uv run --quiet --script
# /// script
# requires-python = ">=3.10"
# dependencies = ["pyyaml>=6"]
# ///
"""Build the move table: one JSON file per creature and per player weapon, read from the Valheim Unity rip.

Each file lists the character's attacks and moves with the clip that plays, its length, its animation events (Hit,
TrailOn, TrailOff, Chain, Speed and others) and the attack's reach. Times are real seconds from the moment the game
starts the move: the animator state's speed and every Speed event in the clip (CharacterAnimEvent.Speed) are applied.

cameraTools embeds the files (Data/moves) and uses them at run time (ct_stage parry, in_range). Odin's plan.py reads
the same files to check range and timing before a take.

Usage:
  move_table.py [--rip <Assets folder>] [--out Data/moves]   write every file in TARGETS
  move_table.py --print Charred_Melee                         print one character's table without writing
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys
from pathlib import Path

import yaml

DEFAULT_RIP = Path("~/Develop/valheimRipCombatArms/valheimRipCombat/Assets").expanduser()
OUT = Path(__file__).resolve().parents[1] / "Data" / "moves"
SCHEMA = 1
# What the table holds. A creature row reads the prefab's default items; a player row names the weapon and the shield.
TARGETS = [
    {"character": "Charred_Melee"},
    {"character": "Charred_Archer"},
    {"character": "Player", "weapon": "SwordNiedhogg", "shield": "ShieldFlametal"},
]
# Moves that are not attacks: the animator trigger or bool, or a locomotion blend child, that plays them.
MOVE_TRIGGERS = {"stagger": "stagger", "dodge": "dodge", "block": "block"}
# Animation events that make an attack hit (CharacterAnimEvent.Hit and OnAttackTrigger both call Attack.OnAttackTrigger).
HIT_EVENTS = {"Hit", "OnAttackTrigger"}
DOC = re.compile(r"^--- !u!(\d+) &(-?\d+)[^\n]*\n", re.M)
REF = re.compile(r"\{fileID: (-?\d+)(?:, guid: ([0-9a-f]{32}))?")


class Rip:
    """The rip's Assets folder: files by guid and by name, and parsed Unity YAML documents."""

    def __init__(self, root: Path):
        self.root = root
        self.by_guid: dict[str, Path] = {}
        self.by_name: dict[str, list[Path]] = {}
        for folder, _, files in os.walk(root):
            for name in files:
                if not name.endswith(".meta"):
                    continue
                path = Path(folder) / name
                with open(path, errors="replace") as handle:
                    head = handle.read(300)
                found = re.search(r"guid: ([0-9a-f]{32})", head)
                if found:
                    asset = path.with_suffix("")
                    self.by_guid[found.group(1)] = asset
                    self.by_name.setdefault(asset.name, []).append(asset)
        self._docs: dict[Path, dict[str, tuple[int, str]]] = {}

    def docs(self, path: Path) -> dict[str, tuple[int, str]]:
        """fileID -> (class id, YAML body) for every document in a Unity YAML file."""
        if path not in self._docs:
            text = path.read_text(errors="replace")
            heads = list(DOC.finditer(text))
            self._docs[path] = {
                h.group(2): (int(h.group(1)), text[h.end(): heads[i + 1].start() if i + 1 < len(heads) else len(text)])
                for i, h in enumerate(heads)
            }
        return self._docs[path]

    def load(self, path: Path, file_id: str) -> dict:
        _, body = self.docs(path)[file_id]
        return next(iter((yaml.safe_load(body) or {}).values()))

    def find(self, name: str) -> Path:
        found = self.by_name.get(name) or []
        if not found:
            raise SystemExit(f"{name} is not in the rip at {self.root}")
        return found[0]

    def ref(self, here: Path, value: dict) -> tuple[Path, str] | None:
        """A serialized reference: (file, fileID), or None for an empty one."""
        if not value or not value.get("fileID"):
            return None
        guid = value.get("guid")
        return (self.by_guid[guid] if guid else here), str(value["fileID"])


def component(rip: Rip, prefab: Path, key: str) -> dict:
    """The first MonoBehaviour in the prefab that has the field 'key'."""
    for file_id, (cls, body) in rip.docs(prefab).items():
        if cls == 114 and re.search(rf"^  {key}:", body, re.M):
            return rip.load(prefab, file_id)
    raise SystemExit(f"{prefab.name} has no component with {key}")


def controller_of(rip: Rip, prefab: Path) -> Path:
    for _, (cls, body) in rip.docs(prefab).items():
        if cls == 95:
            found = re.search(r"m_Controller: \{fileID: \d+, guid: ([0-9a-f]{32})", body)
            if found:
                return rip.by_guid[found.group(1)]
    raise SystemExit(f"{prefab.name} has no Animator controller")


class Clip:
    def __init__(self, rip: Rip, path: Path):
        text = path.read_text(errors="replace")
        self.name = re.search(r"m_Name: (.*)", text).group(1).strip()
        start = float(re.search(r"m_StartTime: ([\d.eE+-]+)", text).group(1))
        stop = float(re.search(r"m_StopTime: ([\d.eE+-]+)", text).group(1))
        self.length = stop - start
        self.events = []
        events = text.split("m_Events:", 1)[1] if "m_Events:" in text else ""
        for block in re.split(r"\n  - time: ", "\n" + events.strip())[1:]:
            t = float(block.split("\n", 1)[0])
            name = re.search(r"functionName: (.*)", block).group(1).strip()
            data = re.search(r"data: (.*)", block)
            number = re.search(r"floatParameter: ([\d.eE+-]+)", block)
            self.events.append({"name": name, "clip": round(t, 4), "data": (data.group(1).strip() if data else ""),
                                "float": float(number.group(1)) if number else 0.0})

    def timeline(self, state_speed: float) -> tuple[float, list[dict]]:
        """Real seconds of the clip and its events, with the state speed and every Speed event applied."""
        speed, last_clip, real = state_speed or 1.0, 0.0, 0.0
        out = []
        for event in sorted(self.events, key=lambda e: e["clip"]):
            real += (event["clip"] - last_clip) / speed
            last_clip = event["clip"]
            row = {"name": event["name"], "t": round(real, 3)}
            if event["name"] == "Speed":
                speed = max(event["float"], 1e-4) * (state_speed or 1.0)
                row["speed"] = event["float"]
            elif event["data"]:
                row["data"] = event["data"]
            out.append(row)
        real += (self.length - last_clip) / speed
        return round(real, 3), out


class Controller:
    """States of an Animator controller, how each is entered (trigger, bool) and the clips they play."""

    def __init__(self, rip: Rip, path: Path):
        self.name = path.stem
        # An override controller (the Charred archer's) plays its base controller's states with some clips replaced.
        self.overrides: dict[Path, Path] = {}
        for file_id, (cls, _) in rip.docs(path).items():
            if cls == 221:
                override = rip.load(path, file_id)
                for pair in override.get("m_Clips") or []:
                    original, replaced = rip.ref(path, pair.get("m_OriginalClip") or {}), rip.ref(path, pair.get("m_OverrideClip") or {})
                    if original and replaced:
                        self.overrides[original[0]] = replaced[0]
                path = rip.ref(path, override["m_Controller"])[0]
        self.rip, self.path = rip, path
        self.params = {}
        self.states: dict[str, dict] = {}  # fileID -> {name, speed, motion}
        self.entries: dict[str, list[dict]] = {}  # trigger/bool name -> [{state, duration, offset}]
        for file_id, (cls, body) in rip.docs(path).items():
            if cls == 91:
                for p in rip.load(path, file_id).get("m_AnimatorParameters") or []:
                    self.params[p["m_Name"]] = p["m_Type"]
            elif cls == 1102:
                state = rip.load(path, file_id)
                self.states[file_id] = {"name": state["m_Name"], "speed": float(state.get("m_Speed", 1)),
                                        "motion": state.get("m_Motion") or {}, "transitions": state.get("m_Transitions") or []}
        for file_id, (cls, _) in rip.docs(path).items():
            if cls == 1101:
                transition = rip.load(path, file_id)
                target = str((transition.get("m_DstState") or {}).get("fileID", 0))
                if target not in self.states:
                    continue
                for condition in transition.get("m_Conditions") or []:
                    name = condition.get("m_ConditionEvent")
                    if name in self.params and self.params[name] in (4, 9) and condition.get("m_ConditionMode") in (1, None):
                        self.entries.setdefault(name, []).append({
                            "state": target, "duration": float(transition.get("m_TransitionDuration", 0)),
                            "fixed": bool(transition.get("m_HasFixedDuration", 1)), "offset": float(transition.get("m_TransitionOffset", 0))})

    def clips(self, motion: dict, path: tuple = ()) -> list[tuple[Clip, tuple]]:
        """The clips a motion plays, each with its place in the blend trees above it: one (parameters, threshold,
        position) per tree. The player's locomotion picks a tree by statef, the item's m_animationState."""
        found = self.rip.ref(self.path, motion)
        if found is None:
            return []
        file, file_id = found
        if file.suffix == ".anim":
            return [(Clip(self.rip, self.overrides.get(file, file)), path)]
        if file.suffix.lower() == ".fbx" or file_id not in self.rip.docs(file):
            return []
        tree = self.rip.load(file, file_id)
        blend = (tree.get("m_BlendParameter"), tree.get("m_BlendParameterY"))
        out = []
        for child in tree.get("m_Childs") or []:
            out += self.clips(child.get("m_Motion") or {}, path + ((blend, child.get("m_Threshold"), child.get("m_Position") or {}),))
        return out

    def entered_by(self, trigger: str) -> list[dict]:
        return self.entries.get(trigger, [])

    def row(self, trigger: str) -> dict | None:
        """The states a trigger plays, as a table row: clip, length, events, speed, blend in. A state that leaves by
        exit time with no condition (the archer's draw, aim, then shot) is followed, and its time added."""
        for entry in self.entered_by(trigger):
            state, offset, events, names, clips = self.states[entry["state"]], 0.0, [], [], []
            for _ in range(4):
                found = self.clips(state["motion"])
                if not found:
                    break
                clip = found[0][0]
                length, timeline = clip.timeline(state["speed"])
                names.append(state["name"])
                clips.append(clip.name)
                events += [{**e, "t": round(e["t"] + offset, 3)} for e in timeline]
                follow = self.exit(state)
                if any(e["name"] in HIT_EVENTS for e in timeline) or follow is None or follow[0]["name"] == "Movement":
                    offset += length
                    break
                offset += length * follow[1]
                state = follow[0]
            if not names:
                continue
            first = self.clips(self.states[entry["state"]]["motion"])[0][0]
            return {"trigger": trigger, "state": " > ".join(names), "clip": " > ".join(clips), "clipLength": round(first.length, 3),
                    "stateSpeed": self.states[entry["state"]]["speed"], "length": round(offset, 3),
                    "blendIn": round(entry["duration"], 3), "events": events}
        return None

    def exit(self, state: dict) -> tuple[dict, float] | None:
        """The state this one moves to by exit time with no condition, and the exit time (a fraction of the clip)."""
        for ref in state["transitions"]:
            found = self.rip.ref(self.path, ref)
            transition = self.rip.load(*found) if found else {}
            target = self.states.get(str((transition.get("m_DstState") or {}).get("fileID", 0)))
            if target and transition.get("m_HasExitTime") and not transition.get("m_Conditions"):
                return target, float(transition.get("m_ExitTime", 1))
        return None


def attack_row(control: Controller, item_name: str, attack: dict, chain_level: int | None, shared: dict) -> dict | None:
    trigger = attack.get("m_attackAnimation") or ""
    if not trigger:
        return None
    key = f"{trigger}{chain_level}" if chain_level is not None else trigger
    row = control.row(key)
    if row is None:
        return {"item": item_name, "trigger": key, "missing": f"no state in {control.name} is entered by {key}"}
    hits = [e["t"] for e in row["events"] if e["name"] in HIT_EVENTS]
    out = {"item": item_name, **row, "hit": hits[0] if hits else None, "hits": hits,
           "reach": attack.get("m_attackRange"), "height": attack.get("m_attackHeight"), "angle": attack.get("m_attackAngle"),
           "rayWidth": attack.get("m_attackRayWidth"), "attackType": attack.get("m_attackType"),
           "projectile": bool((attack.get("m_attackProjectile") or {}).get("fileID")),
           "moveSpeedFactor": attack.get("m_speedFactor"), "turnSpeedFactor": attack.get("m_speedFactorRotation"),
           "aiRange": shared.get("m_aiAttackRange"), "aiRangeMin": shared.get("m_aiAttackRangeMin"),
           "aiInterval": shared.get("m_aiAttackInterval")}
    chains = [e["t"] for e in row["events"] if e["name"] == "Chain"]
    if chains:
        out["chain"] = chains[0]
    return out


def item(rip: Rip, path: Path) -> dict:
    return component(rip, path, "m_itemData")["m_itemData"]


def creature(rip: Rip, name: str) -> dict:
    prefab = rip.find(f"{name}.prefab")
    humanoid = component(rip, prefab, "m_defaultItems")
    control = Controller(rip, controller_of(rip, prefab))
    attacks = []
    for ref in humanoid.get("m_defaultItems") or []:
        found = rip.ref(prefab, ref)
        if not found:
            continue
        data = item(rip, found[0])
        shared = data["m_shared"]
        for attack in (shared.get("m_attack") or {}, shared.get("m_secondaryAttack") or {}):
            row = attack_row(control, found[0].stem, attack, None, shared)
            if row:
                attacks.append(row)
    table = base(name, control, humanoid)
    table["attacks"] = attacks
    return table


def player(rip: Rip, weapon: str, shield: str | None) -> dict:
    prefab = rip.find("Player.prefab")
    humanoid = component(rip, prefab, "m_walkSpeed")
    control = Controller(rip, controller_of(rip, prefab))
    shared = item(rip, rip.find(f"{weapon}.prefab"))["m_shared"]
    attacks = []
    primary = shared.get("m_attack") or {}
    levels = int(primary.get("m_attackChainLevels") or 0)
    for level in range(levels) if levels > 1 else [None]:
        row = attack_row(control, weapon, primary, level, shared)
        if row:
            row["press"] = "primary"
            attacks.append(row)
    row = attack_row(control, weapon, shared.get("m_secondaryAttack") or {}, None, shared)
    if row:
        row["press"] = "secondary"
        attacks.append(row)
    state = shared.get("m_animationState")
    table = base("Player", control, humanoid, state)
    table["weapon"] = weapon
    table["attacks"] = attacks
    blocker = item(rip, rip.find(f"{shield}.prefab"))["m_shared"] if shield else shared
    table["shield"] = shield
    # Humanoid.BlockAttack: a parry (timed block) needs the block raised less than 0.25 s before the hit, and a
    # blocker with m_timedBlockBonus above 1; the attacker staggers when its m_staggerWhenBlocked is set.
    table["block"] = {"item": shield or weapon, "power": blocker.get("m_blockPower"), "parryBonus": blocker.get("m_timedBlockBonus"),
                      "parryWindow": 0.25, "raise": bool_row(control, "blocking", "Shield" if shield else None)}
    return table


def bool_row(control: Controller, name: str, state_word: str | None) -> dict | None:
    """A state entered while a bool is true (the player's blocking), preferring a state whose name has state_word."""
    entries = control.entered_by(name)
    named = [e for e in entries if state_word and state_word.lower() in control.states[e["state"]]["name"].lower()]
    if not entries:
        return None
    entry = min(named or entries, key=lambda e: e["duration"])
    return {"bool": name, "state": control.states[entry["state"]]["name"], "blendIn": round(entry["duration"], 3)}


def base(name: str, control: Controller, character: dict, animation_state: int | None = None) -> dict:
    moves = {}
    for move, trigger in MOVE_TRIGGERS.items():
        row = control.row(trigger)
        if row:
            moves[move] = row
    # Strafe and walk clips are children of the locomotion blend trees (forward_speed and sideway_speed).
    # A creature's controller may hold no strafe clip even when the rip folder has one (the Charred's are unused).
    strafes = {}
    for state in control.states.values():
        if state["name"] != "Movement":
            continue
        for clip, path in control.clips(state["motion"]):
            kinds = {params[0]: threshold for params, threshold, _ in path}
            if animation_state is not None and "statef" in kinds and kinds["statef"] != animation_state:
                continue
            for params, _, position in path:
                if "sideway_speed" in params and position.get("y", 0) == 0 and position.get("x"):
                    side = "left" if position["x"] < 0 else "right"
                    strafes.setdefault(side, []).append({"clip": clip.name, "length": round(clip.length, 3), "speed": abs(position["x"])})
    if strafes:
        moves["strafe"] = {side: [{"clip": name, "length": next(r["length"] for r in rows if r["clip"] == name),
                                   "speeds": sorted({r["speed"] for r in rows if r["clip"] == name})}
                                  for name in dict.fromkeys(r["clip"] for r in rows)] for side, rows in strafes.items()}
    return {
        "schemaVersion": SCHEMA, "character": name, "controller": control.name,
        "note": "Generated by tools/move_table.py from the Valheim Unity rip. Times are seconds from the moment the game starts the move.",
        "locomotion": {k: character.get(f"m_{k}") for k in ("walkSpeed", "speed", "runSpeed", "turnSpeed", "runTurnSpeed")}
        | {"staggerWhenBlocked": bool(character.get("m_staggerWhenBlocked", 1))},
        "moves": moves,
    }


def build(rip: Rip, target: dict) -> tuple[str, dict]:
    if target["character"] == "Player":
        return f"Player.{target['weapon']}.json", player(rip, target["weapon"], target.get("shield"))
    return f"{target['character']}.json", creature(rip, target["character"])


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--rip", default=str(DEFAULT_RIP))
    parser.add_argument("--out", default=str(OUT))
    parser.add_argument("--print", dest="show")
    args = parser.parse_args()
    rip = Rip(Path(args.rip).expanduser())
    out = Path(args.out)
    for target in TARGETS:
        if args.show and args.show not in (target["character"], target.get("weapon")):
            continue
        name, table = build(rip, target)
        text = json.dumps(table, indent=1) + "\n"
        if args.show:
            print(text)
            continue
        out.mkdir(parents=True, exist_ok=True)
        (out / name).write_text(text)
        missing = [a["trigger"] for a in table["attacks"] if a.get("missing")]
        print(f"OK: {out / name}: {len(table['attacks'])} attacks, moves {', '.join(table['moves'])}"
              + (f"; no state for {', '.join(missing)}" if missing else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
