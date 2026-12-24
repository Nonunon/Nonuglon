using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using ECommons.DalamudServices;
using KamiToolKit;

namespace Nonuglon.Support;

/// <summary>Owns KamiToolKit's init/teardown for the whole plugin. Plugin is a
/// plain IDalamudPlugin (sync ctor), but KamiToolKitLibrary.InitializeAsync
/// hops onto the framework thread, so it's kicked off from a pool thread and
/// tweaks that need native nodes wait on <see cref="Ready"/>.</summary>
internal static class KamiToolKitHost
{
    public static Task Ready { get; private set; } = Task.CompletedTask;

    private static bool started;
    private static volatile bool retrying;
    private static CancellationTokenSource? stopping;

    public static void Initialize(IDalamudPluginInterface pluginInterface)
    {
        started = true;
        stopping = new CancellationTokenSource();
        var token = stopping.Token;
        Ready = Task.Run(() => InitializeWithRetries(pluginInterface, token));
        // Otherwise a failed init only surfaces at teardown.
        Ready.ContinueWith(t =>
        {
            Svc.Log.Error(t.Exception!, "KamiToolKit failed to initialize; native UI nodes are unavailable.");
            Svc.Framework.RunOnFrameworkThread(AnnounceFailure);
        }, TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>Ready stays pending across retries, so tweaks waiting on it start
    /// by themselves if a later attempt works.</summary>
    private static async Task InitializeWithRetries(IDalamudPluginInterface pluginInterface, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await KamiToolKitLibrary.InitializeAsync(pluginInterface);
                // Unloaded meanwhile: Dispose has moved on, so tear down from here.
                token.ThrowIfCancellationRequested();
                if (attempt > 0) Svc.Log.Information($"KamiToolKit initialized on retry {attempt}.");
                retrying = false;
                return;
            }
            catch (Exception ex)
            {
                // Undo the half-finished init, so nothing is left over whatever happens next.
                await KamiToolKitLibrary.DisposeAsync();
                if (token.IsCancellationRequested || !HookRetry.IsTransient(ex) || attempt >= HookRetry.Delays.Length)
                {
                    retrying = false;
                    throw;
                }
            }

            retrying = true;
            var delay = HookRetry.Delays[attempt];
            Svc.Log.Warning($"KamiToolKit: no memory free for its hook, retry {attempt + 1}/{HookRetry.Delays.Length} in {delay.TotalSeconds:0}s.");
            await Task.Delay(delay, token);
        }
    }

    private static void AnnounceFailure()
    {
        // Saddlebag Duplicates falls back to its ImGui button; only these labels have no substitute.
        if (started && Plugin.Configuration.DutyFinderModulesEnabled)
            CommandText.Print("Duty Finder Modules can't show its labels: KamiToolKit couldn't start. Restarting the game should fix it.", MessageKind.Failure);
    }

    /// <summary>True once init has given up (not while still running or retrying).</summary>
    public static bool Failed => Ready.IsFaulted || Ready.IsCanceled;

    /// <summary>An attempt failed and another is coming.</summary>
    public static bool Retrying => retrying;

    /// <summary>Call after every tweak using KamiToolKit has been disposed.</summary>
    public static void Dispose()
    {
        if (!started) return;
        started = false;
        stopping?.Cancel();

        try
        {
            if (Svc.Framework.IsInFrameworkUpdateThread)
            {
                // Init can't be waited on from here without deadlocking the thread it needs.
                // One that failed, or is still going, cleans up after itself.
                if (Ready.IsCompletedSuccessfully) KamiToolKitLibrary.Dispose();
            }
            else
            {
                try { Ready.GetAwaiter().GetResult(); }
                catch { return; } // already logged, and cleaned up after itself
                Task.Run(KamiToolKitLibrary.DisposeAsync).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "KamiToolKit teardown failed.");
        }
    }
}
