using System;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Trains;

namespace ElevationPP.Stations;

/// <summary>
/// Makes elevated stations count as SUPPORT in the train-track graph, like ground stations do.
///
/// A vanilla station anchors the support chain of adjacent track because its blocks are at
/// ground level (addGroundSupport). An elevated station's blocks are neither grounded nor —
/// for the root/fuel protos, whose track pieces have CanBeElevatedOnSupports == false — even
/// included in the support computation, so a station spliced into an elevated line BREAKS the
/// support chain: spans that used to reach a pillar through the station's stretch suddenly
/// exceed the support distance and flag as unsupported, even though the station itself stands
/// firmly on its ring of transport pillars.
///
/// The graph's anchor model is simply "a block whose SupportDistance is zero": recomputation
/// (clearSupportRecursive) collects zero-blocks as support sources and re-propagates from them
/// rather than clearing them. So once a station's track piece is registered to the graph, every
/// block of the mod's station protos is set to zero via the graph's own addSupportInternal,
/// which also propagates the support to neighbouring pieces. The anchors live exactly as long
/// as the entity's graph registration.
///
/// Hook points: TrainTracksGraphManager.OnAfterEntityRegisteredToGraph (every track added in
/// game) and TrainTracksGraphManager.initAfterLoad (registers all tracks of a save without
/// calling the former). NEVER patch a method of the generic TrainTracksGraphManagerBase&lt;T&gt;:
/// Mono shares its code between the real graph and the preview graph
/// (TrainTracksPreviewGraphManager), so the patched copy, compiled for IEntityWithTrainTrack,
/// also runs for previews and throws ArrayTypeMismatchException when their storage grows.
/// </summary>
internal static class ElevatedStationSupportPatch
{
    private const string HARMONY_ID = "com.roest.elevationpp.stationsupport";

    private static bool s_applied;
    private static bool s_runtimeErrorLogged;

    private static MethodInfo s_addSupportInternal;
    private static MethodInfo s_triggerSupportChangedEvents;
    private static FieldInfo s_entitiesManagerField;

    public static void TryApply()
    {
        if (s_applied)
        {
            return;
        }
        s_applied = true;

        // Members of the generic base are only called here, never patched (see class comment).
        Type graphBase = typeof(TrainTracksGraphManagerBase<IEntityWithTrainTrack>);
        s_addSupportInternal = AccessTools.Method(graphBase, "addSupportInternal");
        s_triggerSupportChangedEvents = AccessTools.Method(graphBase, "triggerSupportChangedEvents");
        s_entitiesManagerField = AccessTools.Field(graphBase, "EntitiesManager");
        MethodBase registered = AccessTools.DeclaredMethod(typeof(TrainTracksGraphManager),
            "OnAfterEntityRegisteredToGraph");
        MethodBase loaded = AccessTools.DeclaredMethod(typeof(TrainTracksGraphManager), "initAfterLoad");
        if (s_addSupportInternal == null || s_triggerSupportChangedEvents == null
            || s_entitiesManagerField == null || registered == null || loaded == null)
        {
            Log.Error("Elevation++: track graph internals not resolved; "
                + "elevated station support patch skipped.");
            return;
        }

        try
        {
            var harmony = new Harmony(HARMONY_ID);
            harmony.Patch(registered, postfix: new HarmonyMethod(
                typeof(ElevatedStationSupportPatch), nameof(OnAfterRegisteredPostfix)));
            harmony.Patch(loaded, postfix: new HarmonyMethod(
                typeof(ElevatedStationSupportPatch), nameof(InitAfterLoadPostfix)));
            Log.Info("Elevation++: elevated station support patch applied.");
        }
        catch (Exception ex)
        {
            Log.Error($"Elevation++: failed to apply elevated station support patch: {ex}");
        }
    }

    private static void OnAfterRegisteredPostfix(TrainTracksGraphManager __instance, TrainTrackId trackId)
    {
        try
        {
            IEntityWithTrainTrack entity = __instance.GetTrackEntity(trackId);
            if (!isElevatedStation(entity))
            {
                return;
            }
            var changed = new Set<TrainTrackId>();
            anchor(__instance, entity, trackId, changed);
            // Vanilla fires the events for its own set of changed tracks right after this.
            s_triggerSupportChangedEvents.Invoke(__instance, new object[] { changed, default(TrainTrackId) });
        }
        catch (Exception ex)
        {
            logOnce(ex);
        }
    }

    /// <summary>Like vanilla, support restored on load fires no change events.</summary>
    private static void InitAfterLoadPostfix(TrainTracksGraphManager __instance)
    {
        try
        {
            var entities = (EntitiesManager)s_entitiesManagerField.GetValue(__instance);
            var changed = new Set<TrainTrackId>();
            foreach (IEntityWithTrainTrack entity in entities.GetAllEntitiesOfType<IEntityWithTrainTrack>())
            {
                if (isElevatedStation(entity) && entity.TrainTrackId.Value != 0)
                {
                    anchor(__instance, entity, entity.TrainTrackId, changed);
                }
            }
        }
        catch (Exception ex)
        {
            logOnce(ex);
        }
    }

    private static bool isElevatedStation(IEntityWithTrainTrack entity)
    {
        object proto = (entity as IEntity)?.Prototype;
        return proto is ElevatedStationRootProto || proto is ElevatedStationModuleProto
            || proto is ElevatedStationFuelProto;
    }

    private static void anchor(TrainTracksGraphManager graph, IEntityWithTrainTrack entity,
        TrainTrackId trackId, Set<TrainTrackId> changed)
    {
        int blockCount = entity.GetTransformedBlockData().Length;
        for (int i = 0; i < blockCount; i++)
        {
            s_addSupportInternal.Invoke(graph, new object[]
            {
                i, trackId, RelTile1f.Zero, changed,
                /* isForElectrification: */ false, /* recursionDepth: */ 0,
                /* ignoreLocalSupportDistanceUnchanged: */ false,
            });
        }
    }

    private static void logOnce(Exception ex)
    {
        if (!s_runtimeErrorLogged)
        {
            s_runtimeErrorLogged = true;
            Log.Error($"Elevation++: elevated station support patch failed (logged once): {ex}");
        }
    }
}
