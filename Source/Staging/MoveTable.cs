using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;

namespace cameraTools.Staging
{
    /// <summary>
    /// The move table: clip lengths and animation event times per character, generated from the Valheim Unity rip by
    /// tools/move_table.py and embedded from Data/moves. ct_stage uses it to time a parry before the hit comes.
    /// </summary>
    internal static class MoveTable
    {
        private static Dictionary<string, JObject>? _tables;

        private static Dictionary<string, JObject> Tables
        {
            get
            {
                if (_tables != null) return _tables;
                _tables = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
                Assembly assembly = typeof(MoveTable).Assembly;
                foreach (string resource in assembly.GetManifestResourceNames().Where(n => n.Contains(".Data.moves.") && n.EndsWith(".json")))
                {
                    using Stream stream = assembly.GetManifestResourceStream(resource)!;
                    using StreamReader reader = new(stream);
                    JObject table = JObject.Parse(reader.ReadToEnd());
                    string key = table.Value<string>("character") ?? "";
                    if (table.Value<string>("weapon") is string weapon) key += "." + weapon;
                    _tables[key] = table;
                }
                return _tables;
            }
        }

        public static IEnumerable<string> Names => Tables.Keys.OrderBy(k => k);

        /// <summary>
        /// Seconds from the start of an attack to its hit frame, or null when the table does not know it. A creature
        /// attack is found by the item that makes it; a player attack by the weapon and the animation trigger.
        /// </summary>
        public static float? HitTime(Character attacker, string item, string trigger)
        {
            JObject? table = Find(attacker, item);
            JObject? row = table?["attacks"]?.OfType<JObject>().FirstOrDefault(a =>
                string.Equals(a.Value<string>("trigger"), trigger, StringComparison.OrdinalIgnoreCase)
                || (!attacker.IsPlayer() && string.Equals(a.Value<string>("item"), item, StringComparison.OrdinalIgnoreCase)));
            return row?["hit"]?.Type == JTokenType.Float || row?["hit"]?.Type == JTokenType.Integer ? row.Value<float>("hit") : null;
        }

        private static JObject? Find(Character character, string item)
        {
            string prefab = character.IsPlayer() ? "Player" : Utils.GetPrefabName(character.gameObject);
            if (character.IsPlayer() && Tables.TryGetValue("Player." + item, out JObject weapon)) return weapon;
            return Tables.TryGetValue(prefab, out JObject table) ? table : null;
        }
    }
}
