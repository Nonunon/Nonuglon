using System.Numerics;
using Dalamud.Hooking;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using Nonuglon.Support;

namespace Nonuglon.Tweaks;

/// <summary>Keeps autorun going through instant actions. UseActionLocation
/// calls the game's "cancel automatic movement" function itself when the action
/// targets something other than you, so that one call is skipped. Every other
/// cancel (movement keys, the autorun key, NPCs) goes through as normal.</summary>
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

    // Not in ClientStructs. Ends autorun, auto-follow and lock-on movement,
    // depending on the mode byte at +0x585 (3 = autorun, what IsAutoRunning reads).
    private const string CancelSignature =
        "48 89 5C 24 08 57 48 83 EC 20 48 8B D9 BF 00 00 00 E0 0F B6 89 ?? ?? ?? ?? 83 E9 02 74 ?? 83 E9 01 74 ?? 83 E9 01 74 ?? 83 F9 01";

    private delegate void CancelAutoMoveDelegate(void* self);

    private Hook<CancelAutoMoveDelegate>? cancelHook;
    private Hook<ActionManager.Delegates.UseActionLocation>? useActionLocationHook;
    private bool keepRunning;

    protected override void Enable()
    {
        cancelHook ??= Svc.Hook.HookFromSignature<CancelAutoMoveDelegate>(CancelSignature, CancelDetour);
        useActionLocationHook ??= Svc.Hook.HookFromAddress<ActionManager.Delegates.UseActionLocation>(
            (nint)ActionManager.MemberFunctionPointers.UseActionLocation, UseActionLocationDetour);

        cancelHook.Enable();
        useActionLocationHook.Enable();
    }

    protected override void Disable()
    {
        useActionLocationHook?.Disable();
        cancelHook?.Disable();
    }

    public override void Dispose()
    {
        base.Dispose();
        useActionLocationHook?.Dispose();
        cancelHook?.Dispose();
    }

    private bool UseActionLocationDetour(ActionManager* manager, ActionType actionType, uint actionId, ulong targetId,
        Vector3* location, uint extraParam, byte a7)
    {
        var previous = keepRunning;
        keepRunning = actionType == ActionType.Action && InputManager.IsAutoRunning() && IsInstant(manager, actionId);
        try { return useActionLocationHook!.Original(manager, actionType, actionId, targetId, location, extraParam, a7); }
        finally { keepRunning = previous; }
    }

    private void CancelDetour(void* self)
    {
        if (keepRunning)
        {
            FileLog.Verbose($"[{Name}] Kept autorun going through an action.");
            return;
        }

        cancelHook!.Original(self);
    }

    // applyProcs: Swiftcast, Dualcast and the like count as instant.
    private static bool IsInstant(ActionManager* manager, uint actionId) =>
        ActionManager.GetAdjustedCastTime(ActionType.Action, manager->GetAdjustedActionId(actionId), true, null) <= 0;
}
