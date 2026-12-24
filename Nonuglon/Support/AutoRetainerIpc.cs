using System;
using Dalamud.Plugin.Ipc;
using ECommons.DalamudServices;

namespace Nonuglon.Support;

/// <summary>The bits of AutoRetainer's IPC we use. Guarded like VnavmeshIpc:
/// a missing or changed AutoRetainer returns false, never throws.</summary>
public static class AutoRetainerIpc
{
    private static readonly ICallGateSubscriber<object> enqueueInitiation = Svc.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.GC.EnqueueInitiation");
    private static readonly ICallGateSubscriber<bool> isBusy = Svc.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.IsBusy");

    private static bool IsLoaded => PluginDetection.IsPluginLoaded(PluginDetection.AutoRetainerInternalName);

    public static bool CanDeliver => IsLoaded && enqueueInitiation.HasAction;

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
        if (!CanDeliver) return false;
        try { isBusy.InvokeFunc(); return true; }
        catch (Exception ex)
        {
            Svc.Log.Verbose($"[AutoRetainer IPC] status check failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Also true while Lifestream is busy, which AutoRetainer counts as its own.</summary>
    public static bool IsBusy()
    {
        if (!IsLoaded) return false;
        try { return isBusy.InvokeFunc(); }
        catch (Exception ex)
        {
            Svc.Log.Verbose($"[AutoRetainer IPC] IsBusy failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Starts its Grand Company loop (spend seals, then Expert Delivery).
    /// You must already be standing at your company's counter.</summary>
    public static bool StartDelivery()
    {
        if (!CanDeliver) return false;
        try { enqueueInitiation.InvokeAction(); return true; }
        catch (Exception ex)
        {
            Svc.Log.Warning($"[AutoRetainer IPC] EnqueueInitiation failed: {ex.Message}");
            return false;
        }
    }
}
