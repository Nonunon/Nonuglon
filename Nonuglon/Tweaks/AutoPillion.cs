using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using ECommons.DalamudServices;
using Nonuglon.Support;
using static Nonuglon.Support.CommandText;

namespace Nonuglon.Tweaks;

/// <summary>Ported from ffxiv-bundleoftweaks'
/// (https://github.com/Jaksuhn/ffxiv-bundleoftweaks, BSD-3-Clause)
/// Tweaks/AutoPillion.cs. No TaskManager here on purpose: its ~30s wait-timeout
/// would lock the tweak up way too long on a missed attempt, so this uses a
/// plain timestamp retry throttle instead (AutoPillionRetryTimeoutMs).</summary>
public unsafe class AutoPillion : TweakBase
{
    public override string Name => "Auto Pillion";
    public override string Description => "Automatically hops onto a nearby mount with an open pillion seat. Optionally restrict to a saved list of favorite people.";
    public override TweakCategory Category => TweakCategory.Travel;

    public override bool ConfigEnabled
    {
        get => Plugin.Configuration.AutoPillionEnabled;
        set => Plugin.Configuration.AutoPillionEnabled = value;
    }

    public override string[] CommandNames => ["autopillion", "pillion"];

    // All the subcommands beyond plain on/off/toggle only show up (and only
    // work, see HandleCommand below) once the tweak itself is on.
    public override string[] UsageLines =>
        Enabled
            ?
            [
                ..base.UsageLines,
                $"/Nonuglon {CommandNames[0]} restrict <on|off|toggle>",
                $"/Nonuglon {CommandNames[0]} target <add|remove|enable|disable|list|clear> [name@world]",
                $"/Nonuglon {CommandNames[0]} contextmenu <on|off|toggle>",
                $"/Nonuglon {CommandNames[0]} chat2menu <on|off|toggle>",
                $"/Nonuglon {CommandNames[0]} timeout <ms, 500-10000>",
                $"/Nonuglon {CommandNames[0]} cooldown <ms>",
            ]
            : base.UsageLines;

    /// <summary>0 = idle/not attempting. Otherwise, the Environment.TickCount64 at
    /// which the current attempt should be considered timed out.</summary>
    private long attemptExpiresAt;

    /// <summary>Environment.TickCount64 until which no ride is attempted, set
    /// when a pillion seat is left (AutoPillionHopOffCooldownMs).</summary>
    private long cooldownUntil;

    private const int ScanIntervalMs = 250;
    private long nextScanAt;

    private AutoPillionContextMenu? contextMenu;
    private AutoPillionChat2Ipc? chat2Ipc;

    // "Add a favorite" input fields for DrawOptions - need to live on the
    // instance since ImGui needs somewhere stable to write into across frames.
    private string newFavoriteNameInput = string.Empty;
    private string newFavoriteWorldInput = string.Empty;
    /// <summary>Set by TryAddFavorite on validation failure; drawn as an inline
    /// warning until the next successful add.</summary>
    private string? newFavoriteError;

    protected override void Enable()
    {
        Svc.Framework.Update += OnUpdate;
        Svc.Condition.ConditionChange += OnConditionChange;
        SyncIntegrations(tweakEnabled: true);
    }

    protected override void Disable()
    {
        Svc.Framework.Update -= OnUpdate;
        Svc.Condition.ConditionChange -= OnConditionChange;
        attemptExpiresAt = 0;
        cooldownUntil = 0;
        SyncIntegrations(tweakEnabled: false);
    }

    // Upstream's fix for being re-pillioned the moment you hop off (also
    // fires when the driver dismounts, where a short wait is harmless).
    private void OnConditionChange(ConditionFlag flag, bool value)
    {
        if (flag == ConditionFlag.RidingPillion && !value)
            cooldownUntil = Environment.TickCount64 + Math.Max(0, Plugin.Configuration.AutoPillionHopOffCooldownMs);
    }

    /// <summary>Creates/tears down the context-menu integrations to match config.
    /// Takes an explicit flag rather than reading Enabled directly, since
    /// EnableTweak() only flips Enabled to true AFTER Enable() returns.</summary>
    public void SyncIntegrations(bool tweakEnabled)
    {
        var config = Plugin.Configuration;

        var wantContextMenu = tweakEnabled && config.AutoPillionContextMenuEnabled;
        if (wantContextMenu && contextMenu is null) contextMenu = new AutoPillionContextMenu();
        else if (!wantContextMenu && contextMenu is not null) { contextMenu.Dispose(); contextMenu = null; }

        var wantChat2Ipc = tweakEnabled && config.AutoPillionChat2ContextMenuEnabled;
        if (wantChat2Ipc && chat2Ipc is null) chat2Ipc = new AutoPillionChat2Ipc();
        else if (!wantChat2Ipc && chat2Ipc is not null) { chat2Ipc.Dispose(); chat2Ipc = null; }
    }

    private void OnUpdate(IFramework framework)
    {
        var player = Svc.Objects.LocalPlayer;
        if (player is null || player.IsMounted())
        {
            attemptExpiresAt = 0;
            return;
        }

        // Not worth trying mid-zone-change, in a cutscene or in PvP (where
        // pillion riding isn't allowed), and the object scans below don't
        // need to run every frame.
        if (Svc.ClientState.IsPvP || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]
            || Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] || Svc.Condition[ConditionFlag.WatchingCutscene]
            || Svc.Condition[ConditionFlag.WatchingCutscene78])
            return;
        if (Environment.TickCount64 < nextScanAt || Environment.TickCount64 < cooldownUntil) return;
        nextScanAt = Environment.TickCount64 + ScanIntervalMs;

        // Still waiting on the last attempt - don't spam RidePillion every frame.
        if (attemptExpiresAt != 0 && Environment.TickCount64 < attemptExpiresAt)
            return;
        attemptExpiresAt = 0;

        var config = Plugin.Configuration;

        if (config.AutoPillionRestrictToPerson)
        {
            foreach (var favorite in config.AutoPillionFavorites)
            {
                if (!favorite.Enabled) continue;

                var target = GameObjectPillionExtensions.FindPlayerByNameAndWorld(favorite.Name, favorite.WorldId);
                if (target is null || target.EntityId == player.EntityId) continue;
                if (target.CurrentDistance >= 3) continue;
                if (!target.CanRidePillion()) continue;

                MountUpWith(target);
                return;
            }
            return;
        }

        var member = Svc.Party.FirstOrDefault(o =>
            o != null && o.EntityId != player.EntityId &&
            o.GameObject is { } go && go.CurrentDistance < 3 && go.CanRidePillion());

        if (member?.GameObject is { } partyTarget)
            MountUpWith(partyTarget);
    }

    private void MountUpWith(IGameObject target)
    {
        Svc.Log.Debug($"[AutoPillion] Mounting up with {target.Name.TextValue}");
        target.BattleChara()->RidePillion(10);
        attemptExpiresAt = Environment.TickCount64 + Plugin.Configuration.AutoPillionRetryTimeoutMs;
    }

    /// <summary>Muted "(?)" tooltip icon; warning: true recolors it amber for a
    /// setting that's on but not actually working (e.g. Chat 2 not loaded).</summary>
    private static void HelpMarker(string tooltip, bool warning = false)
    {
        ImGui.SameLine();
        ImGui.TextColored(warning ? UiColors.Warning : UiColors.Disabled, "(?)");
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 25f);
            ImGui.TextUnformatted(tooltip);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
    }

    public override void DrawOptions()
    {
        var config = Plugin.Configuration;

        var restrictToPerson = config.AutoPillionRestrictToPerson;
        if (ImGui.Checkbox("Restrict to favorites##AutoPillion", ref restrictToPerson))
        {
            config.AutoPillionRestrictToPerson = restrictToPerson;
            config.Save();
        }

        ImGui.Spacing();
        ImGui.TextDisabled("Context menu integrations:");

        var contextMenuEnabled = config.AutoPillionContextMenuEnabled;
        if (ImGui.Checkbox("Context Menu##AutoPillionContextMenu", ref contextMenuEnabled))
        {
            config.AutoPillionContextMenuEnabled = contextMenuEnabled;
            config.Save();
            SyncIntegrations(tweakEnabled: Enabled);
        }
        HelpMarker("Adds \"Add to Auto Pillion\" to the right-click menu on the party list, friend list, and chat log (among other places you can right-click a player). Shows \"Remove from Auto Pillion\" instead for someone already saved.");

        var chat2Enabled = config.AutoPillionChat2ContextMenuEnabled;
        if (ImGui.Checkbox("Chat 2 Context Menu##AutoPillionChat2ContextMenu", ref chat2Enabled))
        {
            config.AutoPillionChat2ContextMenuEnabled = chat2Enabled;
            config.Save();
            SyncIntegrations(tweakEnabled: Enabled);
        }
        HelpMarker(
            "Right-click a name in Chat 2's own chat log, then look under Integrations for \"Add to Auto Pillion\" (or \"Remove from\" for someone already saved). Requires the Chat 2 plugin.",
            warning: chat2Enabled && !PluginDetection.IsPluginLoaded(PluginDetection.Chat2InternalName));

        if (chat2Enabled && !PluginDetection.IsPluginLoaded(PluginDetection.Chat2InternalName))
        {
            ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX());
            ImGui.TextColored(UiColors.Warning, "Chat 2 not detected - this integration has no effect until it's installed and loaded.");
            ImGui.PopTextWrapPos();
        }

        ImGui.Spacing();
        ImGui.TextDisabled("Favorites:");

        const float addButtonWidth = 50f;
        var fieldWidth = (ImGui.GetContentRegionAvail().X - addButtonWidth - (ImGui.GetStyle().ItemSpacing.X * 2)) / 2f;

        ImGui.SetNextItemWidth(fieldWidth);
        ImGui.InputTextWithHint("##AutoPillionNewFavoriteName", "Character name", ref newFavoriteNameInput, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(fieldWidth);
        ImGui.InputTextWithHint("##AutoPillionNewFavoriteWorld", "World", ref newFavoriteWorldInput, 32);
        ImGui.SameLine();
        if (ImGui.Button("Add##AutoPillionFavorite"))
            TryAddFavorite();

        if (newFavoriteError is { } error)
        {
            ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX());
            ImGui.TextColored(UiColors.Warning, error);
            ImGui.PopTextWrapPos();
        }

        if (config.AutoPillionFavorites.Count == 0)
        {
            ImGui.TextDisabled("(none saved yet - add one above)");
        }
        else
        {
            // List order = try order: OnUpdate rides with the first in-range
            // match, so higher wins when several are nearby. Moves/removal are
            // deferred past the loop so indices don't shift mid-iteration.
            var favorites = config.AutoPillionFavorites;
            var removeIndex = -1;
            var moveFrom = -1;
            var moveTo = -1;

            const ImGuiTableFlags tableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingFixedFit;
            if (ImGui.BeginTable("##AutoPillionFavorites", 6, tableFlags))
            {
                ImGui.TableSetupColumn("#");
                ImGui.TableSetupColumn("Order");
                ImGui.TableSetupColumn("On");
                ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("World");
                ImGui.TableSetupColumn("");
                ImGui.TableHeadersRow();

                for (var i = 0; i < favorites.Count; i++)
                {
                    var favorite = favorites[i];
                    ImGui.TableNextRow();

                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextDisabled($"{i + 1}");

                    ImGui.TableNextColumn();
                    ImGui.BeginDisabled(i == 0);
                    if (ImGui.ArrowButton($"##AutoPillionFavoriteUp{i}", ImGuiDir.Up)) (moveFrom, moveTo) = (i, i - 1);
                    ImGui.EndDisabled();
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Move up (tried first when several favorites are in range).");
                    ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
                    ImGui.BeginDisabled(i == favorites.Count - 1);
                    if (ImGui.ArrowButton($"##AutoPillionFavoriteDown{i}", ImGuiDir.Down)) (moveFrom, moveTo) = (i, i + 1);
                    ImGui.EndDisabled();

                    ImGui.TableNextColumn();
                    var favoriteEnabled = favorite.Enabled;
                    if (ImGui.Checkbox($"##AutoPillionFavoriteEnabled{i}", ref favoriteEnabled))
                    {
                        favorite.Enabled = favoriteEnabled;
                        config.Save();
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Unchecked: kept in the list, but skipped by matching - lets you rule someone out (or prefer another favorite ahead of them) without deleting them.");

                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    if (favorite.Enabled) ImGui.TextUnformatted(favorite.Name);
                    else ImGui.TextDisabled(favorite.Name);

                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    if (favorite.Enabled) ImGui.TextUnformatted(favorite.WorldName);
                    else ImGui.TextDisabled(favorite.WorldName);

                    ImGui.TableNextColumn();
                    if (ImGui.Button($"x##AutoPillionFavorite{i}"))
                        removeIndex = i;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove");
                }

                ImGui.EndTable();
            }

            if (moveFrom >= 0)
            {
                (favorites[moveFrom], favorites[moveTo]) = (favorites[moveTo], favorites[moveFrom]);
                config.Save();
            }
            else if (removeIndex >= 0)
            {
                favorites.RemoveAt(removeIndex);
                config.Save();
            }
        }

        ImGui.Spacing();
        var retryTimeout = config.AutoPillionRetryTimeoutMs;
        if (ImGui.SliderInt("Retry timeout (ms)##AutoPillion", ref retryTimeout, 500, 10000))
        {
            config.AutoPillionRetryTimeoutMs = retryTimeout;
            config.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How long to wait for a ride attempt to land before giving up and retrying. Lower = faster remount after dismounting, but more spammy if it keeps missing.");

        // No AlwaysClamp, so Ctrl+click can type a value past the slider's range.
        var hopOffCooldown = config.AutoPillionHopOffCooldownMs;
        if (ImGui.SliderInt("Hop-off cooldown (ms)##AutoPillion", ref hopOffCooldown, 0, 10000))
        {
            config.AutoPillionHopOffCooldownMs = Math.Max(0, hopOffCooldown);
            config.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("After you leave a pillion seat, wait this long before hopping on again, so you can get off without being put straight back on. Ctrl+click to type any value.");
    }

    /// <summary>AddFavorite plus a chat line either way, for the context-menu
    /// paths, which otherwise give no sign the click did anything.</summary>
    public static void AddFavoriteAndReport(string name, uint worldId)
    {
        var label = $"{name}@{WorldLookup.GetName(worldId)}";
        Print(AddFavorite(name, worldId)
            ? $"Auto Pillion: added \"{label}\" as a favorite."
            : $"Auto Pillion: \"{label}\" is already a favorite.");
    }

    /// <summary>The one place a favorite gets added, for the config UI, chat
    /// command, and both context-menu paths. Name is matched case-insensitively
    /// since the game's own names are; returns false if it was already saved.</summary>
    public static bool AddFavorite(string name, uint worldId)
    {
        if (IsFavorite(name, worldId)) return false;

        Plugin.Configuration.AutoPillionFavorites.Add(new AutoPillionFavorite { Name = name, WorldId = worldId, WorldName = WorldLookup.GetName(worldId) });
        Plugin.Configuration.Save();
        return true;
    }

    /// <summary>Same matching as AddFavorite; lets the context menus offer
    /// Remove instead of Add for someone already saved.</summary>
    public static bool IsFavorite(string name, uint worldId) =>
        Plugin.Configuration.AutoPillionFavorites.Any(f => Matches(f, name, worldId));

    /// <summary>Counterpart to AddFavorite, for the chat command and both
    /// context-menu paths. Returns false if they weren't saved.</summary>
    public static bool RemoveFavorite(string name, uint worldId)
    {
        if (Plugin.Configuration.AutoPillionFavorites.RemoveAll(f => Matches(f, name, worldId)) == 0) return false;
        Plugin.Configuration.Save();
        return true;
    }

    public static void RemoveFavoriteAndReport(string name, uint worldId)
    {
        var label = $"{name}@{WorldLookup.GetName(worldId)}";
        Print(RemoveFavorite(name, worldId)
            ? $"Auto Pillion: removed \"{label}\" from favorites."
            : $"Auto Pillion: \"{label}\" wasn't a favorite.");
    }

    private static bool Matches(AutoPillionFavorite f, string name, uint worldId) =>
        f.WorldId == worldId && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Validates and adds a favorite from the input fields above; the
    /// world must resolve via WorldLookup so a typo can't save an unmatchable
    /// favorite. Sets newFavoriteError rather than throwing/logging.</summary>
    private void TryAddFavorite()
    {
        var name = newFavoriteNameInput.Trim();
        var worldInput = newFavoriteWorldInput.Trim();

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(worldInput))
        {
            newFavoriteError = "Enter both a character name and a world.";
            return;
        }

        if (!WorldLookup.TryFindWorld(worldInput, out var world))
        {
            newFavoriteError = $"Unknown world \"{worldInput}\".";
            return;
        }

        if (!AddFavorite(name, world.RowId))
        {
            newFavoriteError = $"\"{name}@{world.Name.ExtractText()}\" is already a favorite.";
            return;
        }

        newFavoriteNameInput = string.Empty;
        newFavoriteWorldInput = string.Empty;
        newFavoriteError = null;
    }

    public override void HandleCommand(string[] args)
    {
        // Every subcommand below only exists once the tweak is on; otherwise
        // falls through to the plain toggle usage error.
        if (!Enabled || args.Length == 0) { base.HandleCommand(args); return; }

        switch (args[0].ToLowerInvariant())
        {
            case "restrict":
            {
                if (args.Length < 2 || !ResolveBool(args[1], Plugin.Configuration.AutoPillionRestrictToPerson, out var restrict))
                {
                    Print($"Usage: /Nonuglon {CommandNames[0]} restrict <on|off|toggle>");
                    return;
                }
                var previousRestrict = Plugin.Configuration.AutoPillionRestrictToPerson;
                Plugin.Configuration.AutoPillionRestrictToPerson = restrict;
                Plugin.Configuration.Save();
                ReportStateChange("Auto Pillion: restrict to favorites", previousRestrict, restrict);
                return;
            }

            case "target":
                HandleTargetCommand(args);
                return;

            case "contextmenu":
            {
                if (args.Length < 2 || !ResolveBool(args[1], Plugin.Configuration.AutoPillionContextMenuEnabled, out var contextMenuEnabled))
                {
                    Print($"Usage: /Nonuglon {CommandNames[0]} contextmenu <on|off|toggle>");
                    return;
                }
                var previousContextMenu = Plugin.Configuration.AutoPillionContextMenuEnabled;
                Plugin.Configuration.AutoPillionContextMenuEnabled = contextMenuEnabled;
                Plugin.Configuration.Save();
                SyncIntegrations(tweakEnabled: Enabled);
                ReportStateChange("Auto Pillion: right-click menu", previousContextMenu, contextMenuEnabled);
                return;
            }

            case "chat2menu":
            {
                if (args.Length < 2 || !ResolveBool(args[1], Plugin.Configuration.AutoPillionChat2ContextMenuEnabled, out var chat2MenuEnabled))
                {
                    Print($"Usage: /Nonuglon {CommandNames[0]} chat2menu <on|off|toggle>");
                    return;
                }
                var previousChat2Menu = Plugin.Configuration.AutoPillionChat2ContextMenuEnabled;
                Plugin.Configuration.AutoPillionChat2ContextMenuEnabled = chat2MenuEnabled;
                Plugin.Configuration.Save();
                SyncIntegrations(tweakEnabled: Enabled);
                ReportStateChange("Auto Pillion: Chat 2 menu", previousChat2Menu, chat2MenuEnabled);
                return;
            }

            case "timeout":
            {
                if (args.Length < 2 || !int.TryParse(args[1], out var ms))
                {
                    Print($"Usage: /Nonuglon {CommandNames[0]} timeout <ms, 500-10000>");
                    return;
                }
                ms = Math.Clamp(ms, 500, 10000);
                var previousMs = Plugin.Configuration.AutoPillionRetryTimeoutMs;
                Plugin.Configuration.AutoPillionRetryTimeoutMs = ms;
                Plugin.Configuration.Save();
                ReportStateChange(previousMs, ms, $"Auto Pillion: retry timeout set to {ms}ms.");
                return;
            }

            case "cooldown":
            {
                if (args.Length < 2 || !int.TryParse(args[1], out var cooldownMs) || cooldownMs < 0)
                {
                    Print($"Usage: /Nonuglon {CommandNames[0]} cooldown <ms>");
                    return;
                }
                var previousCooldown = Plugin.Configuration.AutoPillionHopOffCooldownMs;
                Plugin.Configuration.AutoPillionHopOffCooldownMs = cooldownMs;
                Plugin.Configuration.Save();
                ReportStateChange(previousCooldown, cooldownMs, $"Auto Pillion: hop-off cooldown set to {cooldownMs}ms.");
                return;
            }

            default:
                base.HandleCommand(args);
                return;
        }
    }

    /// <summary>Handles "target add|remove|enable|disable|list|clear" - a
    /// separate dispatcher since managing a list needs more verbs than a plain
    /// toggle. add/remove take "name@world" - see TryParseNameAtWorld.</summary>
    private void HandleTargetCommand(string[] args)
    {
        var favorites = Plugin.Configuration.AutoPillionFavorites;

        if (args.Length < 2)
        {
            Print($"Usage: /Nonuglon {CommandNames[0]} target <add|remove|enable|disable|list|clear> [name@world]");
            return;
        }

        switch (args[1].ToLowerInvariant())
        {
            case "add":
            {
                var raw = string.Join(' ', args.Skip(2));
                if (!TryParseNameAtWorld(raw, out var name, out var worldInput))
                {
                    Print($"Usage: /Nonuglon {CommandNames[0]} target add <name>@<world>");
                    return;
                }
                if (!WorldLookup.TryFindWorld(worldInput, out var world))
                {
                    Print($"Auto Pillion: unknown world \"{worldInput}\".");
                    return;
                }
                var worldName = world.Name.ExtractText();
                if (!AddFavorite(name, world.RowId))
                {
                    Svc.Log.Debug($"Auto Pillion: \"{name}@{worldName}\" is already a favorite. (already was, no change)");
                    return;
                }
                Print($"Auto Pillion: added \"{name}@{worldName}\" as a favorite.");
                return;
            }

            case "remove":
            {
                var raw = string.Join(' ', args.Skip(2));
                if (!TryParseNameAtWorld(raw, out var name, out var worldInput))
                {
                    Print($"Usage: /Nonuglon {CommandNames[0]} target remove <name>@<world>");
                    return;
                }
                if (WorldLookup.TryFindWorld(worldInput, out var removeWorld) && RemoveFavorite(name, removeWorld.RowId))
                {
                    Print($"Auto Pillion: removed \"{name}@{removeWorld.Name.ExtractText()}\" from favorites.");
                }
                else
                {
                    Svc.Log.Debug($"Auto Pillion: \"{name}@{worldInput}\" wasn't a favorite. (already was, no change)");
                }
                return;
            }

            case "enable":
            case "disable":
            {
                var wantEnabled = args[1].Equals("enable", StringComparison.OrdinalIgnoreCase);
                var raw = string.Join(' ', args.Skip(2));
                if (!TryParseNameAtWorld(raw, out var name, out var worldInput))
                {
                    Print($"Usage: /Nonuglon {CommandNames[0]} target {args[1].ToLowerInvariant()} <name>@<world>");
                    return;
                }
                var favorite = WorldLookup.TryFindWorld(worldInput, out var matchWorld)
                    ? favorites.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && f.WorldId == matchWorld.RowId)
                    : null;
                if (favorite is null)
                {
                    Print($"Auto Pillion: \"{name}@{worldInput}\" isn't a saved favorite.");
                    return;
                }
                var previousEnabled = favorite.Enabled;
                favorite.Enabled = wantEnabled;
                Plugin.Configuration.Save();
                ReportStateChange($"Auto Pillion favorite \"{favorite.Name}@{favorite.WorldName}\"", previousEnabled, wantEnabled);
                return;
            }

            case "list":
                Print(favorites.Count == 0
                    ? "Auto Pillion: no favorites saved."
                    : $"Auto Pillion favorites: {string.Join(", ", favorites.Select(f => f.Enabled ? $"{f.Name}@{f.WorldName}" : $"{f.Name}@{f.WorldName} (disabled)"))}");
                return;

            case "clear":
                if (favorites.Count == 0)
                {
                    Svc.Log.Debug("Auto Pillion: favorites already empty. (already was, no change)");
                    return;
                }
                favorites.Clear();
                Plugin.Configuration.Save();
                Print("Auto Pillion: favorites cleared.");
                return;

            default:
                Print($"Usage: /Nonuglon {CommandNames[0]} target <add|remove|enable|disable|list|clear> [name@world]");
                return;
        }
    }

    /// <summary>Splits "Firstname Lastname@World" on the LAST '@' - character
    /// names never contain '@' and world names never contain spaces, so this is
    /// unambiguous even though the name half can have a space in it.</summary>
    private static bool TryParseNameAtWorld(string raw, out string name, out string world)
    {
        var at = raw.LastIndexOf('@');
        if (at <= 0 || at == raw.Length - 1)
        {
            name = string.Empty;
            world = string.Empty;
            return false;
        }

        name = raw[..at].Trim();
        world = raw[(at + 1)..].Trim();
        return !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(world);
    }
}
