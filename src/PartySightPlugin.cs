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
// It is on exactly while the GM has vision limits on for this player; there is no player-side switch. Leaving (GM
// mode, vision limits off, another board) takes all of it back. Revealed ground stays revealed, as the game's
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
        public const string Version = "0.8.3";

        // a zone is 16 tiles a side; its fog is 256 rows (MaskIndexYZ) of 16 cells along x, one bit each
        private const ushort FullRow = ushort.MaxValue;
        private const int ZoneSide = 16;
        private const int PartyId = 0;

        internal static bool Active;
        internal static BepInEx.Logging.ManualLogSource Log;
        // set by a game hook that failed (see Stop): the plugin stops on its next frame
        internal static string StopReason;

        private ConfigEntry<float> _refreshSeconds;

        // Fixed, not settings: anything a player could change here would be a way to see more than the GM allows.
        // Line of sight is judged per 1-tile cell, so a chest half behind a low wall could stay hidden; props get half
        // a tile of grace. Tiles get none: a floor or wall tile starts exactly on a cell line, so any margin reaches
        // the seen cell on the near side of a wall and shows the row behind it.
        private const float PropMargin = 0.5f;
        private const float TileMargin = 0f;

        private static readonly FieldInfo ZonesField = typeof(Board).GetField("_zones", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo GetFowData = typeof(Zone).GetMethod("GetPartyFowData", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FowMaskField = typeof(PartyFowData).GetField("_mask", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FowWriteJobField = typeof(PartyFowData).GetField("_lastWriteJob", BindingFlags.NonPublic | BindingFlags.Instance);

        // zones this plugin fogged on this board, so it can take the fog away again and touch nothing else
        private readonly HashSet<Zone> _fogged = new HashSet<Zone>();
        // zones whose party fog this plugin created, for the whole time this board is loaded: their fog is never
        // saved (NoSavedFog), even after the fog is lifted and only an empty mask is left behind
        internal static HashSet<Zone> Owned = new HashSet<Zone>();
        // the last board's Owned zones, kept until the next board change: the game saves a board as it is left, which
        // can be after this plugin has seen the board change
        internal static HashSet<Zone> PreviousOwned = new HashSet<Zone>();
        // shader state id -> what this plugin hid there. Shader state ids are recycled when pieces are deleted, edited
        // or reloaded, so a record also keeps the piece's bounds: a record whose id now belongs to another piece is
        // dropped, never applied, and only the bits this plugin set are ever cleared.
        private readonly Dictionary<int, HiddenPiece> _hidden = new Dictionary<int, HiddenPiece>();
        // zone coord -> a copy of its fog, for the hiding pass; and zone coord -> zone
        private readonly Dictionary<int3, ushort[]> _fog = new Dictionary<int3, ushort[]>();
        private readonly Dictionary<int3, Zone> _zoneAt = new Dictionary<int3, Zone>();
        private readonly HashSet<int3> _dirty = new HashSet<int3>();
        private Board _board;
        private float _nextScan, _nextFullPass;

        // A full pass over every piece now and then picks up pieces placed or reloaded since; between those only the
        // zones whose fog changed (and their neighbours, which pieces and the reveal margin can reach into) are visited.
        private const float FullPassSeconds = 2f;

        private void Awake()
        {
            _refreshSeconds = Config.Bind("Performance", "RefreshSeconds", 0.1f,
                "How often to look for new zones and re-hide what the party has not seen (0.05 to 1).");
            var perFrame = Config.Bind("Performance", "FogChecksPerFrame", 32,
                "Zone fog checks sent to the GPU each frame (the game sends one). Higher reveals faster after a move.");
            FastFogQueue.PerFrame = Mathf.Clamp(perFrame.Value, 1, 256);
            perFrame.SettingChanged += (_, __) => FastFogQueue.PerFrame = Mathf.Clamp(perFrame.Value, 1, 256);
            Log = Logger;
            if (ZonesField == null || GetFowData == null || FowMaskField == null)
                Logger.LogError("TaleSpire internals not found: this build is not one Party Sight knows");
            // each hook on its own, so one this TaleSpire version can't take leaves the others in and says which.
            // Without the save hook Party Sight's own fog could be saved into the board for everyone: it stays off.
            var harmony = new Harmony(Guid);
            if (!Hook(harmony, typeof(NoSavedFog), "keeping its fog out of board saves"))
            {
                _broken = true;
                Logger.LogError("Party Sight is off: without that hook its fog could be saved into the board.");
            }
            Hook(harmony, typeof(FastFogQueue), "faster fog checks (reveals will be slower)");
            Hook(harmony, typeof(SkipFogMesh), "skipping the game's fog boxes (they may show while it is on)");
            Logger.LogInfo($"{Name} {Version} loaded");
        }

        private bool Hook(Harmony harmony, System.Type patch, string what)
        {
            try
            {
                harmony.CreateClassProcessor(patch).Patch();
                return true;
            }
            catch (System.Exception e)
            {
                Logger.LogError($"Could not hook {patch.Name} ({what}): {e.Message}");
                return false;
            }
        }

        // Every frame's work goes through here: whatever a TaleSpire update breaks in it -- including a game method that
        // is gone, which fails as Tick is first run, before any try inside it -- stops Party Sight once, puts back what
        // it can, and leaves the game alone from then on.
        private void Update()
        {
            if (_broken) return;
            try
            {
                if (StopReason != null) throw new System.InvalidOperationException(StopReason);
                Tick();
            }
            catch (System.Exception e)
            {
                Stop(e);
            }
        }

        private void Stop(System.Exception e)
        {
            _broken = true;
            Active = false;
            Logger.LogError($"Party Sight stopped (this TaleSpire version may have changed something it uses): {e}");
            try
            {
                if (_board != null) Leave(_board);
            }
            catch (System.Exception again)
            {
                Logger.LogError($"Party Sight could not put everything back: {again.Message}");
            }
        }

        private void Tick()
        {
            Board board = BoardSessionManager.Board;
            if (!ReferenceEquals(board, _board))
            {
                // a new board has new zones and shader states; the old board's fog and hiding went with it
                _fogged.Clear();
                _hidden.Clear();
                _fog.Clear();
                // fog checks this plugin sped up still point at the old board's zones: the game only clears its own
                // queue when leaving to the menu, so a board-to-board switch would let them write into freed zones
                FastFogQueue.CancelInFlight();
                // only a set with zones in it is handed on, so leaving to the menu (no board) and then loading another
                // board doesn't drop the first board's set before its save
                if (Owned.Count > 0)
                {
                    PreviousOwned = Owned;
                    Owned = new HashSet<Zone>();
                }
                _board = board;
            }
            if (_broken || board == null || BoardSessionManager.IsLoading || ZonesField == null || GetFowData == null || FowMaskField == null)
            {
                Active = false;
                return;
            }

            // on exactly when the GM has vision limits on for this player -- the GM's switch, not the player's
            bool want = !LocalClient.IsInGmMode && VisionLimited();
            if (!want)
            {
                if (Active || _fogged.Count > 0 || _hidden.Count > 0) Leave(board);
                Active = false;
                return;
            }
            if (!Active) HideFogMeshes();
            Active = true;

            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + Mathf.Clamp(_refreshSeconds.Value, 0.05f, 1f);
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
                if (!zone.HasPartyFowData(PartyId))
                {
                    Owned.Add(zone);
                    zone.ApplyFogRowsUsingOr(FullRow, 0, ZoneSide, 0, ZoneSide);
                }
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

        // refresh the copy of every fogged zone's mask, then visit the tiles and props of the zones whose fog changed
        // (or all of them, every FullPassSeconds) and hide the ones in no seen cell
        private bool _broken;
        // kept between passes (cleared, not re-made) so the 10-a-second pass makes no garbage of its own
        private readonly HashSet<int3> _seen = new HashSet<int3>(), _visit = new HashSet<int3>();

        private void HidePass(Board board, Zones zones)
        {
            bool full = Time.unscaledTime >= _nextFullPass;
            if (full) _nextFullPass = Time.unscaledTime + FullPassSeconds;
            _dirty.Clear();
            _zoneAt.Clear();
            var seen = _seen;
            seen.Clear();
            var codes = zones.ZoneCodes;
            for (int i = 0; i < codes.Length; i++)
            {
                if (!zones.TryGetValue(codes[i], out Zone zone)) continue;
                int3 coord = ZoneCoord(zone);
                _zoneAt[coord] = zone;
                if (!zone.HasPartyFowData(PartyId)) continue;
                var data = (PartyFowData)GetFowData.Invoke(zone, new object[] { PartyId });
                // the game's reveal writes the mask from a job; let any write in flight finish before reading it
                if (FowWriteJobField != null) ((JobHandle)FowWriteJobField.GetValue(data)).Complete();
                var mask = (NativeArray<ushort>)FowMaskField.GetValue(data);
                if (!mask.IsCreated) continue;
                seen.Add(coord);
                if (!_fog.TryGetValue(coord, out var copy))
                {
                    _fog[coord] = mask.ToArray();
                    _dirty.Add(coord);
                    continue;
                }
                for (int k = 0; k < copy.Length; k++)
                {
                    if (copy[k] == mask[k]) continue;
                    mask.CopyTo(copy);
                    _dirty.Add(coord);
                    break;
                }
            }
            // zones gone (unloaded) take their fog copy with them
            if (_fog.Count != seen.Count)
            {
                var gone = new List<int3>();
                foreach (var c in _fog.Keys) if (!seen.Contains(c)) gone.Add(c);
                foreach (var c in gone) { _fog.Remove(c); _dirty.Add(c); }
            }

            var visit = _visit;
            visit.Clear();
            if (full) foreach (var c in _zoneAt.Keys) visit.Add(c);
            else
                foreach (var c in _dirty)
                    for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dz = -1; dz <= 1; dz++)
                        visit.Add(c + new int3(dx, dy, dz));
            if (visit.Count == 0) return;

            ShaderStateArray states = board.BoardPresentation.ShaderStateManager.GetShaderStateArray();
            var visitor = new ChunkVisitor(new Hider(_fog, _hidden, PropMargin, TileMargin, restore: false));
            VisitZones(visit, visitor, states);
        }

        private void VisitZones(IEnumerable<int3> coords, ChunkVisitor visitor, ShaderStateArray states)
        {
            using (var handles = new NativeList<JobHandle>(8, Allocator.Temp))
            {
                foreach (var c in coords)
                {
                    if (_zoneAt.TryGetValue(c, out Zone zone) && zone.IsPresenting)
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

        // take back only what this plugin did: the hide bits it set (on pieces that are still the pieces it hid), then
        // the fog it laid (never fog the GM painted)
        private void Leave(Board board)
        {
            Active = false;
            if (_hidden.Count > 0)
            {
                var zones = (Zones)ZonesField.GetValue(board);
                _zoneAt.Clear();
                var codes = zones.ZoneCodes;
                for (int i = 0; i < codes.Length; i++)
                    if (zones.TryGetValue(codes[i], out Zone zone)) _zoneAt[ZoneCoord(zone)] = zone;
                int before = _hidden.Count;
                ShaderStateArray states = board.BoardPresentation.ShaderStateManager.GetShaderStateArray();
                VisitZones(new List<int3>(_zoneAt.Keys), new ChunkVisitor(new Hider(_fog, _hidden, PropMargin, TileMargin, restore: true)), states);
                Logger.LogInfo($"showed {before - _hidden.Count} hidden piece(s)" + (_hidden.Count > 0 ? $" ({_hidden.Count} had changed and were left alone)" : ""));
                _hidden.Clear();
            }
            int lifted = 0;
            foreach (Zone zone in _fogged)
            {
                if (!Owned.Contains(zone)) continue;
                zone.ApplyFogRowsUsingAnd(0, 0, ZoneSide, 0, ZoneSide);
                lifted++;
            }
            if (lifted > 0) Logger.LogInfo($"lifted fog from {lifted} zone(s)");
            _fogged.Clear();
            _fog.Clear();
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

        private sealed class HiddenPiece
        {
            public Bounds Bounds;
            public ushort Added; // the hide bits this plugin set, and the only ones it will clear
        }

        private struct Hider : IPlaceableVisitor
        {
            private const ushort PlaceablesHidden = 3; // HideVolume.Mask: the placeable bits
            private readonly Dictionary<int3, ushort[]> _fog;
            private readonly Dictionary<int, HiddenPiece> _hidden;
            private readonly float _propMargin, _tileMargin;
            private readonly bool _restore;

            public Hider(Dictionary<int3, ushort[]> fog, Dictionary<int, HiddenPiece> hidden, float propMargin, float tileMargin, bool restore)
            {
                _fog = fog;
                _hidden = hidden;
                _propMargin = propMargin;
                _tileMargin = tileMargin;
                _restore = restore;
            }

            public void Visit(in PlaceableLayout layout, in Placeable placeable, ref ShaderState state)
            {
                int id = placeable.ShaderStateId;
                if (_hidden.TryGetValue(id, out var record) && record.Bounds != placeable.SelectionBounds)
                {
                    _hidden.Remove(id); // the id went to another piece; its mask is the game's
                    record = null;
                }
                bool hide = !_restore && AllFogged(placeable.SelectionBounds, layout.Kind == PlaceableKind.Prop ? _propMargin : _tileMargin);
                ushort mask = state.HideVolumeMask.Data;
                if (hide)
                {
                    ushort added = (ushort)(PlaceablesHidden & ~mask);
                    if (added == 0) return; // hidden already, by a GM hide volume or by this plugin
                    state.HideVolumeMask = new HideVolume.Mask(mask | PlaceablesHidden);
                    if (record == null) _hidden[id] = new HiddenPiece { Bounds = placeable.SelectionBounds, Added = added };
                    else record.Added |= added;
                }
                else if (record != null)
                {
                    state.HideVolumeMask = new HideVolume.Mask(mask & ~record.Added);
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
        private static readonly MethodInfo CancelMethod = TaskType?.GetMethod("Cancel");

        /// <summary>Drops the checks in flight (board change): each releases its view and forgets its zone.</summary>
        internal static void CancelInFlight()
        {
            foreach (var task in InFlight)
            {
                try { CancelMethod?.Invoke(task, null); } catch (System.Exception) { /* already finished */ }
            }
            InFlight.Clear();
        }

        private static bool Usable => QueueField != null && CurrentField != null && DispatchMethod != null && UpdateMethod != null
                                      && DequeueMethod != null && CountProperty != null;

        private static bool _failed;

        // This replaces the game's own fog loop while Party Sight is on: anything that goes wrong in it hands the loop
        // back to the game for good (reveals are slower, nothing breaks) rather than failing inside the game's update.
        private static bool Prefix()
        {
            if (_failed) return true;
            try
            {
                return Run();
            }
            catch (System.Exception e)
            {
                _failed = true;
                InFlight.Clear();
                PartySightPlugin.Log?.LogError($"Party Sight's faster fog checks stopped; the game's own take over: {e.Message}");
                return true;
            }
        }

        private static bool Run()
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

    // Party fog is saved with a zone's data, and the game's own reveal marks a zone's fog as changed, so a machine that
    // saves the board (the GM's, after switching back from Player) could write this plugin's local fog into it for
    // everyone. When a zone is collected for saving, fog that only exists because Party Sight made it is dropped
    // from the copy being saved; the zone's live fog is untouched, and zones that already had fog save as normal.
    [HarmonyPatch(typeof(Zone), nameof(Zone.CollectDataForSector))]
    internal static class NoSavedFog
    {
        // This runs inside the game's save: if it can't do its part it leaves the save exactly as the game made it (the
        // save goes ahead) and stops Party Sight, which then lifts its fog, so later saves have none of it.
        private static void Postfix(Zone __instance, ref Zone.CollatedZoneData __result)
        {
            try
            {
                Strip(__instance, ref __result);
            }
            catch (System.Exception e)
            {
                PartySightPlugin.StopReason = $"keeping its fog out of a board save failed: {e.Message}";
            }
        }

        private static void Strip(Zone zone, ref Zone.CollatedZoneData result)
        {
            if (result.FowData == null
                || !(PartySightPlugin.Owned.Contains(zone) || PartySightPlugin.PreviousOwned.Contains(zone))) return;
            var r = result;
            // the copy without fog first: if that can't be made, nothing has been disposed and the save is untouched
            var stripped = new Zone.CollatedZoneData(r.FullPersist, r.Coord, r.LastLayoutId, r.Placeables, r.Layouts, r.ScriptState,
                r.ScriptIdHeads, r.ScriptHashes, r.HideVolumes, r.GmBlocks, null, r.GlobalHistoryId, r.JobHandle);
            foreach (var (_, data) in r.FowData) data.Dispose(); // the clones the save would have written
            result = stripped;
        }
    }

    // while Party Sight is on, the game's placeholder fog mesh isn't built: hidden pieces are simply not drawn
    [HarmonyPatch(typeof(ZonePresentation), nameof(ZonePresentation.SetFogOfWarMesh))]
    internal static class SkipFogMesh
    {
        private static bool Prefix() => !PartySightPlugin.Active;
    }
}
