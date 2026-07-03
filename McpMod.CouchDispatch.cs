using System;
using System.Collections.Generic;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

public static partial class McpMod
{
    private enum CouchActionBacking
    {
        NativeMultiplayer,
        CouchUiShim,
        CompatibilityFallback
    }

    private readonly struct CouchActionRequest
    {
        public CouchActionRequest(int slot, string action, Dictionary<string, JsonElement> data, RunState runState, Player player)
        {
            Slot = slot;
            Action = action;
            Data = data;
            RunState = runState;
            Player = player;
        }

        public int Slot { get; }
        public string Action { get; }
        public Dictionary<string, JsonElement> Data { get; }
        public RunState RunState { get; }
        public Player Player { get; }
    }

    private static Dictionary<string, object?> ExecuteCouchActionThroughAdapters(
        int slot,
        string action,
        Dictionary<string, JsonElement> data)
    {
        if (action == "menu_select")
            return ExecuteCouchMenuAction(data);

        if (!RequireRun(out var runState, out var error))
            return error;
        if (!RequireCouchPlayer(runState, slot, out var player, out error))
            return error;

        EnsureCouchLifecycleReady();

        if (!RequireNoBlockingFtue(out error))
            return error;

        if (RunManager.Instance.NetService.Type.IsMultiplayer())
            RunManager.Instance.ActionExecutor.Unpause();

        var request = new CouchActionRequest(slot, action, data, runState, player);
        var backing = GetCouchActionBacking(action);
        LogCouchActionStart(request, backing);

        var pendingChoiceResult = TryExecutePendingCouchCardChoice(player, action, data);
        if (pendingChoiceResult != null)
            return LogCouchActionResult(request, CouchActionBacking.CouchUiShim, "pending_card_choice", pendingChoiceResult);

        var pendingRewardResult = TryExecutePendingCouchRewardAction(player, action, data);
        if (pendingRewardResult != null)
            return LogCouchActionResult(request, CouchActionBacking.CouchUiShim, "pending_reward", pendingRewardResult);

        var result = DispatchCouchAction(request);
        return LogCouchActionResult(request, backing, "dispatch", result);
    }

    private static Dictionary<string, object?> DispatchCouchAction(CouchActionRequest request)
    {
        return request.Action switch
        {
            "play_card" or "use_potion" or "discard_potion" or "end_turn" or "undo_end_turn"
                => ExecuteCouchCombatAction(request),

            "choose_map_node" or "claim_treasure_relic" or "proceed"
                => ExecuteCouchRunProgressionAction(request),

            "choose_event_option" or "advance_dialogue"
                => ExecuteCouchEventAction(request),

            "choose_rest_option"
                => ExecuteCouchRestAction(request),

            "shop_purchase"
                => ExecuteCouchShopAction(request),

            "claim_reward" or "select_card_reward" or "skip_card_reward"
                => ExecuteCouchRewardAction(request),

            "select_card" or "confirm_selection" or "cancel_selection"
                or "select_bundle" or "confirm_bundle_selection" or "cancel_bundle_selection"
                or "combat_select_card" or "combat_confirm_selection"
                or "select_relic" or "skip_relic_selection"
                or "crystal_sphere_set_tool" or "crystal_sphere_click_cell" or "crystal_sphere_proceed"
                => ExecuteCouchSelectionAction(request),

            _ => Error($"Unknown couch action: {request.Action}")
        };
    }

    private static Dictionary<string, object?> ExecuteCouchMenuAction(Dictionary<string, JsonElement> data)
    {
        var option = data.TryGetValue("option", out var optElem) ? optElem.GetString() ?? "" : "";
        var seed = data.TryGetValue("seed", out var seedElem) ? seedElem.GetString() : null;
        return ExecuteMenuSelect(option, seed);
    }

    private static Dictionary<string, object?> ExecuteCouchCombatAction(CouchActionRequest request)
    {
        return request.Action switch
        {
            "play_card" => WithCouchLocalContext(request.Player, () => ExecutePlayCard(request.Player, request.Data)),
            "use_potion" => WithCouchLocalContext(request.Player, () => ExecuteUsePotion(request.Player, request.Data)),
            "discard_potion" => WithCouchLocalContext(request.Player, () => ExecuteDiscardPotion(request.Player, request.Data)),
            "end_turn" => RunManager.Instance.NetService.Type.IsMultiplayer()
                ? ExecuteMultiplayerEndTurn(request.Player)
                : ExecuteSinglePlayerEndTurnFor(request.Player),
            "undo_end_turn" => RunManager.Instance.NetService.Type.IsMultiplayer()
                ? ExecuteUndoEndTurn(request.Player)
                : Error("Undo end turn is only available in multiplayer runs"),
            _ => Error($"Unknown couch combat action: {request.Action}")
        };
    }

    private static Dictionary<string, object?> ExecuteCouchRunProgressionAction(CouchActionRequest request)
    {
        return request.Action switch
        {
            "choose_map_node" => ExecuteCouchChooseMapNode(request.Player, request.Data),
            "claim_treasure_relic" => ExecuteCouchClaimTreasureRelic(request.Player, request.Data),
            "proceed" => ExecuteCouchProceed(request.Player),
            _ => Error($"Unknown couch progression action: {request.Action}")
        };
    }

    private static Dictionary<string, object?> ExecuteCouchEventAction(CouchActionRequest request)
    {
        return request.Action switch
        {
            "choose_event_option" => ExecuteCouchChooseEventOption(request.Player, request.Data),
            "advance_dialogue" => WithCouchLocalContext(request.Player, ExecuteAdvanceDialogue),
            _ => Error($"Unknown couch event action: {request.Action}")
        };
    }

    private static Dictionary<string, object?> ExecuteCouchRestAction(CouchActionRequest request)
    {
        return request.Action switch
        {
            "choose_rest_option" => ExecuteCouchChooseRestOption(request.Player, request.Data),
            _ => Error($"Unknown couch rest action: {request.Action}")
        };
    }

    private static Dictionary<string, object?> ExecuteCouchShopAction(CouchActionRequest request)
    {
        return request.Action switch
        {
            "shop_purchase" => ExecuteCouchShopPurchase(request.Player, request.Data),
            _ => Error($"Unknown couch shop action: {request.Action}")
        };
    }

    private static Dictionary<string, object?> ExecuteCouchRewardAction(CouchActionRequest request)
    {
        if (!HasVisibleNativeCouchRewardOverlay(request.Player))
            return Error("No reward screen is open for this couch slot");

        return request.Action switch
        {
            "claim_reward" => WithCouchLocalContext(request.Player, () => ExecuteClaimReward(request.Data)),
            "select_card_reward" => WithCouchLocalContext(request.Player, () => ExecuteSelectCardReward(request.Data)),
            "skip_card_reward" => WithCouchLocalContext(request.Player, ExecuteSkipCardReward),
            _ => Error($"Unknown couch reward action: {request.Action}")
        };
    }

    private static Dictionary<string, object?> ExecuteCouchSelectionAction(CouchActionRequest request)
    {
        return request.Action switch
        {
            "select_card" => WithCouchLocalContext(request.Player, () => ExecuteSelectCard(request.Data)),
            "confirm_selection" => WithCouchLocalContext(request.Player, ExecuteConfirmSelection),
            "cancel_selection" => WithCouchLocalContext(request.Player, ExecuteCancelSelection),
            "select_bundle" => WithCouchLocalContext(request.Player, () => ExecuteSelectBundle(request.Data)),
            "confirm_bundle_selection" => WithCouchLocalContext(request.Player, ExecuteConfirmBundleSelection),
            "cancel_bundle_selection" => WithCouchLocalContext(request.Player, ExecuteCancelBundleSelection),
            "combat_select_card" => WithCouchLocalContext(request.Player, () => ExecuteCombatSelectCard(request.Data)),
            "combat_confirm_selection" => WithCouchLocalContext(request.Player, ExecuteCombatConfirmSelection),
            "select_relic" => WithCouchLocalContext(request.Player, () => ExecuteSelectRelic(request.Data)),
            "skip_relic_selection" => WithCouchLocalContext(request.Player, ExecuteSkipRelicSelection),
            "crystal_sphere_set_tool" => WithCouchLocalContext(request.Player, () => ExecuteCrystalSphereSetTool(request.Data)),
            "crystal_sphere_click_cell" => WithCouchLocalContext(request.Player, () => ExecuteCrystalSphereClickCell(request.Data)),
            "crystal_sphere_proceed" => WithCouchLocalContext(request.Player, ExecuteCrystalSphereProceed),
            _ => Error($"Unknown couch selection action: {request.Action}")
        };
    }

    private static Dictionary<string, object?> WithCouchLocalContext(Player player, Func<Dictionary<string, object?>> execute)
    {
        using (UseCouchLocalContext(player))
            return execute();
    }

    private static bool RequireRun(out RunState runState, out Dictionary<string, object?> error)
    {
        runState = null!;
        error = null!;

        if (!RunManager.Instance.IsInProgress)
        {
            error = Error("No run in progress");
            return false;
        }

        var currentRunState = RunManager.Instance.DebugOnlyGetState();
        if (currentRunState == null)
        {
            error = Error("Run state unavailable");
            return false;
        }

        runState = currentRunState;
        return true;
    }

    private static bool RequireCouchPlayer(
        RunState runState,
        int slot,
        out Player player,
        out Dictionary<string, object?> error)
    {
        player = null!;
        error = null!;

        var slotPlayer = GetPlayerBySlot(runState, slot);
        if (slotPlayer == null)
        {
            error = Error($"No player exists at couch slot {slot}");
            return false;
        }

        player = slotPlayer;
        return true;
    }

    private static bool RequireCombatPlayPhase(out Dictionary<string, object?> error)
    {
        error = null!;
        if (!CombatManager.Instance.IsInProgress)
        {
            error = Error("Not in combat");
            return false;
        }

        if (!IsCombatPlayPhase())
        {
            error = Error("Not in play phase");
            return false;
        }

        return true;
    }

    private static bool RequireNoBlockingFtue(out Dictionary<string, object?> error)
    {
        error = null!;
        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root != null && IsAnyFtueVisible(tree.Root))
        {
            error = Error("Blocking popup active. Use menu_select with one of the advertised popup options before gameplay actions.");
            return false;
        }

        return true;
    }

    private static bool RequireRoom<T>(out T room, out Dictionary<string, object?> error) where T : class
    {
        room = null!;
        error = null!;

        if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is not T currentRoom)
        {
            error = Error($"{typeof(T).Name} is not open");
            return false;
        }

        room = currentRoom;
        return true;
    }

    private static CouchActionBacking GetCouchActionBacking(string action)
    {
        return action switch
        {
            "choose_map_node" or "claim_treasure_relic" or "end_turn" or "undo_end_turn" or "proceed"
                => CouchActionBacking.NativeMultiplayer,

            "play_card" or "use_potion" or "discard_potion"
                => CouchActionBacking.NativeMultiplayer,

            "choose_event_option" or "choose_rest_option"
                => CouchActionBacking.CompatibilityFallback,

            "shop_purchase" or "claim_reward" or "select_card_reward" or "skip_card_reward"
                or "select_card" or "confirm_selection" or "cancel_selection"
                or "select_bundle" or "confirm_bundle_selection" or "cancel_bundle_selection"
                or "combat_select_card" or "combat_confirm_selection"
                or "select_relic" or "skip_relic_selection"
                or "advance_dialogue"
                or "crystal_sphere_set_tool" or "crystal_sphere_click_cell" or "crystal_sphere_proceed"
                => CouchActionBacking.CouchUiShim,

            _ => CouchActionBacking.CompatibilityFallback
        };
    }

    private static void LogCouchActionStart(CouchActionRequest request, CouchActionBacking backing)
    {
        GD.Print($"[STS2 MCP] Couch action start: action={request.Action} backing={backing} slot={request.Slot} player={request.Player.NetId} room={request.RunState.CurrentRoom?.GetType().Name ?? "none"} state={RunManager.Instance.NetService.Type}");
    }

    private static Dictionary<string, object?> LogCouchActionResult(
        CouchActionRequest request,
        CouchActionBacking backing,
        string path,
        Dictionary<string, object?> result)
    {
        var status = result.TryGetValue("status", out var value) ? value?.ToString() : "unknown";
        GD.Print($"[STS2 MCP] Couch action done: action={request.Action} backing={backing} path={path} slot={request.Slot} player={request.Player.NetId} status={status}");
        return result;
    }
}
