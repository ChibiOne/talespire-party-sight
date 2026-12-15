// Party Sight: TaleSpire only draws what the party can see.
//
// TaleSpire already works out what a party mini can see -- a 360 degree depth view from its eyes, the same one that
// hides minis behind walls -- and uses it to clear fog of war. What it lacks is fog nobody had to paint. This plugin
// lays that fog itself, on this machine only (never as a board operation, so nothing is sent or shared), over every
// loaded zone while the player is not in GM mode, and asks the party's minis for fresh views so the game clears
// what they see.
//
// 0.1 is the experiment: fill and let the game reveal. Revealed ground stays revealed, as the game's fog does.

using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using Bounce.Singletons;
using DataModel;
using UnityEngine;

namespace PartySight
{
    [BepInPlugin(Guid, Name, Version)]
    public class PartySightPlugin : BaseUnityPlugin
    {
        public const string Guid = "org.chibi.partysight";
        public const string Name = "Party Sight";
        public const string Version = "0.1.0";

        // a zone is 16 tiles a side; a fog row is one ushort of 16 cells along x, for each of 16 y by 16 z
        private const ushort FullRow = ushort.MaxValue;
        private const int ZoneSide = 16;
        private const int PartyId = 0;

        private ConfigEntry<bool> _enabled;
        private ConfigEntry<KeyboardShortcut> _toggleKey;

        private static readonly FieldInfo ZonesField = typeof(Board).GetField("_zones", BindingFlags.NonPublic | BindingFlags.Instance);

        // the zones this plugin fogged on this board, so it can take the fog away again and touch nothing else
        private readonly HashSet<Zone> _fogged = new HashSet<Zone>();
        private Board _board;
        private float _nextScan;

        private void Awake()
        {
            _enabled = Config.Bind("General", "Enabled", true,
                "Fog everything the party cannot see while not in GM mode (this machine only).");
            _toggleKey = Config.Bind("Hotkeys", "Toggle", new KeyboardShortcut(KeyCode.F, KeyCode.LeftControl, KeyCode.LeftAlt),
                "Turn Party Sight on or off.");
            if (ZonesField == null) Logger.LogError("Board._zones not found: this TaleSpire build is not one Party Sight knows");
            Logger.LogInfo($"{Name} {Version} loaded");
        }

        private void Update()
        {
            if (_toggleKey.Value.IsDown())
            {
                _enabled.Value = !_enabled.Value;
                Logger.LogInfo($"{Name} {(_enabled.Value ? "on" : "off")}");
            }

            Board board = BoardSessionManager.Board;
            if (!ReferenceEquals(board, _board))
            {
                _fogged.Clear(); // a new board has new zones; the old board's fog went with it
                _board = board;
            }
            if (board == null || BoardSessionManager.IsLoading || ZonesField == null) return;

            bool active = _enabled.Value && !LocalClient.IsInGmMode;
            if (!active)
            {
                if (_fogged.Count > 0) Lift();
                return;
            }

            // zones load as the camera moves, so look for new ones now and then
            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + 1f;
            if (FogNewZones(board) > 0) RequestPartyViews();
        }

        private int FogNewZones(Board board)
        {
            var zones = (Zones)ZonesField.GetValue(board);
            int added = 0;
            var codes = zones.ZoneCodes;
            for (int i = 0; i < codes.Length; i++)
            {
                if (!zones.TryGetValue(codes[i], out Zone zone)) continue;
                if (_fogged.Contains(zone)) continue;
                // a zone the GM has already fogged keeps the GM's fog and what has been revealed of it
                if (zone.HasPartyFowData(PartyId)) { _fogged.Add(zone); continue; }
                zone.ApplyFogRowsUsingOr(FullRow, 0, ZoneSide, 0, ZoneSide);
                _fogged.Add(zone);
                added++;
            }
            if (added > 0) Logger.LogInfo($"fogged {added} zone(s)");
            return added;
        }

        // the game clears fog from each party mini's view when that view is captured, so ask for fresh ones
        private void RequestPartyViews()
        {
            if (!SimpleSingletonBehaviour<CreatureManager>.TryGetInstance(out var creatures)) return;
            creatures.GetVisionRelatedData(out var party, out _);
            int asked = 0;
            foreach (var id in party)
            {
                if (CreatureManager.TryGetCreatureData(id, out var data))
                {
                    ViewPointManager.RequestViewMap(in data);
                    asked++;
                }
            }
            Logger.LogInfo($"asked {asked} party mini(s) for their view");
        }

        // take away only the fog this plugin laid
        private void Lift()
        {
            var zones = ZonesField.GetValue(_board) as Zones;
            int lifted = 0;
            foreach (Zone zone in _fogged)
            {
                if (zones == null) break;
                zone.ApplyFogRowsUsingAnd(0, 0, ZoneSide, 0, ZoneSide);
                lifted++;
            }
            _fogged.Clear();
            Logger.LogInfo($"lifted fog from {lifted} zone(s)");
        }
    }
}
