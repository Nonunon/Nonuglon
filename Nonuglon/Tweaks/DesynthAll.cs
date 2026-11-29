using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using ECommons.Automation.NeoTaskManager;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Controllers;
using KamiToolKit.Nodes;
using Nonuglon.Support;

namespace Nonuglon.Tweaks;

/// <summary>Ported from PandorasBox's
/// (https://github.com/PunishXIV/PandorasBox, BSD-3-Clause)
/// Features/UI/Desynth.cs, with the button as a native KamiToolKit node beside
/// node 6 instead of an ImGui overlay. Same loop: desynth the first listed item,
/// confirm, close the result, repeat until the list is empty, YesAlready paused.
/// Upstream's item-list hook is dropped (it fills a list nothing reads).</summary>
public unsafe class DesynthAll : TweakBase
{
    public override string Name => "Desynth All";
    public override string Description => "Adds a \"Desynth All\" button to the Desynthesis window that desynths every item in the current list. Check the list first: it takes everything shown.";
    public override TweakCategory Category => TweakCategory.Items;

    public override bool ConfigEnabled
    {
        get => Plugin.Configuration.DesynthAllEnabled;
        set => Plugin.Configuration.DesynthAllEnabled = value;
    }

    public override string[] CommandNames => ["desynthall", "desynth"];

    private const string AddonName = "SalvageItemSelector";
    private const string DialogName = "SalvageDialog";
    private const string ResultName = "SalvageResult";
    private const string PandoraFeature = "Desynth";
    private const uint AnchorNodeId = 6;
    private const float AnchorGap = 12f;
    private static readonly Vector2 ButtonSize = new(200f, 28f);
    private const string IdleText = "Desynth All";
    private const string BusyText = "Desynthing. Click to abort.";
    private const string MountedText = "Dismount first";

    private readonly TaskManager taskManager = new();
    private AddonController? controller;
    private TextButtonNode? button;
    private bool wantEnabled;
    private bool desynthing;

    private bool pandoraSuppressed;
    private bool pandoraStillOn;
    private long nextPandoraCheck;

    protected override void Enable()
    {
        wantEnabled = true;
        Svc.PluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        CheckPandora();
        KamiToolKitHost.Ready.ContinueWith(_ => Svc.Framework.RunOnFrameworkThread(CreateController),
            TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    protected override void Disable()
    {
        wantEnabled = false;
        Svc.PluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        StopDesynthing();
        controller?.Dispose();
        controller = null;
        DisposeButton();
        RestorePandora();
    }

    public override void Dispose()
    {
        base.Dispose();
        YesAlreadyLock.Dispose();
    }

    public override bool HasWarning => Enabled && (KamiToolKitHost.Failed || pandoraStillOn);

    // -- Native button --

    private void CreateController()
    {
        if (!wantEnabled || controller != null) return;
        controller = new AddonController
        {
            AddonName = AddonName,
            OnSetup = OnSetup,
            OnFinalize = _ =>
            {
                StopDesynthing();
                DisposeButton();
            },
            OnUpdate = OnUpdate,
        };
        controller.Enable();
    }

    private void OnSetup(AtkUnitBase* addon)
    {
        DisposeButton();
        button = new TextButtonNode
        {
            String = IdleText,
            Size = ButtonSize,
            OnClick = OnClick,
        };
        Place(addon);
        button.AttachNode(addon);
    }

    private void OnUpdate(AtkUnitBase* addon)
    {
        Place(addon);

        // A task that timed out aborts the queue before the loop's own stop.
        if (desynthing && !taskManager.IsBusy) StopDesynthing();
        UpdateLabel();

        if (Environment.TickCount64 >= nextPandoraCheck)
        {
            nextPandoraCheck = Environment.TickCount64 + 1000;
            CheckPandora();
        }
    }

    // Just right of node 6, where upstream puts its overlay.
    private void Place(AtkUnitBase* addon)
    {
        if (button == null) return;
        var node = addon->GetNodeById(AnchorNodeId);
        if (node == null) return;

        var scale = addon->Scale > 0f ? addon->Scale : 1f;
        var local = new Vector2(node->ScreenX - addon->X, node->ScreenY - addon->Y) / scale;
        button.Position = local + new Vector2(node->Width * node->ScaleX + AnchorGap, 0f);
    }

    private void UpdateLabel()
    {
        if (button == null) return;
        var text = desynthing ? BusyText : Mounted ? MountedText : IdleText;
        if (button.String != text) button.String = text;
    }

    private void DisposeButton()
    {
        button?.Dispose();
        button = null;
    }

    private void OnClick()
    {
        if (desynthing) StopDesynthing();
        else if (Mounted) CommandText.Print("Dismount before desynthesizing.", MessageKind.Failure);
        else StartDesynthing();
    }

    // -- Desynthesis (upstream's task flow) --

    private static bool Mounted => Svc.Condition[ConditionFlag.Mounted];
    private static bool Occupied => Svc.Condition[ConditionFlag.Occupied];

    private void StartDesynthing()
    {
        desynthing = true;
        UpdateLabel();
        taskManager.Enqueue(YesAlreadyLock.Lock, "DesynthAll: pause YesAlready");
        taskManager.Enqueue(Loop, "DesynthAll: loop");
    }

    private void StopDesynthing()
    {
        if (taskManager.IsBusy) taskManager.Abort();
        YesAlreadyLock.Unlock();
        desynthing = false;
        UpdateLabel();
    }

    private void Loop()
    {
        var addon = (AddonSalvageItemSelector*)GetAddon(AddonName);
        if (addon == null || addon->ItemCount == 0)
        {
            StopDesynthing();
            return;
        }
        taskManager.Enqueue(DesynthFirst, "DesynthAll: desynth");
        taskManager.Enqueue(ConfirmDesynth, "DesynthAll: confirm", new TaskManagerConfiguration(2000));
        taskManager.Enqueue(CloseResults, "DesynthAll: close results", new TaskManagerConfiguration(9000));
        taskManager.EnqueueDelay(500);
        taskManager.Enqueue(Loop, "DesynthAll: repeat");
    }

    private static AtkUnitBase* GetAddon(string name)
    {
        var addon = (AtkUnitBase*)Svc.GameGui.GetAddonByName(name).Address;
        return addon != null && addon->IsVisible ? addon : null;
    }

    private static bool? DesynthFirst()
    {
        if (Occupied) return false;
        var addon = GetAddon(AddonName);
        if (addon == null) return null;
        var values = stackalloc AtkValue[2];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 12 };
        values[1] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        addon->FireCallback(2, values);
        return true;
    }

    private static bool? ConfirmDesynth()
    {
        if (Occupied) return false;
        var dialog = GetAddon(DialogName);
        if (dialog == null) return false;
        var values = stackalloc AtkValue[2];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[1] = new AtkValue { Type = AtkValueType.Bool, Byte = 0 };
        dialog->FireCallback(2, values);
        return Svc.Condition[ConditionFlag.Occupied39];
    }

    private static bool? CloseResults()
    {
        if (Occupied) return false;
        var result = GetAddon(ResultName);
        if (result == null) return false;
        result->Close(true);
        return true;
    }

    // -- Pandora's Box handoff (same as Extract All Materia) --

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.AffectedInternalNames.Contains(PluginDetection.PandorasBoxInternalName)) CheckPandora();
    }

    private void CheckPandora()
    {
        if (!Plugin.Configuration.DesynthAllDisablePandora || PandorasBoxIpc.GetFeatureEnabled(PandoraFeature) != true)
        {
            pandoraStillOn = false;
            return;
        }

        pandoraStillOn = !PandorasBoxIpc.SetFeatureEnabled(PandoraFeature, false);
        if (pandoraStillOn)
        {
            Svc.Log.Warning($"[{Name}] Couldn't switch off Pandora's Box's Desynth All.");
            return;
        }
        pandoraSuppressed = true;
        Svc.Log.Information($"[{Name}] Switched off Pandora's Box's Desynth All while this is on.");
    }

    private void RestorePandora()
    {
        pandoraStillOn = false;
        if (!pandoraSuppressed) return;
        pandoraSuppressed = false;
        if (PandorasBoxIpc.SetFeatureEnabled(PandoraFeature, true))
            Svc.Log.Information($"[{Name}] Switched Pandora's Box's Desynth All back on.");
    }

    // -- Config UI --

    public override void DrawOptions()
    {
        var disablePandora = Plugin.Configuration.DesynthAllDisablePandora;
        if (ImGui.Checkbox("Turn off Pandora's Box's Desynth All while this is on##DesynthAll", ref disablePandora))
        {
            Plugin.Configuration.DesynthAllDisablePandora = disablePandora;
            Plugin.Configuration.Save();
            if (Enabled)
            {
                if (disablePandora) CheckPandora();
                else RestorePandora();
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Only for this session: Pandora's own setting isn't changed, and it's switched back on when this tweak turns off.");

        ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX());
        if (KamiToolKitHost.Failed)
            ImGui.TextColored(UiColors.Warning, "KamiToolKit failed to initialize (see /xllog), so the button can't be added.");
        if (pandoraStillOn)
            ImGui.TextColored(UiColors.Warning, "Pandora's Box's Desynth All is on and couldn't be switched off, so both buttons may show.");
        else if (pandoraSuppressed)
            ImGui.TextDisabled("Pandora's Box's Desynth All is switched off for now.");
        ImGui.PopTextWrapPos();
    }
}
