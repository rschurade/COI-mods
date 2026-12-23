using System;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Entities.Static;
using Mafi.Core.Ports;
using Mafi.Core.Products;

namespace ShippingPP.Terminals;

/// <summary>
/// Three patches on <see cref="CargoDepotModule"/>, all gated to modules attached to a
/// <see cref="LocalTerminal"/> (vanilla depots untouched):
///
///  - <c>IsForImport()</c> is contract-driven and always true without a contract; for terminal
///    modules it now returns the mod's per-module offer/request flag. This drives the truck
///    logistics registration (import modules offer loads, export modules accept deliveries) and
///    the Import/Export labels in vanilla UI.
///  - <c>IsProductSupported()</c> restricts contract-less modules to world-minable products; for
///    terminal modules any product of the module's type (unit/loose/fluid) is allowed.
///  - <c>ReceiveAsMuchAsFromPort()</c> refuses the members of a mixed product on belts; terminal
///    modules set to a mixed product accept them like a storage does.
///
/// All are POSTFIXES (at last priority) that overwrite the result, not prefixes: a
/// bool-returning Harmony prefix is silently skipped when any other mod's prefix on the same
/// method already returned false, so with a large mod set a prefix could be bypassed and the
/// modules would quietly fall back to vanilla behavior (seen in a user report with 67 mods).
/// Postfixes always run, even when the original was skipped; the first two originals are pure
/// checks, so letting them (or a replacement) run first costs nothing, and the third is only
/// overruled when it took nothing.
/// </summary>
internal static class ModuleDirectionPatch
{
    private const string HARMONY_ID = "com.roest.shippingpp.moduledirection";

    private static bool s_applied;

    public static void TryApply()
    {
        if (s_applied)
        {
            return;
        }
        s_applied = true;

        MethodInfo isForImport = AccessTools.Method(typeof(CargoDepotModule), "IsForImport");
        MethodInfo isProductSupported = AccessTools.Method(typeof(CargoDepotModule),
            "IsProductSupported");
        if (isForImport == null || isProductSupported == null)
        {
            Log.Error("Shipping++: CargoDepotModule.IsForImport/IsProductSupported not "
                + "resolved; terminal module direction control disabled.");
            return;
        }

        try
        {
            var harmony = new Harmony(HARMONY_ID);
            harmony.Patch(isForImport, postfix: new HarmonyMethod(typeof(ModuleDirectionPatch),
                nameof(IsForImportPostfix)) { priority = Priority.Last });
            harmony.Patch(isProductSupported, postfix: new HarmonyMethod(
                typeof(ModuleDirectionPatch), nameof(IsProductSupportedPostfix))
                { priority = Priority.Last });
            Log.Info("Shipping++: module direction patch applied.");
        }
        catch (Exception ex)
        {
            Log.Error($"Shipping++: failed to apply module direction patch: {ex}");
        }

        try
        {
            // An explicit interface implementation, hence the interface map.
            InterfaceMapping map = typeof(CargoDepotModule).GetInterfaceMap(
                typeof(IEntityWithPorts));
            int index = Array.FindIndex(map.InterfaceMethods,
                m => m.Name == nameof(IEntityWithPorts.ReceiveAsMuchAsFromPort));
            new Harmony(HARMONY_ID).Patch(map.TargetMethods[index],
                postfix: new HarmonyMethod(typeof(ModuleDirectionPatch),
                    nameof(ReceiveFromPortPostfix)) { priority = Priority.Last });
            Log.Info("Shipping++: mixed cargo belt patch applied.");
        }
        catch (Exception ex)
        {
            Log.Error("Shipping++: failed to apply mixed cargo belt patch; terminal modules "
                + $"cannot take mixed cargo from belts: {ex}");
        }
    }

    private static void ReceiveFromPortPostfix(CargoDepotModule __instance, ProductQuantity pq,
        ref Quantity __result)
    {
        if (__result == pq.Quantity && pq.IsNotEmpty
            && __instance.Depot.ValueOrNull is LocalTerminal)
        {
            __result = LocalCargoExchange.ReceiveMixedFromPort(__instance, pq);
        }
    }

    private static void IsForImportPostfix(CargoDepotModule __instance, ref bool __result)
    {
        if (!(__instance.Depot.ValueOrNull is LocalTerminal))
        {
            return;
        }
        ShippingManager manager = ShippingManager.Current;
        __result = manager == null || !manager.IsExportModule(__instance);
    }

    private static void IsProductSupportedPostfix(CargoDepotModule __instance,
        ProductProto product, ref bool __result)
    {
        if (!(__instance.Depot.ValueOrNull is LocalTerminal))
        {
            return;
        }
        __result = product.Type.Matches(__instance.Prototype.ProductType);
    }
}
