using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Nonuglon.Support;
using static Nonuglon.Support.CommandText;

namespace Nonuglon.Tweaks;

/// <summary>Walks a circle around where your target stood when the orbit began,
/// so the target can be dropped afterwards. The circle goes to vnavmesh as plain
/// waypoints (Path.MoveTo follows them in straight lines, no pathfinding), one
/// lap at a time, re-issued just before a lap runs out. Ground points are snapped
/// to the navmesh, so walls dent the circle instead of blocking it.</summary>
public unsafe class Orbit : TweakBase
{
    public override string Name => "Orbit";
    public override string Description => "Walks (or flies) in a circle around where your target was, even after you untarget it. Requires the vnavmesh plugin.";
    public override TweakCategory Category => TweakCategory.Travel;

    public override bool ConfigEnabled
    {
        get => Plugin.Configuration.OrbitEnabled;
        set => Plugin.Configuration.OrbitEnabled = value;
    }

    public override string[] CommandNames => ["orbit"];

    public override string[] UsageLines =>
        Enabled
            ? [..base.UsageLines,
               "/Nonuglon orbit <go|stop|reverse>",
               "/Nonuglon orbit face <on|off|toggle>",
               "/Nonuglon orbit radius <yalms|auto>"]
            : base.UsageLines;

    private const float MinRadius = 2f;
    private const float MaxRadius = 50f;
    // Roughly this many yalms of arc between waypoints.
    private const float ArcStep = 2f;
    // Re-issue the next lap once this few waypoints are left, so it never pauses.
    private const int RefillAt = 3;
    private const long StartGraceMs = 1000;
    private const long StuckTimeoutMs = 6000;
    private const float StuckMoveDistance = 1f;

    private bool running;
    private Vector3 center;
    private float radius;
    private bool flying;
    private uint runTerritory;
    private long issuedAt;
    private Vector3 lastIssuedEnd;
    private Vector3 progressPos;
    private long progressAt;
    private string centerName = string.Empty;

    public bool IsRunning => running;

    protected override void Enable() { }

    protected override void Disable() => Finish("tweak disabled", quiet: true);

    public override bool HasWarning => Enabled && !VnavmeshIpc.IsLoaded;

    public override void HandleCommand(string[] args)
    {
        if (!Enabled || args.Length == 0) { base.HandleCommand(args); return; }

        var config = Plugin.Configuration;
        switch (args[0].ToLowerInvariant())
        {
            case "go":
            case "start":
                Start();
                return;
            case "stop":
                if (running) Finish("stopped by command");
                else Print($"{Name}: nothing running.");
                return;
            case "reverse":
                Reverse();
                Print($"{Name}: now going {DirectionName}.");
                return;
            case "face":
                if (args.Length < 2 || !ResolveBool(args[1], config.OrbitFaceCenter, out var face))
                {
                    Print("Usage: /Nonuglon orbit face <on|off|toggle>");
                    return;
                }
                config.OrbitFaceCenter = face;
                config.Save();
                Print($"{Name}: face the center {(face ? "on" : "off")}.");
                return;
            case "radius":
                if (args.Length >= 2 && args[1].Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    config.OrbitRadius = 0f;
                    config.Save();
                    Print($"{Name}: radius is your distance from the target when the orbit starts.");
                    return;
                }
                if (args.Length < 2 || !float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var r) || r < MinRadius || r > MaxRadius)
                {
                    Print($"Usage: /Nonuglon orbit radius <{MinRadius:0}-{MaxRadius:0}|auto>");
                    return;
                }
                config.OrbitRadius = r;
                config.Save();
                Print($"{Name}: radius set to {r:0.#}y{(running ? " (applies to the next orbit)" : "")}.");
                return;
            default:
                base.HandleCommand(args);
                return;
        }
    }

    private static string DirectionName => Plugin.Configuration.OrbitClockwise ? "clockwise" : "counterclockwise";

    // -- Run lifecycle --

    /// <summary>Freezes the current target's position as the center. "go" while
    /// running re-centers on whatever is targeted now.</summary>
    private void Start()
    {
        if (!VnavmeshIpc.IsLoaded) { Print($"{Name}: vnavmesh isn't loaded.", MessageKind.Failure); return; }
        if (!VnavmeshIpc.IsReady()) { Print($"{Name}: vnavmesh's navmesh isn't ready yet.", MessageKind.Failure); return; }
        var player = Svc.Objects.LocalPlayer;
        if (player is null) { Print($"{Name}: not available right now.", MessageKind.Failure); return; }
        var target = Svc.Targets.Target;
        if (target is null || target.Address == player.Address) { Print($"{Name}: target something first.", MessageKind.Failure); return; }
        if (!running && (VnavmeshIpc.IsPathRunning() || VnavmeshIpc.IsPathfindInProgress()))
        {
            Print($"{Name}: vnavmesh is already busy.", MessageKind.Failure);
            return;
        }

        center = target.Position;
        centerName = target.Name.TextValue;
        var fixedRadius = Plugin.Configuration.OrbitRadius;
        radius = Math.Clamp(fixedRadius > 0 ? fixedRadius : FlatDistance(player.Position, center), MinRadius, MaxRadius);
        flying = Svc.Condition[ConditionFlag.InFlight] || Svc.Condition[ConditionFlag.Diving];
        runTerritory = Svc.ClientState.TerritoryType;

        if (!IssueLap(player.Position)) { Finish("couldn't place the circle on the navmesh"); return; }

        if (!running)
        {
            running = true;
            Svc.Framework.Update -= OnUpdate;
            Svc.Framework.Update += OnUpdate;
        }
        Print($"{Name}: circling {centerName} at {radius:0.#}y, {DirectionName}{(flying ? ", flying" : "")}.");
    }

    private void Reverse()
    {
        var config = Plugin.Configuration;
        config.OrbitClockwise = !config.OrbitClockwise;
        config.Save();
        if (running && Svc.Objects.LocalPlayer is { } player && !IssueLap(player.Position))
            Finish("couldn't place the circle on the navmesh");
    }

    /// <summary>One lap of waypoints starting just ahead of where the player is
    /// on the circle. X is east and Z is south, so a rising angle runs clockwise
    /// on a north-up map.</summary>
    private bool IssueLap(Vector3 from)
    {
        var count = Math.Clamp((int)MathF.Ceiling(MathF.Tau * radius / ArcStep), 12, 72);
        var step = MathF.Tau / count * (Plugin.Configuration.OrbitClockwise ? 1 : -1);
        var start = MathF.Atan2(from.Z - center.Z, from.X - center.X);

        var points = new List<Vector3>(count + RefillAt);
        var y = from.Y;
        for (var i = 1; i <= count + RefillAt; i++)
        {
            var a = start + step * i;
            var p = new Vector3(center.X + radius * MathF.Cos(a), y, center.Z + radius * MathF.Sin(a));
            if (!flying)
            {
                // Seeded at the last point's height so slopes are followed.
                if (VnavmeshIpc.NearestPointReachable(p, 1.5f, 10f) is not { } snapped) continue;
                p = snapped;
                y = p.Y;
            }
            points.Add(p);
        }
        if (points.Count < count / 2) return false;

        if (!VnavmeshIpc.MoveTo(points, flying)) return false;
        lastIssuedEnd = points[^1];
        issuedAt = progressAt = Environment.TickCount64;
        progressPos = from;
        Svc.Log.Debug($"[Orbit] lap of {points.Count}/{count + RefillAt} points, r={radius:F1}, fly={flying}");
        return true;
    }

    private void Finish(string reason, bool quiet = false)
    {
        if (!running) return;
        running = false;
        Svc.Framework.Update -= OnUpdate;
        VnavmeshIpc.Stop();
        Svc.Log.Debug($"[Orbit] finished: {reason}");
        var stopped = reason is "stopped by command" or "stopped from config window";
        if (!quiet) Print($"{Name}: {reason}.", stopped ? MessageKind.Reply : MessageKind.Failure);
    }

    private void OnUpdate(IFramework framework)
    {
        try { Tick(); }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[Orbit] Tick threw, stopping.");
            Finish("error, see /xllog");
        }
    }

    private void Tick()
    {
        var player = Svc.Objects.LocalPlayer;
        if (player is null || player.IsDead || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]
            || Svc.ClientState.TerritoryType != runTerritory)
        { Finish("interrupted (zoning or died)"); return; }

        var now = Environment.TickCount64;
        var pos = player.Position;

        // A flying circle can't be walked: landing or dismounting ends it.
        if (flying && !Svc.Condition[ConditionFlag.InFlight] && !Svc.Condition[ConditionFlag.Diving]) { Finish("landed"); return; }

        if (!VnavmeshIpc.IsPathRunning())
        {
            if (now - issuedAt < StartGraceMs) return;
            // Moving yourself (with vnavmesh set to cancel on input) or /vnav stop lands here.
            Finish("vnavmesh stopped moving");
            return;
        }

        var waypoints = VnavmeshIpc.ListWaypoints();
        if (waypoints is { Count: > 0 } && Vector3.DistanceSquared(waypoints[^1], lastIssuedEnd) > 0.01f)
        {
            Finish("another path took over");
            return;
        }

        if (Vector3.Distance(pos, progressPos) >= StuckMoveDistance) { progressPos = pos; progressAt = now; }
        else if (now - progressAt >= StuckTimeoutMs) { Finish($"stuck, no progress for {StuckTimeoutMs / 1000}s"); return; }

        if (waypoints is { } list && list.Count <= RefillAt && !IssueLap(pos))
        {
            Finish("couldn't place the circle on the navmesh");
            return;
        }

        if (Plugin.Configuration.OrbitFaceCenter) FaceCenter(player.Address, pos);
    }

    /// <summary>Experimental: turns the character toward the center every frame.
    /// vnavmesh steers relative to the character's facing (standard mode) or the
    /// camera (legacy), so the movement itself stays on the circle either way.</summary>
    private void FaceCenter(nint address, Vector3 pos)
    {
        var dx = center.X - pos.X;
        var dz = center.Z - pos.Z;
        if (dx * dx + dz * dz < 0.01f) return;
        ((GameObject*)address)->SetRotation(MathF.Atan2(dx, dz));
    }

    private static float FlatDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    // -- Config UI --

    public override void DrawOptions()
    {
        var config = Plugin.Configuration;

        if (!VnavmeshIpc.IsLoaded)
        {
            ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX());
            ImGui.TextColored(UiColors.Warning, "vnavmesh not detected - this tweak has no effect until it's installed and loaded.");
            ImGui.PopTextWrapPos();
        }

        var clockwise = config.OrbitClockwise;
        if (ImGui.Checkbox("Clockwise##Orbit", ref clockwise)) Reverse();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("As seen from above with north up. Off: counterclockwise. Changes a running orbit at once.");

        var face = config.OrbitFaceCenter;
        if (ImGui.Checkbox("Face the center (experimental)##Orbit", ref face))
        {
            config.OrbitFaceCenter = face;
            config.Save();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Keeps turning your character toward the center while orbiting, so you strafe around it. The game also turns you toward where you're running, so this may look jittery.");

        var autoRadius = config.OrbitRadius <= 0;
        if (ImGui.Checkbox("Radius from your distance to the target##Orbit", ref autoRadius))
        {
            config.OrbitRadius = autoRadius ? 0f : 10f;
            config.Save();
        }
        if (!autoRadius)
        {
            var r = config.OrbitRadius;
            ImGui.SetNextItemWidth(250f * ImGuiHelpers.GlobalScale);
            if (ImGui.SliderFloat("Radius (y)##Orbit", ref r, MinRadius, MaxRadius, "%.1f"))
            {
                config.OrbitRadius = r;
                config.Save();
            }
        }

        if (!Enabled) return;
        ImGui.Spacing();
        if (ImGui.Button((running ? "Re-center on target" : "Orbit target") + "##Orbit")) Start();
        if (running)
        {
            ImGui.SameLine();
            if (ImGui.Button("Stop##Orbit")) Finish("stopped from config window");
            ImGui.SameLine();
            ImGui.TextDisabled($"Circling {centerName}, {radius:0.#}y, {DirectionName}.");
        }
    }
}
