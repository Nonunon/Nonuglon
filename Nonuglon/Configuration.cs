using Dalamud.Configuration;
using Dalamud.Game.Text;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nonuglon;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    // -- General: chat output (see CommandText.Print) --
    /// <summary>Per message kind: true = chat (and Verbose log), false = /xllog only.</summary>
    public bool ChatReplies { get; set; } = true;
    public bool ChatNotices { get; set; } = true;
    public bool ChatFailures { get; set; } = true;
    /// <summary>Chat type our messages use; None = Dalamud's own default.</summary>
    public XivChatType ChatChannel { get; set; } = XivChatType.None;

    // -- General: our own log file (see FileLog) --
    public bool FileLogEnabled { get; set; } = false;
    /// <summary>Also saves log lines from the plugins we work with.</summary>
    public bool FileLogCompanions { get; set; } = true;

    /// <summary>Config window sidebar groups the user has folded shut.</summary>
    public List<Tweaks.TweakCategory> CollapsedTweakCategories { get; set; } = new();

    // -- Tweak toggles --
    // All default false: nothing should activate on a fresh install until the
    // user opts in.
    public bool InstantReturnEnabled { get; set; } = false;
    public bool InstantReturnLeaveParty { get; set; } = true;

    public bool AutoPillionEnabled { get; set; } = false;
    /// <summary>When true, Auto Pillion only offers a ride to people in
    /// AutoPillionFavorites, instead of anyone nearby in the party.</summary>
    public bool AutoPillionRestrictToPerson { get; set; } = false;
    /// <summary>Players Auto Pillion offers a ride to when
    /// AutoPillionRestrictToPerson is on, identified by name + home world.</summary>
    public List<AutoPillionFavorite> AutoPillionFavorites { get; set; } = new();
    /// <summary>Native right-click "Add to Auto Pillion" entry. Independent of
    /// AutoPillionChat2ContextMenuEnabled below and of the tweak's own on/off.</summary>
    public bool AutoPillionContextMenuEnabled { get; set; } = false;
    /// <summary>Same idea for Chat 2's right-click integration (inert if Chat 2
    /// isn't installed), independent of the native context menu above.</summary>
    public bool AutoPillionChat2ContextMenuEnabled { get; set; } = false;
    /// <summary>How long (ms) to wait for a mount attempt before retrying -
    /// TaskManager's default ~30s timeout is way too long here.</summary>
    public int AutoPillionRetryTimeoutMs { get; set; } = 2000;
    /// <summary>How long (ms) to hold off after leaving a pillion seat, so you
    /// can actually get off without being put straight back on.</summary>
    public int AutoPillionHopOffCooldownMs { get; set; } = 2500;

    public bool EntrustChocoboDuplicatesEnabled { get; set; } = false;
    public bool EntrustChocoboNativeButton { get; set; } = true;

    public bool SearchInfoMenuEnabled { get; set; } = false;
    /// <summary>Chat 2's right-click integration for View Search Info, same
    /// independent-toggle relationship as AutoPillionChat2ContextMenuEnabled.</summary>
    public bool SearchInfoMenuChat2ContextMenuEnabled { get; set; } = false;

    public bool EstateTeleportationEnabled { get; set; } = false;

    public bool DutyFinderModulesEnabled { get; set; } = false;
    /// <summary>BossModReborn tags, read from its installed DLL.</summary>
    public BmrTagMode DutyFinderModulesBmr { get; set; } = BmrTagMode.Off;
    /// <summary>Shrink a row's tags to a bare checkmark when its duty name runs into them.</summary>
    public bool DutyFinderModulesCompact { get; set; } = false;
    /// <summary>Say in chat when a boss with an incomplete vbm module is pulled.</summary>
    public bool DutyFinderModulesTestingCheck { get; set; } = false;
    /// <summary>VBM tag colors per module pack, in priority order: a duty with
    /// modules from several packs takes the first one listed. A pack not listed
    /// uses the default pack blue.</summary>
    public List<ModulePackColor> DutyFinderModulesPackColors { get; set; } = new();

    public bool NavigateFlagEnabled { get; set; } = false;
    /// <summary>Mount (roulette) before travelling, when allowed.</summary>
    public bool NavigateFlagUseMount { get; set; } = true;
    /// <summary>Mount id to summon (0 = Mount Roulette). Shared across characters;
    /// one that doesn't own it falls back to roulette.</summary>
    public uint NavigateFlagMountId { get; set; } = 0;
    /// <summary>Mount while already moving (patch 7.4+) instead of standing still
    /// until mounted. Off: the old mount-first flow.</summary>
    public bool NavigateFlagMountWhileMoving { get; set; } = true;
    /// <summary>Length of the short ground run toward the target while mounting
    /// for a flight (0 = stand still).</summary>
    public float NavigateFlagLeadDistance { get; set; } = 15f;
    /// <summary>Re-path flying runs that end beyond the arrive distance.</summary>
    public bool NavigateFlagCorrectFlying { get; set; } = false;
    /// <summary>"go" during a run retargets it to the current flag instead of
    /// being refused, like re-sending /vnav flyflag.</summary>
    public bool NavigateFlagRestartOnGo { get; set; } = true;
    /// <summary>Which stacked surface under the flag a flying run aims for.</summary>
    public FlyLayerMode NavigateFlagFlyLayer { get; set; } = FlyLayerMode.Nearest;
    /// <summary>Seconds between navmesh-ready checks after "go" beats vnavmesh's load.</summary>
    public float NavigateFlagReadyRetrySeconds { get; set; } = 0.5f;
    /// <summary>Seconds to keep retrying before reporting the navmesh isn't ready.</summary>
    public float NavigateFlagReadyTimeoutSeconds { get; set; } = 2f;
    /// <summary>Hide the "arrived" chat line (still logged).</summary>
    public bool NavigateFlagMuteArrived { get; set; } = false;
    /// <summary>Hide the "stopped" chat line, from command or Stop button (still logged).</summary>
    public bool NavigateFlagMuteStopped { get; set; } = false;
    /// <summary>Flat (X/Z) distance from the destination that counts as arrived.</summary>
    public float NavigateFlagArriveDistance { get; set; } = 2f;

    /// <summary>MappingTheRealm does the whole trip, any zone (see NavigateFlagMtr.cs).</summary>
    public bool NavigateFlagUseMtr { get; set; } = false;
    /// <summary>Per-trip MTR options. Null, empty and 0 leave it to MTR's settings.</summary>
    public string NavigateFlagMtrProfile { get; set; } = "";
    public bool? NavigateFlagMtrAetherytes { get; set; }
    public bool? NavigateFlagMtrAethernet { get; set; }
    public bool? NavigateFlagMtrWarps { get; set; }
    public bool? NavigateFlagMtrPorter { get; set; }
    public bool? NavigateFlagMtrMount { get; set; }
    public bool? NavigateFlagMtrFlight { get; set; }
    public bool? NavigateFlagMtrSprint { get; set; }
    /// <summary>Use NavigateFlagMountId instead of MTR's mount.</summary>
    public bool NavigateFlagMtrPickMount { get; set; } = false;
    public int NavigateFlagMtrGilReserve { get; set; } = 0;
    public bool NavigateFlagMtrDismount { get; set; } = false;

    public bool OrbitEnabled { get; set; } = false;
    public bool OrbitClockwise { get; set; } = true;
    /// <summary>Fixed radius in yalms; 0 = distance to the target at start.</summary>
    public float OrbitRadius { get; set; } = 0f;
    /// <summary>Waypoints per lap; 0 = picked from the radius.</summary>
    public int OrbitPoints { get; set; } = 0;

    public bool KeepAutorunEnabled { get; set; } = false;

    public bool HotbarClickFeedbackEnabled { get; set; } = false;
    /// <summary>Only animate while Wrath Combo's Auto-Rotation is on.</summary>
    public bool HotbarClickFeedbackWrathOnly { get; set; } = true;
    public bool HotbarClickFeedbackSound { get; set; } = true;
    /// <summary>Presses per automated action, picked at random in this range.</summary>
    public int HotbarClickFeedbackPulsesMin { get; set; } = 2;
    public int HotbarClickFeedbackPulsesMax { get; set; } = 3;
    /// <summary>Random delay between those presses.</summary>
    public int HotbarClickFeedbackDelayMinMs { get; set; } = 100;
    public int HotbarClickFeedbackDelayMaxMs { get; set; } = 200;

    /// <summary>Master switch for "Commands" (see Tweaks/Commands.cs). Disables
    /// every mini-tweak's effect without touching their own flags below.</summary>
    public bool CommandsEnabled { get; set; } = false;

    /// <summary>Inactive Window FPS Throttle's own on/off, distinct from
    /// CommandsEnabled - both must be true before "limit" can touch game config.</summary>
    public bool InactiveFpsEnabled { get; set; } = false;

    /// <summary>Render Toggle's own on/off, same relationship as
    /// InactiveFpsEnabled. Whether rendering is *currently* disabled isn't
    /// persisted - RenderDisableManager doesn't survive a restart either.</summary>
    public bool RenderToggleEnabled { get; set; } = false;

    /// <summary>Gridania Trips' own on/off, same relationship as InactiveFpsEnabled.</summary>
    public bool GridaniaTripsEnabled { get; set; } = false;

    // The below exists just to make saving less cumbersome
    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}

/// <summary>Navigate to Flag's flying target when surfaces are stacked under
/// the flag (floating islands, ledges): the one nearest your height, the top
/// one (vnavmesh's behavior), or only walkable-reachable ground.</summary>
public enum FlyLayerMode
{
    Nearest,
    Top,
    Ground,
}

/// <summary>Duty Finder Modules' BossModReborn tags: none, next to every VBM
/// tag, or only on duties vbm has no modules for.</summary>
public enum BmrTagMode
{
    Off,
    Alongside,
    OnlyMissing,
}

/// <summary>A single Auto Pillion favorite. WorldId is what OnUpdate matches
/// against (a plain uint compare, no Excel lookup per frame); WorldName is a
/// cached display copy for "Name@World" output.</summary>
[Serializable]
public class AutoPillionFavorite
{
    public string Name { get; set; } = string.Empty;
    public uint WorldId { get; set; }
    public string WorldName { get; set; } = string.Empty;
    /// <summary>When false, OnUpdate skips this favorite without deleting it -
    /// useful for reordering priority (tried in list order) or ruling someone
    /// out temporarily.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Duty Finder Modules tag color for one vbm module pack, matched by
/// the pack's assembly name (e.g. "BossMod.Nonu").</summary>
[Serializable]
public class ModulePackColor
{
    public string Pack { get; set; } = string.Empty;
    public Vector4 Color { get; set; }
}
