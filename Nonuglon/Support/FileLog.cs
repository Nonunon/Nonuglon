using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Serilog.Events;

namespace Nonuglon.Support;

/// <summary>Our own log file, since dalamud.log stops for good at 100 MB. Holds
/// our lines plus, optionally, those of the plugins we work with. Both come from
/// the event behind /xllog (internal, so by reflection), which only carries what
/// Dalamud's log level lets through. Our Verbose lines skip it, see Verbose().</summary>
public static class FileLog
{
    private const long MaxFileSize = 10 * 1024 * 1024;
    private const int OldFilesKept = 2;
    private const int MaxLineLength = 4000;
    private const string OwnName = "Nonuglon";

    private static readonly HashSet<string> Companions =
    [
        PluginDetection.MappingTheRealmInternalName,
        PluginDetection.VnavmeshInternalName,
        PluginDetection.AutoRetainerInternalName,
        PluginDetection.BossModInternalName,
        PluginDetection.Chat2InternalName,
        "Lifestream", // AutoRetainer's IsBusy covers it too.
        "AetherBags",
        "WrathCombo",
    ];

    private static readonly EventHandler<(string Line, LogEvent LogEvent)> Handler = OnLogLine;
    private static object? sink;
    private static EventInfo? sinkEvent;
    private static BlockingCollection<string>? queue;
    private static Task? writer;

    public static string Folder => Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "logs");

    /// <summary>Why it isn't fully working, or null.</summary>
    public static string? Problem { get; private set; }

    /// <summary>Starts or stops to match the setting.</summary>
    public static void Apply()
    {
        if (Plugin.Configuration.FileLogEnabled) Start();
        else Stop();
    }

    private static void Start()
    {
        if (queue is not null) return;
        Problem = null;
        var folder = Folder;
        var lines = queue = new BlockingCollection<string>(20000);
        writer = Task.Factory.StartNew(() => WriteLoop(lines, folder), TaskCreationOptions.LongRunning);
        Enqueue(LogEventLevel.Information, OwnName, $"===== Log started, v{Plugin.PluginInterface.Manifest.AssemblyVersion} =====");

        try
        {
            var type = typeof(IPluginLog).Assembly.GetType("Dalamud.Logging.Internal.SerilogEventSink", true)!;
            sink = type.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
            sinkEvent = type.GetEvent("LogLine")!;
            sinkEvent.AddEventHandler(sink, Handler);
        }
        catch (Exception ex)
        {
            sink = null;
            Problem = "Can't read Dalamud's log, so only a few of our own lines are saved.";
            Plugin.Log.Error(ex, "[FileLog] Couldn't attach to Dalamud's log.");
        }
    }

    /// <summary>Has to run on unload: a handler left behind keeps this assembly loaded.</summary>
    public static void Stop()
    {
        if (sink is not null) sinkEvent!.RemoveEventHandler(sink, Handler);
        sink = null;
        if (queue is null) return;
        queue.CompleteAdding();
        writer!.Wait(2000);
        queue = null;
        writer = null;
    }

    /// <summary>A Verbose line that reaches our file whatever Dalamud's log level.</summary>
    public static void Verbose(string message)
    {
        Plugin.Log.Verbose(message);
        Enqueue(LogEventLevel.Verbose, OwnName, message);
    }

    /// <summary>Runs on whatever thread logged, for every line of every plugin. Must never log or throw.</summary>
    private static void OnLogLine(object? _, (string Line, LogEvent LogEvent) e)
    {
        try
        {
            var level = e.LogEvent.Level;
            if (level == LogEventLevel.Verbose) return; // Ours were written by Verbose() already.
            if (Property(e.LogEvent, "Dalamud.PluginName") is { } plugin)
            {
                if (plugin == OwnName || (Plugin.Configuration.FileLogCompanions && Companions.Contains(plugin)))
                    Enqueue(level, plugin, WithoutPrefix(e.Line, plugin), e.LogEvent.Timestamp);
            }
            else if (e.Line.Contains(OwnName, StringComparison.Ordinal))
            {
                // Dalamud itself talking about us: loading, unloading, crashes.
                Enqueue(level, "Dalamud", e.Line, e.LogEvent.Timestamp);
            }
        }
        catch { /* A lost line beats breaking someone else's log call. */ }
    }

    /// <summary>Dalamud already starts plugin lines with "[Name] ".</summary>
    private static string WithoutPrefix(string line, string plugin) =>
        line.StartsWith($"[{plugin}] ", StringComparison.Ordinal) ? line[(plugin.Length + 3)..] : line;

    private static string? Property(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: string text } ? text : null;

    private static void Enqueue(LogEventLevel level, string source, string message, DateTimeOffset? time = null)
    {
        if (queue is not { IsAddingCompleted: false } lines) return;
        if (message.Length > MaxLineLength) message = $"{message[..MaxLineLength]}... ({message.Length} characters)";
        var tag = level switch
        {
            LogEventLevel.Verbose => "VRB",
            LogEventLevel.Debug => "DBG",
            LogEventLevel.Information => "INF",
            LogEventLevel.Warning => "WRN",
            LogEventLevel.Error => "ERR",
            _ => "FTL",
        };
        // Full queue: drop the line rather than stall the game. Completed meanwhile: same.
        try { lines.TryAdd($"{time ?? DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{tag}] [{source}] {message}"); }
        catch (InvalidOperationException) { }
    }

    private static void WriteLoop(BlockingCollection<string> lines, string folder)
    {
        StreamWriter? file = null;
        try
        {
            Directory.CreateDirectory(folder);
            file = Open(folder, out var path);
            foreach (var line in lines.GetConsumingEnumerable())
            {
                file.WriteLine(line);
                if (lines.Count == 0) file.Flush();
                if (file.BaseStream.Position < MaxFileSize) continue;
                file.Dispose();
                Rotate(path);
                file = Open(folder, out path);
            }
        }
        catch (Exception ex)
        {
            Problem = $"Stopped writing: {ex.Message}";
            lines.CompleteAdding();
            Plugin.Log.Error(ex, "[FileLog] Stopped writing.");
        }
        finally { file?.Dispose(); }
    }

    /// <summary>A second game client gets its own file.</summary>
    private static StreamWriter Open(string folder, out string path)
    {
        for (var i = 1; ; i++)
        {
            path = Path.Combine(folder, i == 1 ? "Nonuglon.log" : $"Nonuglon-client{i}.log");
            try { return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)); }
            catch (IOException) when (i < 8) { }
        }
    }

    /// <summary>Nonuglon.log becomes .1, .1 becomes .2, and the oldest goes.</summary>
    private static void Rotate(string path)
    {
        for (var i = OldFilesKept; i >= 1; i--)
        {
            var from = i == 1 ? path : Old(path, i - 1);
            if (File.Exists(from)) File.Move(from, Old(path, i), true);
        }
    }

    private static string Old(string path, int number) => Path.ChangeExtension(path, $".{number}.log");
}
