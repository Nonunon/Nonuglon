using System;
using System.Linq;

namespace Nonuglon.Support;

/// <summary>Shared rules for retrying a hook Dalamud couldn't create. Its hook
/// library sometimes finds no free memory near our code, mostly on a hot reload,
/// and a later try can succeed. Fix pending in goatcorp.Reloaded.Hooks PR 4.</summary>
internal static class HookRetry
{
    /// <summary>Wait before each retry; running out means giving up.</summary>
    public static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
    ];

    /// <summary>Only the out-of-nearby-memory failure is worth retrying. Matched
    /// by name, since the exception's assembly isn't one plugins reference.</summary>
    public static bool IsTransient(Exception? ex) => ex switch
    {
        null => false,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsTransient),
        _ => ex.GetType().Name == "BufferAllocationException" || IsTransient(ex.InnerException),
    };
}
