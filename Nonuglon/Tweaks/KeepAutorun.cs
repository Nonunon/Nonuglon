using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using Nonuglon.Support;

namespace Nonuglon.Tweaks;

/// <summary>Keeps autorun going through instant actions. What stops it is the
/// game's "Automatically face target when using action" step, which replaces
/// autorun with a turn toward the target. Here the player faces the target only
/// while the action is sent (the server wants that), then faces forward again.
/// </summary>
public unsafe class KeepAutorun : TweakBase
{
    public override string Name => "Keep Autorunning";
    public override string Description => "Autorun keeps going when you use an instant action, in and out of combat. Actions with a cast time still stop it, since moving would interrupt the cast.";
    public override TweakCategory Category => TweakCategory.Travel;

    public override bool ConfigEnabled
    {
        get => Plugin.Configuration.KeepAutorunEnabled;
        set => Plugin.Configuration.KeepAutorunEnabled = value;
    }

    public override string[] CommandNames => ["keepautorun", "autorun"];

    private const ulong NoTarget = 0xE0000000;

    private Hook<ActionManager.Delegates.AutoFaceTargetPosition>? autoFaceHook;
    private Hook<ActionManager.Delegates.UseActionLocation>? useActionLocationHook;
    // Inside UseActionLocation at all / inside it for an action autorun should survive.
    private bool insideAction;
    private bool keepRunning;
    private float? rotationToRestore;

    protected override void Enable()
    {
        autoFaceHook ??= Svc.Hook.HookFromAddress<ActionManager.Delegates.AutoFaceTargetPosition>(
            (nint)ActionManager.MemberFunctionPointers.AutoFaceTargetPosition, AutoFaceDetour);
        useActionLocationHook ??= Svc.Hook.HookFromAddress<ActionManager.Delegates.UseActionLocation>(
            (nint)ActionManager.MemberFunctionPointers.UseActionLocation, UseActionLocationDetour);

        autoFaceHook.Enable();
        useActionLocationHook.Enable();
    }

    protected override void Disable()
    {
        useActionLocationHook?.Disable();
        autoFaceHook?.Disable();
    }

    public override void Dispose()
    {
        base.Dispose();
        useActionLocationHook?.Dispose();
        autoFaceHook?.Dispose();
    }

    public override void DrawOptions()
    {
        if (!PluginDetection.IsPluginLoaded(PluginDetection.WrathInternalName)) return;

        ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX());
        ImGui.TextDisabled("Wrath Combo is on. Its Auto-Rotation turns you toward targets by itself. Those turns are skipped while you autorun, but small hiccups are possible.");
        ImGui.PopTextWrapPos();
    }

    private bool UseActionLocationDetour(ActionManager* manager, ActionType actionType, uint actionId, ulong targetId,
        Vector3* location, uint extraParam, byte a7)
    {
        // Nested calls are already covered by the outer one.
        if (insideAction)
            return useActionLocationHook!.Original(manager, actionType, actionId, targetId, location, extraParam, a7);

        insideAction = true;
        keepRunning = actionType == ActionType.Action && InputManager.IsAutoRunning() && IsInstant(manager, actionId);
        try
        {
            return useActionLocationHook!.Original(manager, actionType, actionId, targetId, location, extraParam, a7);
        }
        finally
        {
            insideAction = false;
            keepRunning = false;
            if (rotationToRestore is { } rotation)
            {
                rotationToRestore = null;
                var player = Control.Instance()->LocalPlayer;
                if (player != null) player->SetRotation(rotation);
                FileLog.Verbose($"[{Name}] Action {actionId}: faced the target and back, autorunning={InputManager.IsAutoRunning()}.");
            }
        }
    }

    private void AutoFaceDetour(ActionManager* manager, Vector3* position, ulong followTargetId)
    {
        // Wrath Combo's Auto-Rotation turns toward its target before using the
        // action. The action does its own facing, so that turn can be dropped.
        // Calls without a target (Boss Mod dodging a gaze) still go through.
        if (!insideAction && followTargetId != NoTarget && InputManager.IsAutoRunning())
        {
            FileLog.Verbose($"[{Name}] Skipped a turn toward a target outside an action.");
            return;
        }

        var player = Control.Instance()->LocalPlayer;
        if (!keepRunning || player == null || position == null || !AutoFaceOn())
        {
            autoFaceHook!.Original(manager, position, followTargetId);
            return;
        }

        rotationToRestore ??= player->Rotation;
        var dx = position->X - player->Position.X;
        var dz = position->Z - player->Position.Z;
        if (dx * dx + dz * dz > 0.0001f)
            player->SetRotation(MathF.Atan2(dx, dz));
    }

    private static bool AutoFaceOn() =>
        Svc.GameConfig.TryGet(UiControlOption.AutoFaceTargetOnAction, out bool on) && on;

    // applyProcs: Swiftcast, Dualcast and the like count as instant.
    private static bool IsInstant(ActionManager* manager, uint actionId) =>
        ActionManager.GetAdjustedCastTime(ActionType.Action, manager->GetAdjustedActionId(actionId), true, null) <= 0;
}
