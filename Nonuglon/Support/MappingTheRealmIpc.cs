using System;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc;
using ECommons.DalamudServices;

namespace Nonuglon.Support;

/// <summary>MappingTheRealm's own IPC, for trips across zones (it teleports, uses
/// the aethernet and walks). VnavmeshIpc covers movement within a zone. Signatures
/// are from the installed 2.0.0.0; don't gate on its ApiVersion, which went back
/// to 1. Its last argument is a MovementOptions record, declared here as object:
/// null means MTR's own settings, and Dalamud converts our MtrOptions by name.</summary>
public static class MappingTheRealmIpc
{
    private static readonly ICallGateSubscriber<uint, Vector3, object?, Task> pathTo =
        Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, object?, Task>("MappingTheRealm.PathTo");
    private static readonly ICallGateSubscriber<uint, Vector3, uint, float, object?, Task> pathToInteractable =
        Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, uint, float, object?, Task>("MappingTheRealm.PathToInteractable");
    private static readonly ICallGateSubscriber<uint, object?, Task> pathToTerritory =
        Svc.PluginInterface.GetIpcSubscriber<uint, object?, Task>("MappingTheRealm.PathToTerritory");
    private static readonly ICallGateSubscriber<Task> pathToMapFlag = Svc.PluginInterface.GetIpcSubscriber<Task>("MappingTheRealm.PathToMapFlag");
    private static readonly ICallGateSubscriber<uint, Vector3, float, bool, object?, Task> pathToArea =
        Svc.PluginInterface.GetIpcSubscriber<uint, Vector3, float, bool, object?, Task>("MappingTheRealm.PathToArea");
    private static readonly ICallGateSubscriber<string[]> getProfiles = Svc.PluginInterface.GetIpcSubscriber<string[]>("MappingTheRealm.GetProfiles");
    private static readonly ICallGateSubscriber<string> getStatus = Svc.PluginInterface.GetIpcSubscriber<string>("MappingTheRealm.GetNavigationStatus");
    private static readonly ICallGateSubscriber<bool> isPathing = Svc.PluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsPathing");
    private static readonly ICallGateSubscriber<object> stop = Svc.PluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop");

    public static bool IsAvailable =>
        PluginDetection.IsPluginLoaded(PluginDetection.MappingTheRealmInternalName) && pathTo.HasFunction && pathToInteractable.HasFunction && pathToTerritory.HasFunction;

    public static bool CanTravelToFlag => IsAvailable && pathToMapFlag.HasFunction && pathToArea.HasFunction;

    /// <summary>Has every call we need and answers one. For status display, so
    /// checked twice a second.</summary>
    public static bool IsWorking
    {
        get
        {
            var now = Environment.TickCount64;
            if (now < nextProbe) return working;
            nextProbe = now + 500;
            return working = Probe();
        }
    }

    private static long nextProbe;
    private static bool working;

    private static bool Probe()
    {
        if (!IsAvailable) return false;
        try { isPathing.InvokeFunc(); return true; }
        catch (Exception ex)
        {
            Svc.Log.Verbose($"[MTR IPC] status check failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Travels to a point in any zone. The task ends on arrival, or faults
    /// with MTR's reason. It waits for the navmesh by itself.</summary>
    public static Task PathTo(uint territory, Vector3 position, MtrOptions? options = null) =>
        Start(() => pathTo.InvokeFunc(territory, position, options));

    /// <summary>Same, ending as soon as it's in the zone. Gets into inn rooms too,
    /// talking to the innkeeper by itself.</summary>
    public static Task PathToTerritory(uint territory) => Start(() => pathToTerritory.InvokeFunc(territory, null));

    /// <summary>Travels to within interaction range of an NPC or object.</summary>
    public static Task PathToInteractable(uint territory, Vector3 position, uint baseId) =>
        Start(() => pathToInteractable.InvokeFunc(territory, position, baseId, 0f, null));

    /// <summary>Same as "/mtr flag": to the current map flag, in any zone.</summary>
    public static Task PathToMapFlag() => Start(() => pathToMapFlag.InvokeFunc());

    /// <summary>To reachable ground within a flat radius of a point in any zone,
    /// whatever its height. Unlike PathToMapFlag it takes options.</summary>
    public static Task PathToArea(uint territory, Vector3 center, float radius, MtrOptions options) =>
        Start(() => pathToArea.InvokeFunc(territory, center, radius, false, options));

    /// <summary>The user's own MTR travel profiles. The built-in ones work by name
    /// too, but MTR doesn't list them.</summary>
    public static string[] GetProfiles()
    {
        try { return getProfiles.HasFunction ? getProfiles.InvokeFunc() : []; }
        catch (Exception ex) { Svc.Log.Verbose($"[MTR IPC] GetProfiles failed: {ex.Message}"); return []; }
    }

    /// <summary>What MTR is doing right now ("Walking", "Flying", ...), or null.</summary>
    public static string? GetStatus()
    {
        try { return getStatus.HasFunction ? getStatus.InvokeFunc() : null; }
        catch (Exception ex) { Svc.Log.Verbose($"[MTR IPC] GetNavigationStatus failed: {ex.Message}"); return null; }
    }

    /// <summary>Cancels a route we started, if it's still going. It ends a moment
    /// later, and MTR refuses a new one until then.</summary>
    public static void StopRoute(Task? route)
    {
        if (route is not { IsCompleted: false } pending) return;
        Stop();
        // Older MTR ignored a stop that arrived before it had registered the route, so ask once more.
        Svc.Framework.RunOnTick(() => { if (!pending.IsCompleted) Stop(); }, TimeSpan.FromMilliseconds(500));
        // Observe the outcome, nobody awaits this task any more.
        pending.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    private static void Stop()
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

/// <summary>Our copy of MTR's MovementOptions (the parts we set). Property names
/// must match its own. Null leaves that one to MTR's settings.</summary>
public sealed class MtrOptions
{
    public string? Profile { get; init; }
    public bool? UseMount { get; init; }
    public bool? UseMountRoulette { get; init; }
    public uint? MountId { get; init; }
    public bool? UseFlight { get; init; }
    public bool? UseSprint { get; init; }
    public bool? UseAetherytes { get; init; }
    public bool? UseAethernet { get; init; }
    public bool? UseWarps { get; init; }
    public bool? UseChocoboPorter { get; init; }
    public int? MinimumGilReserve { get; init; }
    public bool? LandAndDismount { get; init; }
}
