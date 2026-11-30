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
               "/Nonuglon orbit preview <on|off|toggle>",
               "/Nonuglon orbit face <on|off|toggle>",
               $"/Nonuglon orbit radius <{MinRadius:0}-{MaxRadius:0}|auto>",
               $"/Nonuglon orbit points <{MinPoints}-{MaxPoints}|auto>"]
            : base.UsageLines;

    private const float MinRadius = 2f;
    private const float MaxRadius = 50f;
    private const int MinPoints = 8;
    private const int MaxPoints = 180;
    // Auto point count: roughly this many yalms of arc between waypoints.
    private const float ArcStep = 2f;
    // Re-issue the next lap once this few waypoints are left, so it never pauses.
    private const int RefillAt = 3;
    private const long StartGraceMs = 1000;
    private const long StuckTimeoutMs = 6000;
    private const float StuckMoveDistance = 1f;
    // The preview snaps every point through vnavmesh IPC, so don't redo it every frame.
    private const long PreviewRefreshMs = 200;

    private bool running;
    private Vector3 center;
    private float radius;
    private bool flying;
    private uint runTerritory;
    private long issuedAt;
    private List<Vector3> lastLap = [];
    private Vector3 progressPos;
    private long progressAt;
    private string centerName = string.Empty;

    // Preview is runtime only, so a restart never leaves a ring drawn.
    private bool previewOn;
    private List<Vector3> previewRing = [];
    private Vector3? previewCenter;
    private long nextPreviewAt;

    public bool IsRunning => running;

    protected override void Enable()
    {
        Svc.PluginInterface.UiBuilder.Draw -= OnDraw;
        Svc.PluginInterface.UiBuilder.Draw += OnDraw;
    }

    protected override void Disable()
    {
        Svc.PluginInterface.UiBuilder.Draw -= OnDraw;
        previewOn = false;
        Finish("tweak disabled", quiet: true);
    }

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
            case "preview":
                if (args.Length < 2 || !ResolveBool(args[1], previewOn, out var preview))
                {
                    Print("Usage: /Nonuglon orbit preview <on|off|toggle>");
                    return;
                }
                SetPreview(preview);
                Print($"{Name}: preview {(preview ? "on" : "off")}.");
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
                if (args.Length >= 2 && IsAuto(args[1]))
                {
                    SetRadius(0f);
                    Print($"{Name}: radius is your distance from the target when the orbit starts.");
                    return;
                }
                if (args.Length < 2 || !float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var r) || r < MinRadius || r > MaxRadius)
                {
                    Print($"Usage: /Nonuglon orbit radius <{MinRadius:0}-{MaxRadius:0}|auto>");
                    return;
                }
                SetRadius(r);
                Print($"{Name}: radius set to {r:0.#}y.");
                return;
            case "points":
                if (args.Length >= 2 && IsAuto(args[1]))
                {
                    SetPoints(0);
                    Print($"{Name}: points per lap picked from the radius.");
                    return;
                }
                if (args.Length < 2 || !int.TryParse(args[1], out var n) || n < MinPoints || n > MaxPoints)
                {
                    Print($"Usage: /Nonuglon orbit points <{MinPoints}-{MaxPoints}|auto>");
                    return;
                }
                SetPoints(n);
                Print($"{Name}: {n} points per lap.");
                return;
            default:
                base.HandleCommand(args);
                return;
        }
    }

    private static bool IsAuto(string s) => s.Equals("auto", StringComparison.OrdinalIgnoreCase);

    private static string DirectionName => Plugin.Configuration.OrbitClockwise ? "clockwise" : "counterclockwise";

    // -- Settings that also reshape a running orbit --

    private void Reverse()
    {
        var config = Plugin.Configuration;
        config.OrbitClockwise = !config.OrbitClockwise;
        config.Save();
        Reissue();
    }

    /// <summary>0 = auto. A fixed radius applies to a running orbit at once;
    /// switching to auto keeps the running one as it is.</summary>
    private void SetRadius(float r)
    {
        Plugin.Configuration.OrbitRadius = r;
        Plugin.Configuration.Save();
        if (r <= 0 || !running) return;
        radius = r;
        Reissue();
    }

    private void SetPoints(int n)
    {
        Plugin.Configuration.OrbitPoints = n;
        Plugin.Configuration.Save();
        Reissue();
    }

    private void SetPreview(bool on)
    {
        previewOn = on;
        nextPreviewAt = 0;
    }

    private void Reissue()
    {
        nextPreviewAt = 0;
        if (running && Svc.Objects.LocalPlayer is { } player && !IssueLap(player.Position))
            Finish("couldn't place the circle on the navmesh");
    }

    private static int PointCount(float r)
    {
        var configured = Plugin.Configuration.OrbitPoints;
        return configured > 0
            ? Math.Clamp(configured, MinPoints, MaxPoints)
            : Math.Clamp((int)MathF.Ceiling(MathF.Tau * r / ArcStep), 12, 72);
    }

    private static float RadiusFor(Vector3 playerPos, Vector3 c)
    {
        var fixedRadius = Plugin.Configuration.OrbitRadius;
        return Math.Clamp(fixedRadius > 0 ? fixedRadius : FlatDistance(playerPos, c), MinRadius, MaxRadius);
    }

    private static bool IsFlying => Svc.Condition[ConditionFlag.InFlight] || Svc.Condition[ConditionFlag.Diving];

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
        radius = RadiusFor(player.Position, center);
        flying = IsFlying;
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

    /// <summary>Points on the circle from angle start, steps of step radians.
    /// Ground points are snapped to reachable navmesh, each seeded at the
    /// previous point's height so slopes are followed; unsnappable ones are dropped.</summary>
    private static List<Vector3> BuildRing(Vector3 c, float r, float start, float step, int n, float refY, bool fly)
    {
        var points = new List<Vector3>(n);
        var y = refY;
        for (var i = 0; i < n; i++)
        {
            var a = start + step * i;
            var p = new Vector3(c.X + r * MathF.Cos(a), y, c.Z + r * MathF.Sin(a));
            if (!fly)
            {
                if (VnavmeshIpc.NearestPointReachable(p, 1.5f, 10f) is not { } snapped) continue;
                p = snapped;
                y = p.Y;
            }
            points.Add(p);
        }
        return points;
    }

    /// <summary>One lap starting just ahead of where the player is on the circle.
    /// X is east and Z is south, so a rising angle runs clockwise on a north-up map.</summary>
    private bool IssueLap(Vector3 from)
    {
        var count = PointCount(radius);
        var step = MathF.Tau / count * (Plugin.Configuration.OrbitClockwise ? 1 : -1);
        var start = MathF.Atan2(from.Z - center.Z, from.X - center.X) + step;

        var points = BuildRing(center, radius, start, step, count + RefillAt, from.Y, flying);
        if (points.Count < count / 2) return false;
        if (!VnavmeshIpc.MoveTo(points, flying)) return false;

        lastLap = points;
        issuedAt = progressAt = Environment.TickCount64;
        progressPos = from;
        Svc.Log.Debug($"[Orbit] lap of {points.Count}/{count + RefillAt} points, r={radius:F1}, fly={flying}");
        return true;
    }

    private void Finish(string reason, bool quiet = false)
    {
        if (!running) return;
        running = false;
        lastLap = [];
        nextPreviewAt = 0;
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
        if (flying && !IsFlying) { Finish("landed"); return; }

        if (!VnavmeshIpc.IsPathRunning())
        {
            if (now - issuedAt < StartGraceMs) return;
            // Moving yourself (with vnavmesh set to cancel on input) or /vnav stop lands here.
            Finish("vnavmesh stopped moving");
            return;
        }

        var waypoints = VnavmeshIpc.ListWaypoints();
        if (waypoints is { Count: > 0 } && lastLap.Count > 0 && Vector3.DistanceSquared(waypoints[^1], lastLap[^1]) > 0.01f)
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

    // -- Preview overlay --

    /// <summary>Before an orbit: the circle it would walk around the current
    /// target, snapped the same way. During one: the lap vnavmesh is following.</summary>
    private void RefreshPreview()
    {
        if (running) { previewRing = lastLap; previewCenter = center; return; }

        previewRing = [];
        previewCenter = null;
        var player = Svc.Objects.LocalPlayer;
        var target = Svc.Targets.Target;
        if (player is null || target is null || target.Address == player.Address) return;

        var c = target.Position;
        var r = RadiusFor(player.Position, c);
        var count = PointCount(r);
        var step = MathF.Tau / count * (Plugin.Configuration.OrbitClockwise ? 1 : -1);
        var fly = IsFlying;
        previewCenter = c;
        // Off-mesh points can't be snapped without vnavmesh; show the bare circle then.
        var snap = !fly && VnavmeshIpc.IsLoaded && VnavmeshIpc.IsReady();
        previewRing = BuildRing(c, r, 0f, step, count, fly ? player.Position.Y : c.Y, !snap);
    }

    private void OnDraw()
    {
        if (!previewOn) return;
        try
        {
            var now = Environment.TickCount64;
            if (now >= nextPreviewAt)
            {
                nextPreviewAt = now + PreviewRefreshMs;
                RefreshPreview();
            }
            DrawRing();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[Orbit] preview draw threw, turning the preview off.");
            previewOn = false;
        }
    }

    private void DrawRing()
    {
        if (previewRing.Count == 0) return;
        var drawList = ImGui.GetBackgroundDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        var color = ImGui.GetColorU32(running ? UiColors.Enabled : UiColors.Header);
        var markColor = ImGui.GetColorU32(running ? UiColors.Enabled : UiColors.Warning);

        // A running lap overlaps itself by RefillAt points, so only close the preview.
        var segments = running ? previewRing.Count - 1 : previewRing.Count;
        for (var i = 0; i < segments; i++)
        {
            var a = previewRing[i];
            var b = previewRing[(i + 1) % previewRing.Count];
            // The return value is false behind the camera, where the projection is garbage.
            if (Svc.GameGui.WorldToScreen(a, out var sa, out _) && Svc.GameGui.WorldToScreen(b, out var sb, out _))
                drawList.AddLine(sa, sb, color, 2f * scale);
        }
        foreach (var p in previewRing)
            if (Svc.GameGui.WorldToScreen(p, out var s, out _))
                drawList.AddCircleFilled(s, 3f * scale, markColor);

        if (previewCenter is { } c && Svc.GameGui.WorldToScreen(c, out var sc, out _))
            drawList.AddCircle(sc, 5f * scale, color, 0, 2f * scale);
    }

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

        ImGui.Spacing();
        if (Enabled)
        {
            if (ImGui.Button((previewOn ? "Hide preview" : "Preview") + "##Orbit")) SetPreview(!previewOn);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Draws the circle around your target before you start (yellow), and the lap being walked while orbiting (green).");
            ImGui.SameLine();
            if (ImGui.Button((running ? "Re-center on target" : "Orbit target") + "##Orbit")) Start();
            if (running)
            {
                ImGui.SameLine();
                if (ImGui.Button("Stop##Orbit")) Finish("stopped from config window");
            }
        }

        DrawShapeControls();

        if (!Enabled) return;
        if (running)
            ImGui.TextDisabled($"Circling {centerName}, {radius:0.#}y, {DirectionName}.");
        else if (previewOn && previewCenter is null)
            ImGui.TextDisabled("Target something to see its circle.");
    }

    /// <summary>Radius and points as steppers that start from what the circle
    /// would be right now (auto values included), so a 3y / 16-point auto circle
    /// can be nudged to 7y / 32 points. Editing an auto value pins it.</summary>
    private void DrawShapeControls()
    {
        var config = Plugin.Configuration;
        var scale = ImGuiHelpers.GlobalScale;
        var effectiveRadius = EffectiveRadius();

        var r = effectiveRadius ?? (config.OrbitRadius > 0 ? config.OrbitRadius : 10f);
        ImGui.SetNextItemWidth(150f * scale);
        if (ImGui.InputFloat("Radius (y)##Orbit", ref r, 0.5f, 1f, "%.1f", ImGuiInputTextFlags.EnterReturnsTrue))
            SetRadius(Math.Clamp(MathF.Round(r, 1), MinRadius, MaxRadius));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{MinRadius:0} to {MaxRadius:0}y. -/+ step 0.5y (1y with Ctrl), or type a value and press Enter. Changes a running orbit at once.");
        ImGui.SameLine();
        DrawAutoButton("RadiusAuto", config.OrbitRadius <= 0, () => SetRadius(0f),
            "Use your distance from the target when the orbit starts.");

        var n = PointCount(effectiveRadius ?? r);
        ImGui.SetNextItemWidth(150f * scale);
        if (ImGui.InputInt("Points per lap##Orbit", ref n, 1, 4, "%d", ImGuiInputTextFlags.EnterReturnsTrue))
            SetPoints(Math.Clamp(n, MinPoints, MaxPoints));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{MinPoints} to {MaxPoints}. More points make a rounder circle. -/+ step 1 (4 with Ctrl), or type and press Enter. Changes a running orbit at once.");
        ImGui.SameLine();
        DrawAutoButton("PointsAuto", config.OrbitPoints <= 0, () => SetPoints(0),
            "About one point every 2y of the circle (12 to 72).");
    }

    /// <summary>"Auto" when already auto (greyed), else a button that resets to auto.</summary>
    private static void DrawAutoButton(string id, bool isAuto, Action reset, string tip)
    {
        if (isAuto) ImGui.TextDisabled("(auto)");
        else if (ImGui.SmallButton($"Auto##Orbit{id}")) reset();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
    }

    /// <summary>The radius the circle has (running) or would have around the
    /// current target; null with no target and auto radius.</summary>
    private float? EffectiveRadius()
    {
        if (running) return radius;
        var player = Svc.Objects.LocalPlayer;
        var target = Svc.Targets.Target;
        if (player is null || target is null || target.Address == player.Address)
            return Plugin.Configuration.OrbitRadius > 0 ? Plugin.Configuration.OrbitRadius : null;
        return RadiusFor(player.Position, target.Position);
    }
}
