using System;
using System.Threading;
using ECommons.DalamudServices;
using Nonuglon.Support;
using static Nonuglon.Support.CommandText;

namespace Nonuglon.Tweaks;

/// <summary>Minimal base for a self-contained tweak: its own on/off switch,
/// hooks itself into the game, cleans up after itself. Deliberately lighter
/// than ffxiv-bundleoftweaks' Tweak&lt;T&gt; system - no reflection-driven
/// config UI, no attribute-based hook generation.</summary>
public abstract class TweakBase : IDisposable
{
    public abstract string Name { get; }
    public abstract string Description { get; }
    /// <summary>Sidebar group the config window lists this tweak under.</summary>
    public abstract TweakCategory Category { get; }
    public bool Enabled { get; private set; }

    /// <summary>Switched on, but the last attempt to start it failed.</summary>
    public bool StartFailed { get; private set; }

    /// <summary>StartFailed, with another automatic attempt still to come.</summary>
    public bool Retrying => retryCts != null;

    private CancellationTokenSource? retryCts;
    private int retriesUsed;

    /// <summary>Persisted on/off flag, backed by its own Configuration property.
    /// Owning it here (not in Plugin.cs/ConfigWindow.cs) is what lets
    /// EnableTweak, the config checkbox, and HandleCommand share one code path.</summary>
    public abstract bool ConfigEnabled { get; set; }

    /// <summary>Chat command names routing "/Nonuglon &lt;name&gt; ..." to
    /// HandleCommand; first entry is canonical, rest are aliases. Empty by
    /// default - still toggleable from the config window, just not chat.</summary>
    public virtual string[] CommandNames => [];

    /// <summary>Usage line(s) shown by "/Nonuglon help". Override alongside
    /// HandleCommand to document extra subcommands - see AutoPillion.</summary>
    public virtual string[] UsageLines => CommandNames.Length == 0 ? [] : [$"/Nonuglon {CommandNames[0]} <on|off|toggle>"];

    /// <summary>Handles "/Nonuglon &lt;name&gt; ..." - args excludes the command
    /// name itself. Default is a plain on/off/toggle over ConfigEnabled;
    /// override for extra subcommands, falling back to base.HandleCommand.</summary>
    public virtual void HandleCommand(string[] args)
    {
        if (args.Length == 0 || !ResolveBool(args[0], ConfigEnabled, out var enabled))
        {
            Print($"Usage: /Nonuglon {CommandNames[0]} <on|off|toggle>");
            return;
        }

        // Turning off a tweak that failed to start is a change worth confirming too.
        var previous = Enabled || (!enabled && StartFailed);
        SetEnabled(enabled);
        if (enabled && !Enabled)
            Print(Retrying ? $"{Name}: couldn't start yet, retrying." : $"{Name}: failed to enable, see /xllog for details.", MessageKind.Failure);
        else
            ReportStateChange(Name, previous, Enabled);
    }

    /// <summary>The single path for turning a tweak on or off (chat command and
    /// config window): persists the request, applies it, and leaves Enabled
    /// reflecting what actually happened.</summary>
    public void SetEnabled(bool enabled)
    {
        ConfigEnabled = enabled;
        Plugin.Configuration.Save();
        if (enabled) EnableTweak(announceFailure: false);
        else DisableTweak();
    }

    /// <summary>announceFailure is off when the caller shows the failure itself.
    /// Running out of retries is always announced, since that comes later.</summary>
    public void EnableTweak(bool announceFailure = true)
    {
        if (Enabled) return;
        CancelRetry();
        retriesUsed = 0;
        TryEnable(announceFailure);
    }

    // One tweak failing to hook shouldn't take the whole plugin down with it.
    // Enable() can run again after a retry, so anything that can throw goes first in it.
    private void TryEnable(bool announceFailure)
    {
        try
        {
            Enable();
            Enabled = true;
            StartFailed = false;
            if (retriesUsed > 0) Svc.Log.Information($"[{Name}] Started on retry {retriesUsed}.");
        }
        catch (Exception ex)
        {
            StartFailed = true;
            if (HookRetry.IsTransient(ex) && retriesUsed < HookRetry.Delays.Length)
            {
                ScheduleRetry();
                return;
            }

            Svc.Log.Error(ex, $"[{Name}] Failed to enable, leaving it off.");
            if (announceFailure || retriesUsed > 0)
                Print($"{Name} couldn't start. Try again from /Nonuglon, or restart the game.", MessageKind.Failure);
        }
    }

    private void ScheduleRetry()
    {
        var delay = HookRetry.Delays[retriesUsed++];
        Svc.Log.Warning($"[{Name}] No memory free for its hook, retry {retriesUsed}/{HookRetry.Delays.Length} in {delay.TotalSeconds:0}s.");
        var cts = retryCts = new CancellationTokenSource();
        Svc.Framework.RunOnTick(() =>
        {
            if (cts.IsCancellationRequested) return;
            retryCts = null;
            cts.Dispose();
            TryEnable(announceFailure: true);
        }, delay, cancellationToken: cts.Token);
    }

    private void CancelRetry()
    {
        retryCts?.Cancel();
        retryCts = null;
    }

    public void DisableTweak()
    {
        CancelRetry();
        StartFailed = false;
        if (!Enabled) return;

        try
        {
            Disable();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{Name}] Failed to disable cleanly.");
        }
        finally
        {
            Enabled = false;
        }
    }

    protected abstract void Enable();
    protected abstract void Disable();

    /// <summary>Draws this tweak's extra options in the config window, indented
    /// under its checkbox. Default no-op; keeps ConfigWindow.cs tweak-agnostic.</summary>
    public virtual void DrawOptions() { }

    /// <summary>True when enabled but not actually working (e.g. a required
    /// companion plugin isn't loaded) - drives a warning-colored status dot.
    /// Note: Enable() must not throw on the condition this checks, or Enabled
    /// stays false and this becomes unreachable (see EstateTeleportation.cs).</summary>
    public virtual bool HasWarning => false;

    public virtual void Dispose() => DisableTweak();
}
