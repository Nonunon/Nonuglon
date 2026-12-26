using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using Nonuglon.Support;
using static Nonuglon.Support.CommandText;

namespace Nonuglon.Tweaks;

/// <summary>The "MappingTheRealm does everything" mode: one route from here to
/// the flag in any zone, MTR picking the landing spot, mount and transport. This
/// only starts it, stops it and reports how it ended. With no options set it's
/// exactly "/mtr flag"; MTR's flag call takes none, so setting any switches to
/// its area call around the flag.</summary>
public unsafe partial class NavigateFlag
{
    private static bool MtrMode => Plugin.Configuration.NavigateFlagUseMtr;

    // Kept after a run ends: MTR refuses a new route until a stopped one has wound down.
    private Task? mtrRoute;
    private bool mtrRunning;
    private bool mtrRestart;

    private void StartMtr()
    {
        if (mtrRunning && !Plugin.Configuration.NavigateFlagRestartOnGo) { Print($"{Name}: already running, use \"stop\" first.", MessageKind.Failure); return; }
        if (!MappingTheRealmIpc.CanTravelToFlag) { Print($"{Name}: needs MappingTheRealm, and it isn't available.", MessageKind.Failure); return; }
        if (Svc.Objects.LocalPlayer is not { IsDead: false }) { Print($"{Name}: not available right now.", MessageKind.Failure); return; }
        if (FlagProblem() is { } problem) { Print($"{Name}: {problem}.", MessageKind.Failure); return; }

        mtrRunning = true;
        Svc.Framework.Update -= OnMtrUpdate;
        Svc.Framework.Update += OnMtrUpdate;

        if (mtrRoute is { IsCompleted: false })
        {
            // Retargeting, or the last run is still stopping: go once it has ended.
            mtrRestart = true;
            MappingTheRealmIpc.StopRoute(mtrRoute);
            return;
        }
        BeginMtrRoute();
    }

    private void BeginMtrRoute()
    {
        mtrRestart = false;
        if (FlagProblem() is { } problem) { FinishMtr(problem); return; }

        var marker = AgentMap.Instance()->FlagMapMarkers[0];
        var options = BuildMtrOptions();
        Svc.Log.Debug($"[NavFlag] MTR route to zone {marker.TerritoryId} ({marker.XFloat:F1}, {marker.YFloat:F1}), {(options is null ? "MTR's settings" : "own options")}");
        // The height is ignored, 100 is what MTR itself fills in for a flag.
        mtrRoute = options is null
            ? MappingTheRealmIpc.PathToMapFlag()
            : MappingTheRealmIpc.PathToArea(marker.TerritoryId, new Vector3(marker.XFloat, 100f, marker.YFloat), MathF.Max(0.5f, Plugin.Configuration.NavigateFlagArriveDistance), options);
    }

    /// <summary>Why the current flag can't be travelled to, or null.</summary>
    private static string? FlagProblem()
    {
        var map = AgentMap.Instance();
        if (map == null || map->FlagMarkerCount == 0) return "no flag set";
        var territory = map->FlagMapMarkers[0].TerritoryId;
        const uint housingDistrict = 13;
        if (territory != Svc.ClientState.TerritoryType
            && Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.TerritoryIntendedUse.RowId == housingDistrict)
            return "that flag is in a housing district, and a flag doesn't say which ward";
        return null;
    }

    private void FinishMtr(string reason, bool quiet = false)
    {
        if (!mtrRunning) return;
        mtrRunning = false;
        mtrRestart = false;
        Svc.Framework.Update -= OnMtrUpdate;
        MappingTheRealmIpc.StopRoute(mtrRoute);
        Report(reason, quiet);
    }

    private void OnMtrUpdate(IFramework _)
    {
        // Anything here throwing would otherwise repeat every frame.
        try { TickMtr(); }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[NavFlag] MTR tick threw, aborting run.");
            FinishMtr("error, see /xllog");
        }
    }

    private void TickMtr()
    {
        if (Svc.Objects.LocalPlayer is { IsDead: true }) { FinishMtr("interrupted (died)"); return; }
        if (mtrRoute is { IsCompleted: false }) return;

        if (mtrRestart) BeginMtrRoute();
        else if (mtrRoute is null || mtrRoute.IsCanceled) FinishMtr("MappingTheRealm stopped the trip");
        else if (mtrRoute.IsFaulted) FinishMtr($"travel failed: {mtrRoute.Exception!.GetBaseException().Message.TrimEnd('.')}");
        else FinishMtr("arrived");
    }

    // -- Options --

    /// <summary>Null when everything is left to MTR.</summary>
    private static MtrOptions? BuildMtrOptions()
    {
        var config = Plugin.Configuration;
        if (!HasMtrOptions(config)) return null;

        var pickMount = config.NavigateFlagMtrPickMount && config.NavigateFlagMtrMount != false;
        var roulette = config.NavigateFlagMountId == MountPicker.Roulette || !MountPicker.IsOwned(config.NavigateFlagMountId);
        return new MtrOptions
        {
            Profile = config.NavigateFlagMtrProfile.Length > 0 ? config.NavigateFlagMtrProfile : null,
            UseMount = config.NavigateFlagMtrMount,
            UseMountRoulette = pickMount ? roulette : null,
            MountId = pickMount && !roulette ? config.NavigateFlagMountId : null,
            UseFlight = config.NavigateFlagMtrFlight,
            UseSprint = config.NavigateFlagMtrSprint,
            UseAetherytes = config.NavigateFlagMtrAetherytes,
            UseAethernet = config.NavigateFlagMtrAethernet,
            UseWarps = config.NavigateFlagMtrWarps,
            UseChocoboPorter = config.NavigateFlagMtrPorter,
            MinimumGilReserve = config.NavigateFlagMtrGilReserve > 0 ? config.NavigateFlagMtrGilReserve : null,
            LandAndDismount = config.NavigateFlagMtrDismount ? true : null,
        };
    }

    private static bool HasMtrOptions(Configuration config) =>
        config.NavigateFlagMtrProfile.Length > 0 || config.NavigateFlagMtrPickMount || config.NavigateFlagMtrDismount || config.NavigateFlagMtrGilReserve > 0
        || (config.NavigateFlagMtrMount ?? config.NavigateFlagMtrFlight ?? config.NavigateFlagMtrSprint ?? config.NavigateFlagMtrAetherytes
            ?? config.NavigateFlagMtrAethernet ?? config.NavigateFlagMtrWarps ?? config.NavigateFlagMtrPorter) is not null;

    private static void ResetMtrOptions(Configuration config)
    {
        config.NavigateFlagMtrProfile = "";
        config.NavigateFlagMtrPickMount = config.NavigateFlagMtrDismount = false;
        config.NavigateFlagMtrGilReserve = 0;
        config.NavigateFlagMtrMount = config.NavigateFlagMtrFlight = config.NavigateFlagMtrSprint = config.NavigateFlagMtrAetherytes
            = config.NavigateFlagMtrAethernet = config.NavigateFlagMtrWarps = config.NavigateFlagMtrPorter = null;
        config.Save();
    }

    // MTR accepts these by name but its GetProfiles only lists the user's own.
    private static readonly (string Name, string Tip)[] BuiltInProfiles =
    [
        ("Fastest", "Shortest travel time, whatever it costs."),
        ("Cheapest", "Spends as little gil as it can."),
        ("Balanced", "Only pays for a teleport that saves 30 seconds or more."),
        ("Without teleport", "No aetherytes: walks, flies and uses exits, aethernet and ferries. Can take long."),
        ("Immersive", "No aetherytes or aethernet."),
        ("Ground only", "No flying, teleports, aethernet, ferries or porters."),
    ];

    private static void DrawMtrOptions()
    {
        var config = Plugin.Configuration;
        var custom = HasMtrOptions(config);

        ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX());
        ImGui.TextDisabled(custom
            ? "Using the options below, MappingTheRealm's own settings for the rest. Only aims for ground you can walk to, so a flag on a floating island won't work."
            : "Same as /mtr flag: everything follows MappingTheRealm's own settings, teleport fees included.");
        ImGui.PopTextWrapPos();

        ImGui.SetNextItemWidth(OptionWidth);
        if (ImGui.BeginCombo("Travel profile##NavigateFlagMtr", config.NavigateFlagMtrProfile.Length > 0 ? config.NavigateFlagMtrProfile : MtrDefault))
        {
            if (ImGui.Selectable(MtrDefault, config.NavigateFlagMtrProfile.Length == 0)) SetProfile("");
            foreach (var (name, tip) in BuiltInProfiles)
            {
                if (ImGui.Selectable(name, config.NavigateFlagMtrProfile == name)) SetProfile(name);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
            }
            IEnumerable<string> own = MappingTheRealmIpc.GetProfiles().Where(p => p != "Current settings" && BuiltInProfiles.All(b => b.Name != p));
            foreach (var name in own)
                if (ImGui.Selectable($"{name}##own", config.NavigateFlagMtrProfile == name)) SetProfile(name);
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("One of MappingTheRealm's travel profiles, yours included. The options below win over it.");

        Choice("Teleport", config.NavigateFlagMtrAetherytes, v => config.NavigateFlagMtrAetherytes = v, "Aetheryte teleports, which cost gil.");
        Choice("Aethernet", config.NavigateFlagMtrAethernet, v => config.NavigateFlagMtrAethernet = v, "City aethernet shards.");
        Choice("Ferries and warps", config.NavigateFlagMtrWarps, v => config.NavigateFlagMtrWarps = v, "NPCs and doors that move you, like ferries, airships and inn doors. Without them, leaving some places isn't possible.");
        Choice("Chocobo porters", config.NavigateFlagMtrPorter, v => config.NavigateFlagMtrPorter = v, null);
        Choice("Mount", config.NavigateFlagMtrMount, v => config.NavigateFlagMtrMount = v, null);
        if (config.NavigateFlagMtrMount != false)
        {
            Choice("Fly", config.NavigateFlagMtrFlight, v => config.NavigateFlagMtrFlight = v, null);
            var pick = config.NavigateFlagMtrPickMount;
            if (ImGui.Checkbox("Choose the mount here##NavigateFlagMtr", ref pick))
            {
                config.NavigateFlagMtrPickMount = pick;
                config.Save();
            }
            if (pick) DrawMountPicker();
        }
        Choice("Sprint", config.NavigateFlagMtrSprint, v => config.NavigateFlagMtrSprint = v, null);

        var reserve = config.NavigateFlagMtrGilReserve;
        ImGui.SetNextItemWidth(OptionWidth);
        if (ImGui.InputInt("Keep at least this much gil##NavigateFlagMtr", ref reserve, 1000, 10000))
        {
            config.NavigateFlagMtrGilReserve = Math.Max(0, reserve);
            config.Save();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Never pays for travel that would leave you with less. 0: MappingTheRealm's setting.");

        var dismount = config.NavigateFlagMtrDismount;
        if (ImGui.Checkbox("Land and dismount on arrival##NavigateFlagMtr", ref dismount))
        {
            config.NavigateFlagMtrDismount = dismount;
            config.Save();
        }

        if (custom)
        {
            DrawArriveDistance();
            if (ImGui.SmallButton("Back to MappingTheRealm's settings##NavigateFlagMtr")) ResetMtrOptions(config);
        }

        void SetProfile(string name)
        {
            config.NavigateFlagMtrProfile = name;
            config.Save();
        }
    }

    private const string MtrDefault = "MTR's setting";
    private static float OptionWidth => 180f * ImGuiHelpers.GlobalScale;

    /// <summary>Yes, no, or whatever MTR is set to (null).</summary>
    private static void Choice(string label, bool? value, Action<bool?> set, string? tip)
    {
        ImGui.SetNextItemWidth(OptionWidth);
        if (ImGui.BeginCombo($"{label}##NavigateFlagMtr", Text(value)))
        {
            foreach (var option in (bool?[])[null, true, false])
            {
                if (!ImGui.Selectable(Text(option), option == value)) continue;
                set(option);
                Plugin.Configuration.Save();
            }
            ImGui.EndCombo();
        }
        if (tip is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(tip);

        static string Text(bool? v) => v switch { null => MtrDefault, true => "Yes", false => "No" };
    }
}
