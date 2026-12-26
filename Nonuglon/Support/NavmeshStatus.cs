using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Nonuglon.Support;

/// <summary>The vnavmesh / MappingTheRealm status dots at the top of the options
/// of every tweak that needs one of them. Green answers our calls, grey is off
/// (or idle) while the other one covers, yellow is a problem.</summary>
public static class NavmeshStatus
{
    internal static readonly Vector4 Broken = new(1f, 0.85f, 0.2f, 1f);

    public static void Draw()
    {
        var working = VnavmeshIpc.IsWorking;
        var vnav = VnavmeshIpc.VnavmeshLoaded;
        var mtr = VnavmeshIpc.MappingTheRealmLoaded;

        if (vnav)
            Dot("vnavmesh", working ? UiColors.Enabled : Broken, working
                ? $"Working, and the one in use.{MeshNote}"
                : "Loaded, but not answering properly. Try reloading or updating it.");
        // Off with MappingTheRealm on but not answering: that's its dot's problem to show.
        else
            Dot("vnavmesh", working || mtr ? null : Broken, working
                ? "Off, MappingTheRealm is covering for it."
                : mtr ? "Off." : "Off, and nothing is covering for it.");

        ImGui.SameLine(0, ImGui.GetStyle().ItemSpacing.X * 2);

        if (mtr && !vnav)
            Dot("MappingTheRealm", working ? UiColors.Enabled : Broken, working
                ? $"Working, and the one in use.{MeshNote}"
                : "Loaded, but its vnavmesh IPC is off or incomplete and nothing is covering for it. Try \"/mtr vnavipc on\", or updating it.");
        else
            Dot("MappingTheRealm", working ? null : Broken, working
                ? mtr ? "On, but vnavmesh is the one in use." : "Off, vnavmesh is covering for it."
                : mtr ? "On, but it can't cover for vnavmesh while that is loaded. Turn vnavmesh off to use this instead."
                : "Off, and nothing is covering for it.");

        if (!working)
        {
            ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX());
            ImGui.TextColored(UiColors.Warning, VnavmeshIpc.ProblemHint);
            ImGui.PopTextWrapPos();
        }
        ImGui.Spacing();
    }

    private static string MeshNote => VnavmeshIpc.IsReady() ? "" : " This zone's navmesh isn't ready yet.";

    /// <summary>Dot for one plugin a tweak needs: green answers our calls, yellow
    /// is loaded but doesn't, hollow grey is off or not installed.</summary>
    internal static void DrawPlugin(string label, string plugin, string internalName, bool working, string role)
    {
        var loaded = PluginDetection.IsPluginLoaded(internalName);
        var state = working ? "Working."
            : loaded ? "Loaded, but not answering properly. Try reloading or updating it."
            : PluginDetection.IsPluginInstalled(internalName) ? "Installed, but turned off." : "Not installed.";
        Dot(label, working ? UiColors.Enabled : loaded ? Broken : null, $"{plugin}: {state}\n{role}");
    }

    /// <summary>No color: the hollow grey "off" dot.</summary>
    internal static void Dot(string name, Vector4? color, string tip)
    {
        ImGui.BeginGroup();
        ImGui.TextColored(color ?? UiColors.Disabled, color is null ? "\u25cb" : "\u25cf");
        ImGui.SameLine();
        ImGui.TextUnformatted(name);
        ImGui.EndGroup();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
    }
}
