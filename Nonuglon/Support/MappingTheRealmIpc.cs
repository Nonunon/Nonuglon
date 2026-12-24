using System;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc;
using ECommons.DalamudServices;

namespace Nonuglon.Support;

/// <summary>MappingTheRealm's own IPC, for trips across zones (it teleports, uses
/// the aethernet and walks). VnavmeshIpc covers movement within a zone. Signatures
/// are from the installed 1.2.4.2; don't gate on its ApiVersion, which went back
/// to 1. Its last argument is a MovementOptions record; we only ever pass null
/// (use MTR's own settings), so it's declared as object.</summary>
public static class MappingTheRealmIpc
{
    private static readonly ICallGateSubscriber<uint, Vector3, object?, Task> pathTo =
        Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, object?, Task>("MappingTheRealm.PathTo");
    private static readonly ICallGateSubscriber<uint, Vector3, uint, float, object?, Task> pathToInteractable =
        Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, uint, float, object?, Task>("MappingTheRealm.PathToInteractable");
    private static readonly ICallGateSubscriber<object> stop = Svc.PluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop");

    public static bool IsAvailable =>
        PluginDetection.IsPluginLoaded(PluginDetection.MappingTheRealmInternalName) && pathTo.HasFunction && pathToInteractable.HasFunction;

    /// <summary>Travels to a point in any zone. The task ends on arrival, or faults
    /// with MTR's reason. It waits for the navmesh by itself.</summary>
    public static Task PathTo(uint territory, Vector3 position) => Start(() => pathTo.InvokeFunc(territory, position, null));

    /// <summary>Same, ending within interaction range of an NPC or object.</summary>
    public static Task PathToInteractable(uint territory, Vector3 position, uint baseId) =>
        Start(() => pathToInteractable.InvokeFunc(territory, position, baseId, 0f, null));

    /// <summary>Only cancels a route this plugin started.</summary>
    public static void Stop()
    {
        try { stop.InvokeAction(); }
        catch (Exception ex) { Svc.Log.Verbose($"[MTR IPC] Stop failed: {ex.Message}"); }
    }

    private static Task Start(Func<Task> call)
    {
        try { return call(); }
        catch (Exception ex) { return Task.FromException(ex); }
    }
}
