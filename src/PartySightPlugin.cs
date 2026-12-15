// Party Sight: TaleSpire only draws what the party can see.
//
// TaleSpire already works out what a party mini can see -- a 360 degree depth view from its eyes, the same one that
// hides minis behind walls -- and uses it to clear fog of war, cell by cell. What it lacks is fog nobody had to
// paint, and a way of hiding things that isn't its placeholder fog mesh (flat teal boxes). So, on this machine only
// and only while the player is not in GM mode:
//
//  1. every loaded zone gets party fog (never as a board operation: nothing is sent or shared), and the party's minis
//     are asked for fresh views, so the game clears what they can see;
//  2. the game's fog mesh is not built;
//  3. every tile and prop whose cells are all still fogged is hidden the way a GM hide volume hides it -- for a
//     player, not drawn at all, as if it were outside the mini's vision range.
//
// Leaving (GM mode, the toggle, another board) takes all of it back. Revealed ground stays revealed, as the game's
// fog does; hiding again what nobody can see now is the next step.

using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using Bounce.Singletons;
using Bounce.TaleSpire.AssetManagement;
using DataModel;
using HarmonyLib;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace PartySight
{
    [BepInPlugin(Guid, Name, Version)]
    public class PartySightPlugin : BaseUnityPlugin
    {
        public const string Guid = "org.chibi.partysight";
        public const string Name = "Party Sight";
        public const string Version = "0.6.0";

        // a zone is 16 tiles a side; its fog is 256 rows (MaskIndexYZ) of 16 cells along x, one bit each
        private const ushort FullRow = ushort.MaxValue;
        private const int ZoneSide = 16;
        private const int PartyId = 0;

        internal static bool Active;

        private ConfigEntry<bool> _enabled;
        private ConfigEntry<KeyboardShortcut> _toggleKey;
        private ConfigEntry<float> _refreshSeconds;
        private ConfigEntry<bool> _followVisionLimits;
        private ConfigEntry<float> _propMargin;
        private ConfigEntry<float> _tileMargin;

        private static readonly FieldInfo ZonesField = typeof(Board).GetField("_zones", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo GetFowData = typeof(Zone).GetMethod("GetPartyFowData", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FowMaskField = typeof(PartyFowData).GetField("_mask", BindingFlags.NonPublic | BindingFlags.Instance);

        // zones this plugin fogged on this board, so it can take the fog away again and touch nothing else
        private readonly HashSet<Zone> _fogged = new HashSet<Zone>();
        // shader state id -> the hide mask it had before this plugin hid it
        private readonly Dictionary<int, HideVolume.Mask> _hidden = new Dictionary<int, HideVolume.Mask>();
        // zone coord -> a copy of its fog, for the hiding pass
        private readonly Dictionary<int3, ushort[]> _fog = new Dictionary<int3, ushort[]>();
        private Board _board;
        private float _nextScan;

        private void Awake()
        {
            _enabled = Config.Bind("General", "Enabled", true,
                "Hide what the party cannot see while not in GM mode (this machine only).");
            _followVisionLimits = Config.Bind("General", "FollowVisionLimits", true,
                "Only while the GM has vision limits on for this player (the GM's \"enable vision limits\" button); " +
                "off = whenever not in GM mode.");
            _toggleKey = Config.Bind("Hotkeys", "Toggle", new KeyboardShortcut(KeyCode.F, KeyCode.LeftControl, KeyCode.LeftAlt),
                "Turn Party Sight on or off.");
            _refreshSeconds = Config.Bind("General", "RefreshSeconds", 0.1f,
                "How often to look for new zones and re-hide what the party has not seen.");
            // Line of sight is judged per 1-tile cell, so without a margin a chest half behind a low wall can stay
            // hidden. Tiles get none by default: a floor or wall tile starts exactly on a cell line, so any margin
            // reaches the seen cell on the near side of a wall and shows the row behind it.
            _propMargin = Config.Bind("General", "PropRevealMargin", 0.5f,
                "Also show props (furniture, clutter) within this many tiles of a cell the party has seen.");
            _tileMargin = Config.Bind("General", "TileRevealMargin", 0f,
                "The same for tiles (floors, walls). Anything above 0 shows a row of tiles behind every wall.");
            var perFrame = Config.Bind("Performance", "FogChecksPerFrame", 32,
                "Zone fog checks sent to the GPU each frame (the game sends one). Higher reveals faster after a move.");
            FastFogQueue.PerFrame = Mathf.Max(1, perFrame.Value);
            perFrame.SettingChanged += (_, __) => FastFogQueue.PerFrame = Mathf.Max(1, perFrame.Value);
            if (ZonesField == null || GetFowData == null || FowMaskField == null)
                Logger.LogError("TaleSpire internals not found: this build is not one Party Sight knows");
            new Harmony(Guid).PatchAll(typeof(PartySightPlugin).Assembly);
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
                // a new board has new zones and shader states; the old board's fog and hiding went with it
                _fogged.Clear();
                _hidden.Clear();
                _board = board;
            }
            if (board == null || BoardSessionManager.IsLoading || ZonesField == null || GetFowData == null || FowMaskField == null)
            {
                Active = false;
                return;
            }

            bool want = _enabled.Value && !LocalClient.IsInGmMode && (!_followVisionLimits.Value || VisionLimited());
            if (!want)
            {
                if (Active || _fogged.Count > 0 || _hidden.Count > 0) Leave(board);
                Active = false;
                return;
            }
            if (!Active) HideFogMeshes();
            Active = true;

            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + _refreshSeconds.Value;
            var zones = (Zones)ZonesField.GetValue(board);
            if (FogNewZones(zones) > 0) RequestPartyViews();
            HidePass(board, zones);
        }

        // the GM's vision limits for this player: a synced per-player setting the game already keeps
        private static bool VisionLimited()
        {
            return SimpleSingletonBehaviour<VisionLimitManager>.TryGetInstance(out var limits)
                   && limits.GetPlayerVisionLimitState(LocalPlayer.Id);
        }

        private int FogNewZones(Zones zones)
        {
            int added = 0;
            var codes = zones.ZoneCodes;
            for (int i = 0; i < codes.Length; i++)
            {
                if (!zones.TryGetValue(codes[i], out Zone zone) || _fogged.Contains(zone)) continue;
                // a zone the GM has already fogged keeps the GM's fog and what has been revealed of it
                if (!zone.HasPartyFowData(PartyId)) zone.ApplyFogRowsUsingOr(FullRow, 0, ZoneSide, 0, ZoneSide);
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
            foreach (var id in party)
            {
                if (CreatureManager.TryGetCreatureData(id, out var data)) ViewPointManager.RequestViewMap(in data);
            }
        }

        // copy every fogged zone's mask, then visit every tile and prop and hide the ones in no seen cell
        private void HidePass(Board board, Zones zones)
        {
            _fog.Clear();
            var codes = zones.ZoneCodes;
            for (int i = 0; i < codes.Length; i++)
            {
                if (!zones.TryGetValue(codes[i], out Zone zone) || !zone.HasPartyFowData(PartyId)) continue;
                var data = (PartyFowData)GetFowData.Invoke(zone, new object[] { PartyId });
                var mask = (NativeArray<ushort>)FowMaskField.GetValue(data);
                if (!mask.IsCreated) continue;
                _fog[ZoneCoord(zone)] = mask.ToArray();
            }

            ShaderStateArray states = board.BoardPresentation.ShaderStateManager.GetShaderStateArray();
            var visitor = new ChunkVisitor(new Hider(_fog, _hidden, Mathf.Max(0f, _propMargin.Value), Mathf.Max(0f, _tileMargin.Value)));
            using (var handles = new NativeList<JobHandle>(8, Allocator.Temp))
            {
                for (int i = 0; i < codes.Length; i++)
                {
                    if (zones.TryGetValue(codes[i], out Zone zone) && zone.IsPresenting)
                        zone.VisitAllPresentedAssetsInBounds(in visitor, states, handles);
                }
                JobHandle.CompleteAll(handles.AsArray());
            }
        }

        private static int3 ZoneCoord(Zone zone)
        {
            float3 min = zone.Bounds.min;
            return new int3((int)math.floor(min.x / ZoneSide), (int)math.floor(min.y / ZoneSide), (int)math.floor(min.z / ZoneSide));
        }

        private static void HideFogMeshes()
        {
            // the game's fog mesh objects are named "FoW(<zone>)"; anything built before Party Sight came on goes
            foreach (var filter in Object.FindObjectsOfType<MeshFilter>())
                if (filter.gameObject.name.StartsWith("FoW(")) filter.gameObject.SetActive(false);
        }

        private static void ShowFogMeshes()
        {
            foreach (var filter in Resources.FindObjectsOfTypeAll<MeshFilter>())
                if (filter.gameObject.name.StartsWith("FoW(") && filter.gameObject.scene.IsValid()) filter.gameObject.SetActive(true);
        }

        // take back only what this plugin did: its hiding, then its fog
        private void Leave(Board board)
        {
            Active = false;
            if (_hidden.Count > 0)
            {
                ShaderStateArray states = board.BoardPresentation.ShaderStateManager.GetShaderStateArray();
                foreach (var kv in _hidden) states.ElementRef(kv.Key).HideVolumeMask = kv.Value;
                Logger.LogInfo($"showed {_hidden.Count} hidden piece(s)");
                _hidden.Clear();
            }
            foreach (Zone zone in _fogged) zone.ApplyFogRowsUsingAnd(0, 0, ZoneSide, 0, ZoneSide);
            if (_fogged.Count > 0) Logger.LogInfo($"lifted fog from {_fogged.Count} zone(s)");
            _fogged.Clear();
            ShowFogMeshes();
        }

        private readonly struct ChunkVisitor : IPresentedAssetChunksVisitor
        {
            private readonly Hider _hider;
            public ChunkVisitor(Hider hider) { _hider = hider; }

            public JobHandle VisitChunk(in Zone.AssetsChunk chunk)
            {
                var hider = _hider;
                chunk.VisitAssets(ref hider);
                return default;
            }
        }

        private struct Hider : IPlaceableVisitor
        {
            private const ushort PlaceablesHidden = 3; // HideVolume.Mask: the placeable bits
            private readonly Dictionary<int3, ushort[]> _fog;
            private readonly Dictionary<int, HideVolume.Mask> _hidden;
            private readonly float _propMargin, _tileMargin;

            public Hider(Dictionary<int3, ushort[]> fog, Dictionary<int, HideVolume.Mask> hidden, float propMargin, float tileMargin)
            {
                _fog = fog;
                _hidden = hidden;
                _propMargin = propMargin;
                _tileMargin = tileMargin;
            }

            public void Visit(in PlaceableLayout layout, in Placeable placeable, ref ShaderState state)
            {
                bool hide = AllFogged(placeable.SelectionBounds, layout.Kind == PlaceableKind.Prop ? _propMargin : _tileMargin);
                int id = placeable.ShaderStateId;
                if (hide)
                {
                    if (!_hidden.ContainsKey(id)) _hidden[id] = state.HideVolumeMask;
                    var want = new HideVolume.Mask(state.HideVolumeMask.Data | PlaceablesHidden);
                    if (state.HideVolumeMask != want) state.HideVolumeMask = want;
                }
                else if (_hidden.TryGetValue(id, out var original))
                {
                    state.HideVolumeMask = original;
                    _hidden.Remove(id);
                }
            }

            // every cell the piece occupies, and every cell within the reveal margin of it, is fogged (a cell in a
            // zone with no fog counts as seen)
            private bool AllFogged(Bounds bounds, float margin)
            {
                // shrink a touch so a piece sitting exactly on a cell line doesn't claim the next cell, then grow by
                // the margin
                int3 lo = (int3)math.floor((float3)bounds.min + 0.01f - margin);
                int3 hi = (int3)math.floor((float3)bounds.max - 0.01f + margin);
                hi = math.max(hi, lo);
                for (int x = lo.x; x <= hi.x; x++)
                for (int y = lo.y; y <= hi.y; y++)
                for (int z = lo.z; z <= hi.z; z++)
                {
                    var coord = new int3(FloorDiv(x), FloorDiv(y), FloorDiv(z));
                    if (!_fog.TryGetValue(coord, out var mask)) return false;
                    int lx = x - coord.x * ZoneSide, ly = y - coord.y * ZoneSide, lz = z - coord.z * ZoneSide;
                    if ((mask[FogOfWarMath.MaskIndexYZ(ly, lz)] & (1 << lx)) == 0) return false;
                }
                return true;
            }

            private static int FloorDiv(int v) => v >= 0 ? v / ZoneSide : (v - ZoneSide + 1) / ZoneSide;
        }
    }

    // The game clears fog by checking one zone per frame against a mini's view, each waiting a frame or two for the
    // GPU to read back; with every zone fogged, one move queues up to 125 zones and takes seconds. The checks don't
    // depend on each other and the GPU runs them in order -- a check writes the whole shared result buffer and its
    // readback is queued right behind it -- so while Party Sight is on, many go out each frame.
    [HarmonyPatch(typeof(FogMaskManager), "Update")]
    internal static class FastFogQueue
    {
        internal static int PerFrame = 32;

        private static readonly System.Type TaskType = typeof(FogMaskManager).GetNestedType("ComputeFogUpdateMaskTask", BindingFlags.NonPublic);
        private static readonly FieldInfo QueueField = typeof(FogMaskManager).GetField("_taskQueue", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly FieldInfo CurrentField = typeof(FogMaskManager).GetField("_currentTask", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly MethodInfo DispatchMethod = TaskType?.GetMethod("Dispatch");
        private static readonly MethodInfo UpdateMethod = TaskType?.GetMethod("UpdateProcess");
        private static readonly MethodInfo DequeueMethod = QueueField?.FieldType.GetMethod("Dequeue");
        private static readonly PropertyInfo CountProperty = QueueField?.FieldType.GetProperty("Count");

        private static readonly List<object> InFlight = new List<object>();

        private static bool Usable => QueueField != null && CurrentField != null && DispatchMethod != null && UpdateMethod != null
                                      && DequeueMethod != null && CountProperty != null;

        private static bool Prefix()
        {
            // the game's own one-at-a-time loop, unless Party Sight is on or still finishing checks it started
            if (!Usable || (!PartySightPlugin.Active && InFlight.Count == 0)) return true;

            object current = CurrentField.GetValue(null);
            if (current != null)
            {
                InFlight.Add(current); // a check the game already sent: finish it here
                CurrentField.SetValue(null, null);
            }
            object queue = QueueField.GetValue(null);
            while (PartySightPlugin.Active && InFlight.Count < PerFrame && (int)CountProperty.GetValue(queue) > 0)
            {
                object task = DequeueMethod.Invoke(queue, null);
                if ((bool)DispatchMethod.Invoke(task, null)) InFlight.Add(task);
            }
            for (int i = InFlight.Count - 1; i >= 0; i--)
            {
                if ((bool)UpdateMethod.Invoke(InFlight[i], null)) InFlight.RemoveAt(i);
            }
            return false;
        }
    }

    // while Party Sight is on, the game's placeholder fog mesh isn't built: hidden pieces are simply not drawn
    [HarmonyPatch(typeof(ZonePresentation), nameof(ZonePresentation.SetFogOfWarMesh))]
    internal static class SkipFogMesh
    {
        private static bool Prefix() => !PartySightPlugin.Active;
    }
}
