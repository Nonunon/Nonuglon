using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using ECommons;
using ECommons.DalamudServices;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Nonuglon.Support;
using static Nonuglon.Support.CommandText;

namespace Nonuglon.Tweaks;

/// <summary>Port of NavigateToGridaniaInn.lua and NavigateToGridaniaGCandDeliveroo.lua:
/// one-press trips to the Gridania inn's summoning bell, or to the Twin Adder
/// counter with AutoRetainer's Expert Delivery started. MappingTheRealm does the
/// travelling (teleport, aethernet, walking), so the scripts' per-zone Lifestream
/// steps are gone; this only handles the doors and dialogs in between. Same shape
/// as NavigateFlag: Framework.Update per run, every exit through Finish().</summary>
public unsafe class GridaniaTrips : IMiniTweak
{
    public string Name => "Gridania Trips";
    public string Description => "One-press trips from anywhere: to the Gridania inn and its summoning bell, or to the Twin Adder counter where AutoRetainer starts Expert Delivery. Requires MappingTheRealm (and AutoRetainer for deliveries).";

    public bool Enabled
    {
        get => Plugin.Configuration.GridaniaTripsEnabled;
        set
        {
            Plugin.Configuration.GridaniaTripsEnabled = value;
            if (!value) Finish("turned off", quiet: true);
        }
    }

    public string CommandName => "gridania";

    public string[] UsageLines =>
        EffectivelyEnabled
            ? [$"/Nonuglon {CommandName} <on|off|toggle>", $"/Nonuglon {CommandName} <inn|gc|stop>"]
            : [$"/Nonuglon {CommandName} <on|off|toggle>"];

    private static bool EffectivelyEnabled => Plugin.Configuration.CommandsEnabled && Plugin.Configuration.GridaniaTripsEnabled;

    // Ids and positions are from the game's own data, so any client language works.
    private const uint NewGridania = 132;
    private const uint InnRoom = 179;
    private const uint InnkeeperId = 1000102; // Antoinaut
    private const uint InnDoorId = 2000087;   // Heavy Oaken Door
    private const uint InnBellId = 2000403;   // Summoning Bell
    private const uint InnDoorWarp = 131083;  // its "Exit room?" prompt
    private const byte TwinAdder = 2;
    private static readonly Vector3 InnkeeperPos = new(23.697f, -8.072f, 100.084f);
    private static readonly Vector3 InnDoorPos = new(0.02f, 1.46f, 7.73f);
    private static readonly Vector3 InnBellPos = new(-2.44f, 0f, 5.04f);
    // The script's spot: in reach of both the quartermaster and the personnel officer.
    private static readonly Vector3 CounterPos = new(-67.457f, -0.502f, -8.274f);

    private enum Trip { Inn, GrandCompany }

    private enum Step { Idle, ClosingRetainers, ToDoor, LeavingRoom, ToInnkeeper, EnteringRoom, ToBell, UsingBell, ToCounter, StartingDelivery }

    // For everything but the travel steps, which MTR times out itself. Covers a loading screen.
    private const long StepTimeoutMs = 45000;
    private const long InteractEveryMs = 2000;
    private const long ClickEveryMs = 250;
    private const float BellReach = 3f;

    private Trip trip;
    private Step step = Step.Idle;
    private long stepStartedAt;
    private long nextInteract;
    private long nextClick;
    // Kept after a run ends: MTR refuses a new route until a stopped one has wound down.
    private Task? route;

    private bool IsRunning => step != Step.Idle;

    private void Start(Trip wanted)
    {
        if (!EffectivelyEnabled) return;
        if (IsRunning) { Fail("already on a trip, stop it first"); return; }
        if (!MappingTheRealmIpc.IsAvailable) { Fail("needs MappingTheRealm, and it isn't available"); return; }
        if (route is { IsCompleted: false }) { Fail("the last trip is still stopping, try again in a moment"); return; }
        if (Svc.Objects.LocalPlayer is not { IsDead: false } || Loading) { Fail("not available right now"); return; }
        if (wanted == Trip.Inn && Svc.ClientState.TerritoryType == InnRoom && Svc.Condition[ConditionFlag.OccupiedSummoningBell])
        {
            Print($"{Name}: already at the summoning bell.");
            return;
        }
        if (AutoRetainerIpc.IsBusy()) { Fail("AutoRetainer or Lifestream is busy"); return; }
        if (wanted == Trip.GrandCompany)
        {
            if (!AutoRetainerIpc.CanDeliver) { Fail("deliveries need AutoRetainer, and it isn't available"); return; }
            if (PlayerState.Instance()->GrandCompany != TwinAdder) { Fail("this character isn't in the Twin Adder"); return; }
        }

        trip = wanted;
        route = null;
        Enter(Step.ClosingRetainers);
        Svc.Framework.Update -= OnUpdate;
        Svc.Framework.Update += OnUpdate;
    }

    private void Fail(string reason) => Print($"{Name}: {reason}.", MessageKind.Failure);

    /// <summary>The single exit point: unsubscribes and cancels our MTR route.</summary>
    private void Finish(string reason, MessageKind kind = MessageKind.Failure, bool quiet = false)
    {
        if (!IsRunning) return;
        Svc.Framework.Update -= OnUpdate;
        step = Step.Idle;

        if (route is { IsCompleted: false } pending)
        {
            MappingTheRealmIpc.Stop();
            // MTR ignores a stop that arrives before it has registered the route, so ask once more.
            Svc.Framework.RunOnTick(() => { if (!pending.IsCompleted) MappingTheRealmIpc.Stop(); }, TimeSpan.FromMilliseconds(500));
            // Observe the cancellation, nobody awaits this task any more.
            pending.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }

        Svc.Log.Debug($"[Gridania] finished: {reason}");
        if (!quiet) Print($"{Name}: {reason}.", kind);
    }

    private void Enter(Step next)
    {
        Svc.Log.Debug($"[Gridania] {step} -> {next}");
        step = next;
        stepStartedAt = Environment.TickCount64;
        nextInteract = 0;
        nextClick = 0;
        route = next switch
        {
            Step.ToDoor => MappingTheRealmIpc.PathToInteractable(InnRoom, InnDoorPos, InnDoorId),
            Step.ToInnkeeper => MappingTheRealmIpc.PathToInteractable(NewGridania, InnkeeperPos, InnkeeperId),
            Step.ToBell => MappingTheRealmIpc.PathToInteractable(InnRoom, InnBellPos, InnBellId),
            Step.ToCounter => MappingTheRealmIpc.PathTo(NewGridania, CounterPos),
            _ => null,
        };
    }

    private void OnUpdate(IFramework _)
    {
        // Anything here throwing would otherwise repeat every frame.
        try { Tick(); }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[Gridania] Tick threw, aborting trip.");
            Finish("error, see /xllog");
        }
    }

    private static bool Loading => Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];

    private void Tick()
    {
        if (Svc.Objects.LocalPlayer is { IsDead: true }) { Finish("interrupted (died)"); return; }

        if (route is not null)
        {
            if (!route.IsCompleted) return;
            if (route.IsCanceled) { Finish("travel was stopped"); return; }
            if (route.IsFaulted) { Finish($"travel failed: {route.Exception!.GetBaseException().Message.TrimEnd('.')}"); return; }
        }
        else if (Environment.TickCount64 - stepStartedAt >= StepTimeoutMs)
        {
            Finish($"gave up while {Describe(step)}");
            return;
        }

        if (Svc.Objects.LocalPlayer is not { } player || Loading || !GenericHelpers.IsScreenReady()) return;
        var inRoom = Svc.ClientState.TerritoryType == InnRoom;

        switch (step)
        {
            case Step.ClosingRetainers:
                if (!TickCloseRetainers()) return;
                if (trip == Trip.GrandCompany) Enter(inRoom ? Step.ToDoor : Step.ToCounter);
                else if (!inRoom) Enter(Step.ToInnkeeper);
                else EnterBellStep(player.Position);
                break;

            case Step.ToDoor:
                Enter(Step.LeavingRoom);
                break;
            case Step.LeavingRoom:
                if (!inRoom) Enter(Step.ToCounter);
                else if (!TryConfirmExit()) TryInteract(InnDoorId);
                break;

            case Step.ToInnkeeper:
                Enter(Step.EnteringRoom);
                break;
            case Step.EnteringRoom:
                if (inRoom) EnterBellStep(player.Position);
                else if (!TickInnkeeperDialog()) TryInteract(InnkeeperId);
                break;

            case Step.ToBell:
                Enter(Step.UsingBell);
                break;
            case Step.UsingBell:
                if (Svc.Condition[ConditionFlag.OccupiedSummoningBell]) Finish("at the summoning bell", MessageKind.Notice);
                else TryInteract(InnBellId);
                break;

            case Step.ToCounter:
                Enter(Step.StartingDelivery);
                break;
            case Step.StartingDelivery:
                if (GenericHelpers.IsOccupied()) return;
                if (AutoRetainerIpc.StartDelivery()) Finish("at the Twin Adder counter, AutoRetainer is delivering", MessageKind.Notice);
                else Finish("AutoRetainer refused to start delivering");
                break;
        }
    }

    /// <summary>You usually arrive in the room already in reach of the bell.</summary>
    private void EnterBellStep(Vector3 playerPos) =>
        Enter(Vector3.Distance(playerPos, InnBellPos) <= BellReach ? Step.UsingBell : Step.ToBell);

    /// <summary>True once the summoning bell, if one was in use, has been let go of.</summary>
    private bool TickCloseRetainers()
    {
        if (!Svc.Condition[ConditionFlag.OccupiedSummoningBell]) return true;
        if (!ClickReady()) return false;
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("RetainerList", out var list) && GenericHelpers.IsAddonReady(list))
            ECommons.Automation.Callback.Fire(list, true, -1);
        else if (GenericHelpers.TryGetAddonMaster<AddonMaster.Talk>(out var talk) && talk.IsAddonReady)
            talk.Click();
        return false;
    }

    /// <summary>Talks through to the first menu entry, "retire to an inn room".
    /// True while a dialog is up, only touching it if it's the innkeeper's.</summary>
    private bool TickInnkeeperDialog()
    {
        if (!GenericHelpers.IsOccupied()) return false;
        if (Svc.Targets.Target?.BaseId != InnkeeperId || !ClickReady()) return true;
        if (GenericHelpers.TryGetAddonMaster<AddonMaster.Talk>(out var talk) && talk.IsAddonReady)
            talk.Click();
        // More than two entries: an innkeeper without a room to offer has a shorter menu.
        else if (GenericHelpers.TryGetAddonMaster<AddonMaster.SelectString>(out var menu) && menu.IsAddonReady && menu.Entries.Length > 2)
            menu.Entries[0].Select();
        return true;
    }

    /// <summary>Answers the door's own "Exit room?", never some other yes/no box.</summary>
    private bool TryConfirmExit()
    {
        if (!GenericHelpers.TryGetAddonMaster<AddonMaster.SelectYesno>(out var box) || !box.IsAddonReady) return GenericHelpers.IsOccupied();
        var question = Svc.Data.GetExcelSheet<Warp>().GetRowOrDefault(InnDoorWarp)?.Question.ExtractText();
        if (!string.IsNullOrEmpty(question) && Squash(box.Text) == Squash(question) && ClickReady()) box.Yes();
        return true;
    }

    private static string Squash(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private bool ClickReady()
    {
        var now = Environment.TickCount64;
        if (now < nextClick) return false;
        nextClick = now + ClickEveryMs;
        return true;
    }

    private void TryInteract(uint baseId)
    {
        var now = Environment.TickCount64;
        if (now < nextInteract || GenericHelpers.IsOccupied()) return;
        IGameObject? target = Svc.Objects.FirstOrDefault(o => o.BaseId == baseId && o.IsTargetable);
        if (target is null) return;

        nextInteract = now + InteractEveryMs;
        Svc.Targets.Target = target;
        TargetSystem.Instance()->InteractWithObject((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target.Address, false);
    }

    private static string Describe(Step step) => step switch
    {
        Step.ClosingRetainers => "closing the retainer list",
        Step.ToDoor => "walking to the door",
        Step.LeavingRoom => "leaving the inn room",
        Step.ToInnkeeper => "travelling to the innkeeper",
        Step.EnteringRoom => "entering the inn room",
        Step.ToBell => "walking to the summoning bell",
        Step.UsingBell => "opening the summoning bell",
        Step.ToCounter => "travelling to the Twin Adder counter",
        Step.StartingDelivery => "starting the delivery",
        _ => "idle",
    };

    public void DrawRow()
    {
        var enabled = Enabled;
        if (ImGui.Checkbox($"{Name}##GridaniaTripsEnabled", ref enabled))
        {
            Enabled = enabled;
            Plugin.Configuration.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(Description);
        DrawPluginDot("MTR", "MappingTheRealm", PluginDetection.MappingTheRealmInternalName, MappingTheRealmIpc.IsWorking, "Does the travelling, for both trips.");
        DrawPluginDot("AR", "AutoRetainer", PluginDetection.AutoRetainerInternalName, AutoRetainerIpc.IsWorking, "Does the delivering. Only GC delivery needs it.");

        ImGui.Indent();
        ImGui.BeginDisabled(!EffectivelyEnabled);

        ImGui.BeginDisabled(IsRunning || !MappingTheRealmIpc.IsAvailable);
        if (ImGui.Button("Inn & bell##GridaniaTrips")) Start(Trip.Inn);
        CommandTooltip("inn");
        ImGui.SameLine();
        ImGui.BeginDisabled(!AutoRetainerIpc.CanDeliver);
        if (ImGui.Button("GC delivery##GridaniaTrips")) Start(Trip.GrandCompany);
        CommandTooltip("gc");
        ImGui.EndDisabled();
        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(!IsRunning);
        if (ImGui.Button("Stop##GridaniaTrips")) Stop();
        ImGui.EndDisabled();

        if (IsRunning) ImGui.TextDisabled($"Currently {Describe(step)}...");
        ImGui.EndDisabled();
        ImGui.Unindent();
    }

    /// <summary>Shown on a greyed-out button too.</summary>
    private void CommandTooltip(string subcommand)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip($"/{CommandName} {subcommand}");
    }

    /// <summary>Same dots as NavmeshStatus: green answers our calls, yellow is
    /// loaded but doesn't, hollow grey is off or not installed.</summary>
    private static void DrawPluginDot(string label, string plugin, string internalName, bool working, string role)
    {
        var loaded = PluginDetection.IsPluginLoaded(internalName);
        var state = working ? "Working."
            : loaded ? "Loaded, but not answering properly. Try reloading or updating it."
            : PluginDetection.IsPluginInstalled(internalName) ? "Installed, but turned off." : "Not installed.";
        ImGui.SameLine(0, ImGui.GetStyle().ItemSpacing.X * 2);
        NavmeshStatus.Dot(label, working ? UiColors.Enabled : loaded ? NavmeshStatus.Broken : null, $"{plugin}: {state}\n{role}");
    }

    private void Stop()
    {
        if (IsRunning) Finish("stopped", MessageKind.Reply);
        else Print($"{Name}: nothing running.");
    }

    public void HandleCommand(string[] args)
    {
        // Trips only exist once EffectivelyEnabled; otherwise falls through.
        if (EffectivelyEnabled && args.Length >= 1)
        {
            switch (args[0].ToLowerInvariant())
            {
                case "inn": Start(Trip.Inn); return;
                case "gc": Start(Trip.GrandCompany); return;
                case "stop": Stop(); return;
            }
        }

        if (args.Length == 0 || !ResolveBool(args[0], Enabled, out var enabledSelf))
        {
            Print($"Usage: /Nonuglon {CommandName} <on|off|toggle{(EffectivelyEnabled ? "|inn|gc|stop" : "")}>");
            return;
        }

        var previous = Enabled;
        Enabled = enabledSelf;
        Plugin.Configuration.Save();
        ReportStateChange(Name, previous, enabledSelf);
    }

    public void OnMasterDisabled() => Finish("Commands turned off", quiet: true);

    public void Dispose() => Finish("plugin unloaded", quiet: true);
}
