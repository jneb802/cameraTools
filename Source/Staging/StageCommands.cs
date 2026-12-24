using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>ct_stage: place, hold, walk, face, attack and release creatures and the player, by hand or from a scene file.</summary>
    internal static class StageCommands
    {
        public static readonly string[] Reference =
        {
            "ct_stage run <scene> [record=<name>] [rate=30|60] - run BepInEx/config/cameraTools/scenes/<scene>.json: clear the area, place the actors, start each action on time (ACCEPTED; poll ct_stage status until state=idle).",
            "ct_stage route list | show <name> | plan <name> | status | doors <name> - walk routes in BepInEx/config/cameraTools/routes/<name>.json (stops with hold and look). plan finds the path a player-sized walker can take between the stops (through open doors, up stairs, round furniture) and writes it into the file (ACCEPTED; poll ct_stage route status). A walk with route=<name> follows the planned path and opens its doors; doors opens them now.",
            "ct_stage check <scene> - measure the scene without moving anyone: start places, and every 0.5 m of each walk route the ground slope, water and obstacles in the walking direction, and a wall where a route ends. pass=true when it found nothing.",
            "ct_stage stop - stop the scene (a recording it started is saved). ct_stage clear [radius] - remove staged creatures, free the player, and with a radius remove other creatures around the player.",
            "ct_stage status | log [lines] | list - scene state and every actor; what happened and when; the scene files.",
            "ct_stage room <id|clear|status|list> [move=true|false] [hide=true|false] [height=4500] - build a mod room (Valheim Endgame's rooms, such as uber_elder_rootbound) in this world 4,500 m up, move the player just inside it (the room's environment applies) and hide the player's model; clear removes it and returns the player. Actors can then be placed at room.boss, room.stand or room.origin. A scene file has \"room\": \"<id>\" or {id, move, hide, height}.",
            "ct_stage spawn <id> <prefab> <x> <y|ground> <z>|room.boss [facing=deg] [toward=<actor|marker|x,z>] [level=n] [health=n] [state=hold|sleep|free] - a held creature at a point.",
            "ct_stage take <id> <creature name> [radius=40] - stage the nearest creature of that name. ct_stage remove <id> - despawn a staged creature or fake player, or free the player.",
            "ct_stage spawn <id> Player <x> <y|ground> <z> [facing=deg|toward=..] [gear=item,item] [sheathed=true] [body=male|female] [hair=HairN|none] [beard=BeardN|none] [skin=0-1] [hair_tone=0-1] [hair_shade=0-1]",
            "  - a fake player: the player model and animations, dressed by item names, with no network object. It is never saved, creatures and wards ignore it,",
            "    and it is gone after ct_stage clear, logout or a world reload. Recordings and renders show it. Unset look values come from the id. A scene actor writes the look keys in \"look\": {...}.",
            "    Indoors give places as x,y,z with the floor height (it settles on the floor within 1 m): an x,z point snaps to the highest surface, which can be the roof.",
            "  A fake player can: hold, place, face, walk (loop=circle|back repeats it), sit [at=<near point>] (the nearest free chair, bench or throne within 3 m),",
            "  craft [at=<near point>] [item=<tool>|none] (the nearest crafting station within 5 m: it steps up, faces it and plays the station's animation;",
            "    at a workbench, forge or other hammering station it holds a Hammer unless item= says otherwise), emote emote=<name> [loop=true],",
            "  light [at=<near point>] [count=2] [gap=1.1] (the nearest fire within 5 m; from within 3.5 m it steps up to the fire's edge, reaches in count times, then the fire lights;",
            "    a scene puts that fire out when it starts, so it is dark until lit; replays and renders show the change),",
            "  open [at=<near point>] (the nearest door within 2.5 m, both leaves of a double gate: from within 2.5 m it faces it and it opens away from it half a second later; the action ends as it opens,",
            "    so a walk out can follow with after=; a scene closes that door when it starts; replays and renders show the door move;",
            "    with no door near and a chest within 2.5 m of at= it opens that chest (the one nearest at=, so its height picks one chest of a stack), holds it open hold=2.5 s and shuts it),",
            "  work [item=<tool>] [points=..] [count=3] [gap=1.4] [toward=..] [loop=back|circle] (swings the right hand's tool, such as Hoe, Cultivator, Hammer,",
            "    PickaxeIron or AxeBronze, with its own use animation: in place, or count swings at each point before it walks to the next),",
            "  anim clip=<clip> [at=<near point>] [facing=deg|toward=..] [speed=1] [fade=0.3] [root=true] [prop=<prefab>|none] (an outside clip, ct_anim: its fit in animations/fits.json sits it on the nearest free seat, leans it on the wall behind, or stands it at the point, and puts its prop in the hands),",
            "  equip|unequip item=<name>, sheathe, draw. Emotes: " + string.Join(", ", FigureEmotes.Names) + ".",
            "  Fights: attack|press against=<creature> [count=n] [gap=s after each hit] [value=<damage per hit>] [secondary=true] [item=<weapon>] (runs in at pace=run|sprint until in reach,",
            "    swings the held weapon's chain; each clip's hit frame deals the weapon's damage to the creature), block|parry against=<creature> [until=<event>] [hold=s]",
            "    (shield up until the creature's next hit frame, or until=<event>; it plays the block clip, and a parry staggers the creature), dodge side=left|right|back|forward [metres=3.2] [against=..].",
            "  Groups: ct_stage do a,b,c emote emote=laugh loop=true [stagger=0.2], or \"actors\": [\"a\", \"b\", \"c\"] in a scene action: each starts stagger s after the one before.",
            "ct_stage save <scene> [replace=true] - write every fake player (look, gear, place, and its walk, seat, station, emote or clip) to scenes/<scene>.json, a scene that does not clear the area.",
            "ct_stage do <id|player> <hold|walk|face|attack|press|block|parry|dodge|step|backstep|strafe|circle|release|wake|sleep|place|equip|unequip|health> [key=value ...] - one action now.",
            "  Keys: points=x,z;x,y,z path=<marker> route=<route file> to=<actor|marker|x,z> stop=m pace=walk|run|sprint then=hold|release toward=<actor|marker|x,z> facing=deg attacks=name,name gap=s count=n",
            "  hold=s (attack button) secondary=true hunt=true|false target=<actor> at=x,y,z item=<prefab> value=<health> until=<event> side=left|right|back|forward metres=m degrees=n against=<actor> after=<label or event> delay=s.",
            "  Fights: a scene actor with opponent=<id> [distance=m] faces its opponent and keeps its distance between moves. press: attack while walking in. block until=<event> (no fixed hold).",
            "  parry: the player raises the shield just before the hit the move table predicts for the opponent's attack (a parry staggers the attacker). dodge side=..: a roll.",
            "  step|backstep|strafe side=..|circle side=.. degrees=n: footwork around the opponent (a creature turns and walks; the Charred have no strafe clip).",
            "  Events: after=<actor or label>.<windup|hit|blocked|parried|staggered|recovered|arrived|in_range|died|done>; each one is in ct_stage log and the take's stage events.",
            "ct_stage attacks <id|prefab> - the attack names a creature can be told to use.",
            "ct_stage guide mark <id> at=<actor|marker|x,z> [radius=0.8] [toward=..|facing=deg] [label=text_with_underscores] [state=active|next|off] [trigger=enter|leave|stop] [on=<label>] - a spot to stand on.",
            "ct_stage guide ring <id> around=<actor|marker|x,z> radius=<m> [toward=..|facing=deg] [arc=70] [label=..] [state=..] [trigger=enter|leave|stop] [on=<label>] - where to stop, at a distance around an actor.",
            "ct_stage guide path <id> points=x,z;x,z;... | path=<marker> [label=..] [state=..] - a route to walk. ct_stage guide state <id> <active|next|off> | arm <id> | remove <id> | clear | list.",
            "  Guides show only on the live screen (never recorded, never in replays or renders). A trigger records its label; ct_stage do ... after=<label> [delay=s] waits for it."
        };

        internal static void Register()
        {
            new Terminal.ConsoleCommand("ct_stage", "Stage creatures, fake players and the player: ct_stage <run|stop|clear|status|log|list|save|room|spawn|take|remove|do|attacks|guide> ...", args =>
            {
                try
                {
                    foreach (string line in Run(args).Split('\n')) args.Context.AddString(line);
                }
                catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
            }, isCheat: false);
        }

        private static string? _planResult;
        private static string _planning = "";

        private static string Route(Terminal.ConsoleEventArgs args)
        {
            const string usage = "ct_stage route list | show <name> | plan <name> | status | doors <name>";
            string mode = args.Length > 2 ? args[2].ToLowerInvariant() : "list";
            switch (mode)
            {
                case "list":
                {
                    string[] names = StageRoute.List();
                    return $"OK: {names.Length} routes in {StageRoute.Directory}" + string.Concat(names.Select(n => "\n" + n));
                }
                case "show":
                    return "OK: " + StageRoute.Load(CommandText.Arg(args, 3, usage)).Describe();
                case "doors":
                {
                    StageRoute route = StageRoute.Load(CommandText.Arg(args, 3, usage));
                    return $"OK: route={route.Name} opened={route.OpenRouteDoors()}";
                }
                case "plan":
                {
                    if (_planning.Length > 0) throw new InvalidOperationException($"Route {_planning} is still being planned; poll ct_stage route status");
                    StageRoute route = StageRoute.Load(CommandText.Arg(args, 3, usage));
                    _planning = route.Name;
                    _planResult = null;
                    Runner.StartCoroutine(route.Plan(result =>
                    {
                        _planResult = result;
                        _planning = "";
                    }));
                    return $"ACCEPTED: planning route={route.Name} stops={route.Stops.Count}; poll ct_stage route status";
                }
                case "status":
                    return _planning.Length > 0 ? $"PENDING: planning route={_planning}" : _planResult ?? "OK: no route planned in this session";
                default:
                    throw new ArgumentException(usage);
            }
        }

        private static StageRunner Runner => StageRunner.Instance ?? throw new InvalidOperationException("The stage runner is not loaded");

        private static string Run(Terminal.ConsoleEventArgs args)
        {
            string mode = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
            switch (mode)
            {
                case "run":
                {
                    string name = CommandText.Arg(args, 2, "ct_stage run <scene> [record=<name>] [rate=30|60]");
                    Dictionary<string, string> options = Options(args, 3);
                    int? rate = options.TryGetValue("rate", out string r) ? (int)CommandText.Number(r, 30, 60, "rate") : null;
                    return Runner.Run(StageScene.Load(name), options.TryGetValue("record", out string record) ? record : null, rate);
                }
                case "stop":
                    return "OK: " + Runner.Stop("stopped by command");
                case "check":
                    return StageCheck.Run(StageScene.Load(CommandText.Arg(args, 2, "ct_stage check <scene>")));
                case "room":
                    return "OK: " + Room(args);
                case "clear":
                {
                    string room = StageRoom.Active ? " and the room" : "";
                    int removed = Runner.RemoveAll();
                    int cleared = 0;
                    if (args.Length > 2 && Player.m_localPlayer != null)
                        cleared = StageRunner.ClearArea(Player.m_localPlayer.transform.position, CommandText.Number(args[2], 1, 500, "radius"), drops: true);
                    int guides = StageGuides.Instance?.Clear() ?? 0;
                    return $"OK: removed {removed} staged actors and fake players{room}, {cleared} other creatures and {guides} guides";
                }
                case "status":
                    return "OK: " + Runner.StatusLine() + " " + StageRoom.Status() + string.Concat(Runner.Actors.Where(a => a != null).Select(a => "\n" + a.StatusLine()))
                           + string.Concat(Runner.Figures.Select(f => "\n" + f.StatusLine()))
                           + string.Concat((StageGuides.Instance?.All ?? Enumerable.Empty<StageGuide>()).Select(g => "\n" + g.Describe()));
                case "guide":
                    return "OK: " + Guide(args);
                case "route":
                    return Route(args);
                case "log":
                {
                    int lines = args.Length > 2 ? (int)CommandText.Number(args[2], 1, 400, "lines") : 60;
                    return "OK: " + Runner.StatusLine() + string.Concat(Runner.LogLines(lines).Select(l => "\n" + l));
                }
                case "save":
                {
                    Dictionary<string, string> options = Options(args, 3);
                    return "OK: " + Runner.SaveFigures(CommandText.Arg(args, 2, "ct_stage save <scene> [replace=true]"),
                        options.TryGetValue("replace", out string replace) && bool.Parse(replace));
                }
                case "list":
                {
                    if (!Directory.Exists(StageScene.Directory)) return $"OK: no scenes in {StageScene.Directory}";
                    string[] files = Directory.GetFiles(StageScene.Directory, "*.json").Select(Path.GetFileNameWithoutExtension).OrderBy(n => n).ToArray()!;
                    return $"OK: {files.Length} scenes in {StageScene.Directory}" + string.Concat(files.Select(f => "\n" + f));
                }
                case "spawn":
                {
                    const string usage = "ct_stage spawn <id> <prefab> <x> <y|ground> <z> [key=value ...]";
                    bool inRoom = args.Length > 4 && StageRoom.IsRoomName(args[4]);
                    JObject json = OptionsJson(args, inRoom ? 5 : 7);
                    json["id"] = CommandText.Arg(args, 2, usage);
                    json["prefab"] = CommandText.Arg(args, 3, usage);
                    if (inRoom) json["at"] = args[4];
                    else json["at"] = new JArray(
                        CommandText.Number(CommandText.Arg(args, 4, usage), -30000, 30000, "x"),
                        IsGround(CommandText.Arg(args, 5, usage)) ? JValue.CreateNull() : new JValue(CommandText.Number(args[5], -1000, 10000, "y")),
                        CommandText.Number(CommandText.Arg(args, 6, usage), -30000, 30000, "z"));
                    IStageActor actor = Runner.Create(StageActorSpec.Parse(json));
                    return "OK: " + actor.StatusLine();
                }
                case "take":
                {
                    const string usage = "ct_stage take <id> <creature name> [radius=40]";
                    JObject json = OptionsJson(args, 4);
                    json["id"] = CommandText.Arg(args, 2, usage);
                    json["take"] = CommandText.Arg(args, 3, usage);
                    IStageActor actor = Runner.Create(StageActorSpec.Parse(json));
                    return "OK: " + actor.StatusLine();
                }
                case "remove":
                {
                    IStageActor actor = Runner.AnyActor(CommandText.Arg(args, 2, "ct_stage remove <id>"));
                    Runner.Remove(actor);
                    return $"OK: removed {actor.Id}";
                }
                case "do":
                {
                    const string usage = "ct_stage do <id[,id...]> <action> [key=value ...]";
                    JObject json = OptionsJson(args, 4);
                    json["actor"] = CommandText.Arg(args, 2, usage);
                    json["do"] = CommandText.Arg(args, 3, usage);
                    List<StageAction> group = StageAction.ParseGroup(json);
                    foreach (StageAction member in group) Runner.AnyActor(member.Actor);
                    List<string> lines = new();
                    foreach (StageAction action in group)
                    {
                        // A group's later members wait their stagger: they are queued on the scene clock like timed scene actions.
                        if (action.After.Length > 0 || action.T is > 0f)
                        {
                            // QueueTimed turns T into scene time, so read the wait first.
                            float wait = action.After.Length > 0 ? 0f : action.T ?? 0f;
                            string text = $"queued {action.Describe()}{(action.After.Length > 0 ? $" after '{action.After}'" : "")}{(action.Delay > 0f ? $" + {action.Delay.ToString("F1", CultureInfo.InvariantCulture)} s" : "")}{(wait > 0f ? $" in {wait.ToString("F1", CultureInfo.InvariantCulture)} s" : "")}";
                            if (action.After.Length > 0) Runner.Queue(action);
                            else Runner.QueueTimed(action);
                            lines.Add(text);
                            continue;
                        }
                        Runner.Apply(action);
                        lines.Add($"{action.Describe()}; " + Runner.AnyActor(action.Actor).StatusLine());
                    }
                    return "OK: " + string.Join("\n", lines);
                }
                case "attacks":
                    return "OK: " + Attacks(CommandText.Arg(args, 2, "ct_stage attacks <id|prefab>"));
                default:
                    throw new ArgumentException("Use run, stop, clear, status, log, list, room, spawn, take, remove, do or attacks");
            }
        }

        private static string Room(Terminal.ConsoleEventArgs args)
        {
            const string usage = "ct_stage room <id|clear|status|list> [move=true|false] [hide=true|false] [height=4500]";
            string id = CommandText.Arg(args, 2, usage);
            switch (id.ToLowerInvariant())
            {
                case "clear":
                    return StageRoom.Clear() ? "room removed, player returned" : "no room";
                case "status":
                    return StageRoom.Status();
                case "list":
                    return $"{StageRoom.RoomIds.Length} rooms: {string.Join(", ", StageRoom.RoomIds)}";
                default:
                    Dictionary<string, string> options = Options(args, 3);
                    return StageRoom.Build(id,
                        !options.TryGetValue("move", out string move) || bool.Parse(move),
                        !options.TryGetValue("hide", out string hide) || bool.Parse(hide),
                        options.TryGetValue("height", out string height) ? CommandText.Number(height, 100, 10000, "height") : StageRoom.DefaultHeight);
            }
        }

        private static string Attacks(string idOrPrefab)
        {
            List<ItemDrop.ItemData> items = new();
            string name = idOrPrefab;
            Character? live = StageRunner.FindActorCharacter(idOrPrefab);
            if (live is Humanoid humanoid)
            {
                items.AddRange(humanoid.GetInventory().GetAllItems().Where(i => i.IsWeapon()));
                name = $"{idOrPrefab} ({Utils.GetPrefabName(live.gameObject)})";
            }
            else
            {
                Humanoid prefab = StageRunner.FindPrefab(idOrPrefab).GetComponent<Humanoid>() ?? throw new ArgumentException($"{idOrPrefab} is not a humanoid creature; it has no attack list");
                IEnumerable<GameObject> sources = (prefab.m_defaultItems ?? Array.Empty<GameObject>())
                    .Concat(prefab.m_randomWeapon ?? Array.Empty<GameObject>())
                    .Concat((prefab.m_randomSets ?? Array.Empty<Humanoid.ItemSet>()).SelectMany(s => s.m_items ?? Array.Empty<GameObject>()));
                foreach (GameObject source in sources)
                {
                    ItemDrop drop = source != null ? source.GetComponent<ItemDrop>() : null!;
                    if (drop == null || !drop.m_itemData.IsWeapon()) continue;
                    ItemDrop.ItemData copy = drop.m_itemData.Clone();
                    copy.m_dropPrefab = source;
                    items.Add(copy);
                }
            }
            CultureInfo ci = CultureInfo.InvariantCulture;
            IEnumerable<string> lines = items.Select(i =>
                $"\nattack {(i.m_dropPrefab != null ? i.m_dropPrefab.name : i.m_shared.m_name)} animation={i.m_shared.m_attack.m_attackAnimation} " +
                $"range={i.m_shared.m_aiAttackRange.ToString("F1", ci)} interval={i.m_shared.m_aiAttackInterval.ToString("F1", ci)}");
            return $"{items.Count} attacks for {name}" + string.Concat(lines.Distinct());
        }

        private static string Guide(Terminal.ConsoleEventArgs args)
        {
            StageGuides guides = StageGuides.Instance ?? throw new InvalidOperationException("Guides are not loaded");
            string mode = CommandText.Arg(args, 2, "ct_stage guide <mark|ring|path|state|arm|remove|clear|list> ...").ToLowerInvariant();
            switch (mode)
            {
                case "mark":
                case "ring":
                case "path":
                {
                    JObject json = OptionsJson(args, 4);
                    json["id"] = CommandText.Arg(args, 3, $"ct_stage guide {mode} <id> [key=value ...]");
                    json["kind"] = mode;
                    return guides.Set(StageGuide.Parse(json)).Describe();
                }
                case "state":
                {
                    string id = CommandText.Arg(args, 3, "ct_stage guide state <id> <active|next|off>");
                    guides.SetState(id, StageGuide.ParseState(CommandText.Arg(args, 4, "ct_stage guide state <id> <active|next|off>")));
                    return guides.Get(id).Describe();
                }
                case "arm":
                {
                    StageGuide guide = guides.Get(CommandText.Arg(args, 3, "ct_stage guide arm <id>"));
                    StageGuides.Rearm(guide);
                    return guide.Describe();
                }
                case "remove":
                {
                    string id = CommandText.Arg(args, 3, "ct_stage guide remove <id>");
                    return guides.Remove(id) ? $"removed guide {id}" : throw new ArgumentException($"No guide '{id}'");
                }
                case "clear":
                    return $"removed {guides.Clear()} guides";
                case "list":
                {
                    List<StageGuide> all = guides.All.ToList();
                    return $"{all.Count} guides" + string.Concat(all.Select(g => "\n" + g.Describe()));
                }
                default:
                    throw new ArgumentException("Use mark, ring, path, state, arm, remove, clear or list");
            }
        }

        private static bool IsGround(string value) => value.Equals("ground", StringComparison.OrdinalIgnoreCase) || value.Equals("g", StringComparison.OrdinalIgnoreCase);

        private static Dictionary<string, string> Options(Terminal.ConsoleEventArgs args, int from)
        {
            Dictionary<string, string> options = new(StringComparer.OrdinalIgnoreCase);
            for (int i = from; i < args.Length; i++)
            {
                int equals = args[i].IndexOf('=');
                if (equals <= 0) throw new ArgumentException($"Options are key=value, not '{args[i]}'");
                options[args[i].Substring(0, equals)] = args[i].Substring(equals + 1);
            }
            return options;
        }

        /// <summary>key=value options in the scene file's form: points and comma lists of numbers become arrays.</summary>
        private static JObject OptionsJson(Terminal.ConsoleEventArgs args, int from)
        {
            JObject json = new();
            foreach (KeyValuePair<string, string> option in Options(args, from))
            {
                string key = option.Key.ToLowerInvariant();
                string value = option.Value;
                if (key == "points")
                    json[key] = new JArray(value.Split(';').Where(p => p.Length > 0).Select(p => (JToken)Point(p)));
                else if ((key == "at" || key == "toward" || key == "target" || key == "to" || key == "around") && value.Contains(','))
                    json[key] = Point(value);
                else if (key == "attacks" || key == "label" || key == "on" || key == "after")
                    json[key] = value;
                else if (bool.TryParse(value, out bool flag))
                    json[key] = flag;
                else if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number))
                    json[key] = number;
                else
                    json[key] = value;
            }
            return json;
        }

        private static JArray Point(string text) =>
            new(text.Split(',').Select(v => IsGround(v.Trim()) ? JValue.CreateNull() : new JValue(CommandText.Number(v.Trim(), -30000, 30000, "coordinate"))).Cast<object>().ToArray());
    }
}
