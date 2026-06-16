using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

public static partial class McpMod
{
    private static void HandleGetCouchState(HttpListenerRequest request, HttpListenerResponse response)
    {
        int slot = ParseSlot(request.QueryString["slot"]);

        try
        {
            var stateTask = RunOnMainThread(() => BuildCouchGameState(slot));
            SendJson(response, stateTask.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[STS2 MCP] HandleGetCouchState: {ex}");
            SendError(response, 500, $"Failed to read couch state: {ex.Message}");
        }
    }

    private static void HandlePostCouchAction(HttpListenerRequest request, HttpListenerResponse response)
    {
        string body;
        using (var reader = new StreamReader(request.InputStream, request.ContentEncoding))
            body = reader.ReadToEnd();

        Dictionary<string, JsonElement>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
        }
        catch
        {
            SendError(response, 400, "Invalid JSON");
            return;
        }

        if (parsed == null || !parsed.TryGetValue("action", out var actionElem))
        {
            SendError(response, 400, "Missing 'action' field");
            return;
        }

        int slot = parsed.TryGetValue("slot", out var slotElem) && slotElem.TryGetInt32(out var parsedSlot)
            ? parsedSlot
            : ParseSlot(request.QueryString["slot"]);
        string action = actionElem.GetString() ?? "";

        try
        {
            var resultTask = action is "save_and_quit_run" or "save_run_for_later" or "abandon_run"
                ? RunOnMainThread(() => ExecuteRunLifecycleAction(action))
                : RunOnMainThread(() => ExecuteCouchAction(slot, action, parsed));
            SendJson(response, resultTask.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            SendError(response, 500, $"Couch action failed: {ex.Message}");
        }
    }

    private static Dictionary<string, object?> BuildCouchGameState(int slot)
    {
        Dictionary<string, object?> baseState;
        Player? player = null;
        int playerCount = 0;

        if (RunManager.Instance.IsInProgress)
        {
            var runState = RunManager.Instance.DebugOnlyGetState();
            if (runState != null)
            {
                playerCount = runState.Players.Count;
                player = GetPlayerBySlot(runState, slot);
            }
        }

        if (!RunManager.Instance.IsInProgress)
        {
            baseState = BuildGameState();
        }
        else if (RunManager.Instance.NetService.Type.IsMultiplayer())
        {
            baseState = BuildMultiplayerGameState();
        }
        else
        {
            baseState = BuildGameState();
        }

        var shared = CloneForSharedScreen(baseState);
        var result = new Dictionary<string, object?>(baseState)
        {
            ["couch"] = new Dictionary<string, object?>
            {
                ["enabled"] = true,
                ["requested_slot"] = slot,
                ["assigned_slot"] = player == null ? null : slot,
                ["player_count"] = playerCount,
                ["mode"] = RunManager.Instance.IsInProgress
                    ? RunManager.Instance.NetService.Type.ToString().ToLowerInvariant()
                    : "menu"
            },
            ["shared"] = shared
        };

        if (player != null)
        {
            var playerState = BuildPlayerState(player);
            AddCouchTurnState(playerState, player);
            result["player"] = playerState;
            result["player_slot"] = slot;
            result["player_id"] = player.NetId.ToString();

            if (TryBuildPendingCouchCardChoiceState(player, out var pendingCardChoiceState))
            {
                var pendingScreenType = pendingCardChoiceState.TryGetValue("screen_type", out var pendingScreenTypeObj)
                    ? pendingScreenTypeObj as string
                    : null;
                var stateType = pendingScreenType switch
                {
                    "bundle" => "bundle_select",
                    "relic" => "relic_select",
                    "player" => "player_select",
                    "hand" => "hand_select",
                    _ => "card_select"
                };
                result["state_type"] = stateType;
                result[stateType switch
                {
                    "bundle_select" => "bundle_select",
                    "relic_select" => "relic_select",
                    "player_select" => "player_select",
                    "hand_select" => "hand_select",
                    _ => "card_select"
                }] = pendingCardChoiceState;
            }
            else if (RunManager.Instance.IsInProgress
                && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is EventRoom eventRoom)
            {
                var stateType = result.TryGetValue("state_type", out var stateTypeObj)
                    ? stateTypeObj as string
                    : null;
                if (!IsOverlayStateType(stateType) || !ShouldShowOverlayForCouchPlayer(stateType, player))
                {
                    result["state_type"] = "event";
                    result["event"] = BuildCouchEventState(eventRoom, player);
                }
            }
        }
        else if (slot > 0 && RunManager.Instance.IsInProgress)
        {
            result["state_type"] = "couch_lobby";
            result["message"] = $"Waiting for local multiplayer player slot {slot + 1}.";
        }

        if (RunManager.Instance.IsInProgress)
        {
            var runState = RunManager.Instance.DebugOnlyGetState();
            if (runState != null)
                result["players"] = BuildCouchPlayersState(runState);
        }

        return result;
    }

    private static Dictionary<string, object?> ExecuteCouchAction(
        int slot,
        string action,
        Dictionary<string, JsonElement> data)
    {
        if (action == "menu_select")
        {
            var option = data.TryGetValue("option", out var optElem) ? optElem.GetString() ?? "" : "";
            var seed = data.TryGetValue("seed", out var seedElem) ? seedElem.GetString() : null;
            return ExecuteMenuSelect(option, seed);
        }

        if (!RunManager.Instance.IsInProgress)
            return Error("No run in progress");

        var runState = RunManager.Instance.DebugOnlyGetState();
        if (runState == null)
            return Error("Run state unavailable");

        var player = GetPlayerBySlot(runState, slot);
        if (player == null)
            return Error($"No player exists at couch slot {slot}");

        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root != null && IsAnyFtueVisible(tree.Root))
            return Error("Blocking popup active. Use menu_select with one of the advertised popup options before gameplay actions.");

        if (RunManager.Instance.NetService.Type.IsMultiplayer())
            RunManager.Instance.ActionExecutor.Unpause();

        var pendingChoiceResult = TryExecutePendingCouchCardChoice(player, action, data);
        if (pendingChoiceResult != null)
            return pendingChoiceResult;

        return action switch
        {
            "play_card" => ExecutePlayCard(player, data),
            "use_potion" => ExecuteUsePotion(player, data),
            "discard_potion" => ExecuteDiscardPotion(player, data),
            "choose_map_node" => ExecuteCouchChooseMapNode(player, data),
            "choose_event_option" => ExecuteCouchChooseEventOption(player, data),
            "advance_dialogue" => ExecuteAdvanceDialogue(),
            "choose_rest_option" => ExecuteChooseRestOption(data),
            "shop_purchase" => ExecuteShopPurchase(player, data),
            "claim_reward" => ExecuteClaimReward(data),
            "select_card_reward" => ExecuteSelectCardReward(data),
            "skip_card_reward" => ExecuteSkipCardReward(),
            "proceed" => ExecuteCouchProceed(player),
            "select_card" => ExecuteSelectCard(data),
            "confirm_selection" => ExecuteConfirmSelection(),
            "cancel_selection" => ExecuteCancelSelection(),
            "select_bundle" => ExecuteSelectBundle(data),
            "confirm_bundle_selection" => ExecuteConfirmBundleSelection(),
            "cancel_bundle_selection" => ExecuteCancelBundleSelection(),
            "combat_select_card" => ExecuteCombatSelectCard(data),
            "combat_confirm_selection" => ExecuteCombatConfirmSelection(),
            "select_relic" => ExecuteSelectRelic(data),
            "skip_relic_selection" => ExecuteSkipRelicSelection(),
            "claim_treasure_relic" => ExecuteClaimTreasureRelic(data),
            "crystal_sphere_set_tool" => ExecuteCrystalSphereSetTool(data),
            "crystal_sphere_click_cell" => ExecuteCrystalSphereClickCell(data),
            "crystal_sphere_proceed" => ExecuteCrystalSphereProceed(),
            "end_turn" => RunManager.Instance.NetService.Type.IsMultiplayer()
                ? ExecuteMultiplayerEndTurn(player)
                : ExecuteSinglePlayerEndTurnFor(player),
            "undo_end_turn" => RunManager.Instance.NetService.Type.IsMultiplayer()
                ? ExecuteUndoEndTurn(player)
                : Error("Undo end turn is only available in multiplayer runs"),
            _ => Error($"Unknown couch action: {action}")
        };
    }

    private static bool IsOverlayStateType(string? stateType)
    {
        return stateType is "card_select"
            or "bundle_select"
            or "relic_select"
            or "card_reward"
            or "rewards"
            or "hand_select"
            or "crystal_sphere"
            or "overlay"
            or "game_over";
    }

    private static bool ShouldShowOverlayForCouchPlayer(string? stateType, Player player)
    {
        if (HasPendingCouchCardChoice(player))
            return false;

        if (stateType is not ("card_select" or "bundle_select" or "hand_select"))
            return true;

        var overlay = NOverlayStack.Instance?.Peek();
        return overlay switch
        {
            NChooseACardSelectionScreen chooseScreen => AnyCardHolderOwnedBy(chooseScreen, player),
            NCardGridSelectionScreen gridScreen => AnyCardHolderOwnedBy(gridScreen, player),
            NChooseABundleSelectionScreen bundleScreen => FindAll<NCardBundle>(bundleScreen)
                .SelectMany(bundle => bundle.Bundle)
                .Any(card => ReferenceEquals(card.Owner, player)),
            _ => true
        };
    }

    private static bool AnyCardHolderOwnedBy(Godot.Node root, Player player)
    {
        return FindAll<NCardHolder>(root)
            .Any(holder => holder.CardModel != null && ReferenceEquals(holder.CardModel.Owner, player));
    }

    private static Dictionary<string, object?> ExecuteSinglePlayerEndTurnFor(Player player)
    {
        if (!CombatManager.Instance.IsInProgress)
            return Error("Not in combat");
        if (!CombatManager.Instance.IsPlayPhase)
            return Error("Not in play phase - cannot end turn");
        if (!player.Creature.IsAlive)
            return Error("Player creature is dead - cannot end turn");

        var hand = NCombatRoom.Instance?.Ui?.Hand;
        if (hand != null && (hand.InCardPlay || hand.CurrentMode != NPlayerHand.Mode.Play))
            return Error("Cannot end turn while a card is being played or hand is in selection mode");

        PlayerCmd.EndTurn(player, canBackOut: false);
        return new Dictionary<string, object?> { ["status"] = "ok", ["message"] = "Ended turn" };
    }

    private static void AddCouchTurnState(Dictionary<string, object?> playerState, Player player)
    {
        if (!CombatManager.Instance.IsInProgress)
            return;

        var isReady = RunManager.Instance.NetService.Type.IsMultiplayer()
            && CombatManager.Instance.IsPlayerReadyToEndTurn(player);
        var canEnd = CombatManager.Instance.IsPlayPhase
            && !CombatManager.Instance.PlayerActionsDisabled
            && player.Creature.IsAlive
            && !isReady
            && player.Creature.CombatState != null
            && !HasPendingCouchCardChoice(player);

        playerState["is_ready_to_end_turn"] = isReady;
        playerState["can_end_turn"] = canEnd;
    }

    private static Dictionary<string, object?> ExecuteCouchChooseEventOption(Player player, Dictionary<string, JsonElement> data)
    {
        if (!data.TryGetValue("index", out var indexElem))
            return Error("Missing 'index' (event option index)");

        int index = indexElem.GetInt32();
        if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is not EventRoom eventRoom)
            return Error("Event room is not open");

        EnsureCouchEventReady(eventRoom);
        var eventSync = RunManager.Instance.EventSynchronizer;
        var eventForPlayer = eventSync.GetEventForPlayer(player);
        if (index < 0 || index >= eventForPlayer.CurrentOptions.Count)
            return Error($"Event option index {index} out of range ({eventForPlayer.CurrentOptions.Count} options)");

        var option = eventForPlayer.CurrentOptions[index];
        if (option.IsLocked)
            return Error($"Event option {index} is locked");

        if (eventSync.IsShared)
        {
            var pageField = eventSync.GetType().GetField("_pageIndex", BindingFlags.Instance | BindingFlags.NonPublic);
            uint pageIndex = pageField?.GetValue(eventSync) is uint page ? page : 0;
            var voteMethod = eventSync.GetType().GetMethod(
                "PlayerVotedForSharedOptionIndex",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (voteMethod == null)
                return Error("Event synchronizer vote method was not found");

            voteMethod.Invoke(eventSync, new object[] { player, (uint)index, pageIndex });
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Submitted event vote for {SafeGetText(() => player.Character.Title)}: {SafeGetText(() => option.Title)}"
            };
        }

        var chooseMethod = eventSync.GetType().GetMethod(
            "ChooseOptionForEvent",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (chooseMethod == null)
            return Error("Event synchronizer choose method was not found");

        chooseMethod.Invoke(eventSync, new object[] { player, index });
        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["message"] = $"Choosing event option for {SafeGetText(() => player.Character.Title)}: {SafeGetText(() => option.Title)}"
        };
    }

    private static Dictionary<string, object?> BuildCouchEventState(EventRoom eventRoom, Player player)
    {
        EnsureCouchEventReady(eventRoom);
        var eventModel = RunManager.Instance.EventSynchronizer.GetEventForPlayer(player);
        bool isAncient = eventModel is AncientEventModel;
        var options = new List<Dictionary<string, object?>>();

        for (int i = 0; i < eventModel.CurrentOptions.Count; i++)
        {
            var option = eventModel.CurrentOptions[i];
            var optionData = new Dictionary<string, object?>
            {
                ["index"] = i,
                ["title"] = SafeGetText(() => option.Title),
                ["description"] = SafeGetText(() => option.Description),
                ["is_locked"] = option.IsLocked,
                ["is_proceed"] = option.IsProceed,
                ["was_chosen"] = option.WasChosen
            };

            if (option.Relic != null)
            {
                optionData["relic_name"] = SafeGetText(() => option.Relic.Title);
                optionData["relic_description"] = SafeGetText(() => option.Relic.DynamicDescription);
            }

            optionData["keywords"] = BuildHoverTips(option.HoverTips);
            options.Add(optionData);
        }

        bool canProceed = options.Count == 0 && eventModel.IsFinished;
        bool inDialogue = options.Count == 0 && !eventModel.IsFinished;
        var uiRoom = NEventRoom.Instance;
        if (isAncient && uiRoom != null)
        {
            var ancientLayout = FindFirst<NAncientEventLayout>(uiRoom);
            if (ancientLayout != null)
            {
                var hitbox = ancientLayout.GetNodeOrNull<NClickableControl>("%DialogueHitbox");
                inDialogue = hitbox != null && hitbox.Visible && hitbox.IsEnabled;
            }
        }

        var state = new Dictionary<string, object?>
        {
            ["event_id"] = eventModel.Id.Entry,
            ["event_name"] = SafeGetText(() => eventModel.Title),
            ["is_ancient"] = isAncient,
            ["in_dialogue"] = inDialogue,
            ["can_proceed"] = canProceed,
            ["waiting_for_all_players"] = canProceed && !AreAllCouchEventsFinished(),
            ["body"] = SafeGetText(() => eventModel.Description),
            ["options"] = options
        };

        try
        {
            var eventSync = RunManager.Instance.EventSynchronizer;
            state["is_shared"] = eventSync.IsShared;
            if (eventSync.IsShared)
                state["vote_option"] = eventSync.GetPlayerVote(player);
        }
        catch { /* event synchronizer may not be fully initialized */ }

        return state;
    }

    private static Dictionary<string, object?> ExecuteCouchProceed(Player player)
    {
        if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is EventRoom eventRoom)
        {
            EnsureCouchEventReady(eventRoom);
            var eventSync = RunManager.Instance.EventSynchronizer;
            var eventForPlayer = eventSync.GetEventForPlayer(player);
            if (eventForPlayer.CurrentOptions.Count == 0 && eventForPlayer.IsFinished)
            {
                if (!AreAllCouchEventsFinished())
                {
                    return new Dictionary<string, object?>
                    {
                        ["status"] = "ok",
                        ["message"] = "Waiting for the other local players to finish the event"
                    };
                }

                TaskHelper.RunSafely(ReturnCouchEventToMap());
                return new Dictionary<string, object?>
                {
                    ["status"] = "ok",
                    ["message"] = "Returning to map"
                };
            }
        }

        return ExecuteProceed();
    }

    private static bool AreAllCouchEventsFinished()
    {
        var runState = RunManager.Instance.DebugOnlyGetState();
        if (runState == null)
            return false;

        var eventSync = RunManager.Instance.EventSynchronizer;
        foreach (var runPlayer in runState.Players)
        {
            var eventForPlayer = eventSync.GetEventForPlayer(runPlayer);
            if (!eventForPlayer.IsFinished)
                return false;
        }

        return true;
    }

    private static async Task ReturnCouchEventToMap()
    {
        var proceedButton = NEventRoom.Instance == null ? null : FindFirst<NProceedButton>(NEventRoom.Instance);
        if (proceedButton is { IsEnabled: true })
            proceedButton.ForceClick();

        if (!IsMapScreenOpenOrVisible())
        {
            await RunManager.Instance.EnterRoom(new MapRoom());
            NMapScreen.Instance?.Open();
        }

        NotifyMapLocationChanged();
    }

    private static void EnsureCouchEventReady(EventRoom eventRoom)
    {
        var runState = RunManager.Instance.DebugOnlyGetState();
        if (runState == null)
            return;

        var eventSync = RunManager.Instance.EventSynchronizer;
        if (eventSync.Events.Count >= runState.Players.Count)
            return;

        eventSync.BeginEvent(eventRoom.CanonicalEvent);
    }

    private static Dictionary<string, object?> ExecuteCouchChooseMapNode(Player player, Dictionary<string, JsonElement> data)
    {
        var runState = RunManager.Instance.DebugOnlyGetState();
        if (runState == null)
            return Error("Run state unavailable");

        var mapScreen = NMapScreen.Instance;
        if (mapScreen == null || (!mapScreen.IsOpen && !IsNodeVisible(mapScreen)))
            return Error("Map screen is not open");

        if (!data.TryGetValue("index", out var indexElem))
            return Error("Missing 'index' (map node index from next_options)");

        int index = indexElem.GetInt32();
        var travelable = FindAll<NMapPoint>(mapScreen)
            .Where(mp => mp.State == MapPointState.Travelable && mp.Point != null)
            .OrderBy(mp => mp.Point!.coord.col)
            .ToList();

        if (travelable.Count == 0)
            return Error("No travelable map nodes available");
        if (index < 0 || index >= travelable.Count)
            return Error($"Map node index {index} out of range ({travelable.Count} options available)");

        var target = travelable[index].Point!;
        var source = new MapLocation(runState.CurrentMapCoord, runState.CurrentActIndex);
        var vote = new MapVote
        {
            coord = target.coord,
            mapGenerationCount = RunManager.Instance.MapSelectionSynchronizer.MapGenerationCount
        };

        if (IsFinalCouchMapVote(runState, player))
        {
            TaskHelper.RunSafely(EnterCouchMapCoordDirect(target.coord));
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Final couch map vote received; entering {target.PointType} at ({target.coord.col},{target.coord.row})"
            };
        }

        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(
            new VoteForMapCoordAction(player, source, vote));

        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["message"] = $"Submitted map vote for {SafeGetText(() => player.Character.Title)}: {target.PointType} at ({target.coord.col},{target.coord.row})"
        };
    }

    private static bool IsFinalCouchMapVote(RunState runState, Player votingPlayer)
    {
        if (runState.Players.Count <= 1)
            return true;

        var mapSync = RunManager.Instance.MapSelectionSynchronizer;
        foreach (var player in runState.Players)
        {
            if (ReferenceEquals(player, votingPlayer))
                continue;

            if (mapSync.GetVote(player) == null)
                return false;
        }

        return true;
    }

    private static async Task EnterCouchMapCoordDirect(MapCoord coord)
    {
        var runManager = RunManager.Instance;
        var runState = runManager.DebugOnlyGetState();
        if (runState == null)
            return;

        if (!runState.AddVisitedMapCoord(coord))
            return;

        if (runState.Map == null)
            return;

        var point = runState.Map.GetPoint(coord);
        if (point == null)
            return;

        runState.ActFloor = coord.row + 1;

        var roomType = CouchRoomTypeFor(point.PointType);
        var room = CreateCouchRoom(roomType, point.PointType);
        runState.AppendToMapPointHistory(point.PointType, room.RoomType, room.ModelId);

        NMapScreen.Instance?.Close(animateOut: false);
        if (room is CombatRoom && runManager.CombatReplayWriter.IsEnabled)
            runManager.CombatReplayWriter.RecordInitialState(runManager.ToSave(null));

        await EnterRoomInternalDirect(room);
        if (room is CombatRoom)
            runManager.ActionExecutor.Unpause();
        NotifyMapLocationChanged();
    }

    private static RoomType CouchRoomTypeFor(MapPointType pointType)
    {
        return pointType switch
        {
            MapPointType.Unknown => RoomType.Event,
            MapPointType.Shop => RoomType.Shop,
            MapPointType.Treasure => RoomType.Treasure,
            MapPointType.RestSite => RoomType.RestSite,
            MapPointType.Monster => RoomType.Monster,
            MapPointType.Elite => RoomType.Elite,
            MapPointType.Boss => RoomType.Boss,
            MapPointType.Ancient => RoomType.Event,
            _ => RoomType.Event
        };
    }

    private static AbstractRoom CreateCouchRoom(RoomType roomType, MapPointType pointType)
    {
        var method = typeof(RunManager).GetMethod(
            "CreateRoom",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (method == null)
            throw new InvalidOperationException("RunManager.CreateRoom was not found");

        return (AbstractRoom)method.Invoke(
            RunManager.Instance,
            new object?[] { roomType, pointType, null })!;
    }

    private static async Task EnterRoomInternalDirect(AbstractRoom room)
    {
        var method = typeof(RunManager).GetMethod(
            "EnterRoomInternal",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (method == null)
            throw new InvalidOperationException("RunManager.EnterRoomInternal was not found");

        var task = (Task)method.Invoke(
            RunManager.Instance,
            new object?[] { room, false })!;
        await task;
    }

    private static void NotifyMapLocationChanged()
    {
        var method = typeof(RunManager).GetMethod(
            "AfterMapLocationChanged",
            BindingFlags.Instance | BindingFlags.NonPublic);
        method?.Invoke(RunManager.Instance, Array.Empty<object>());
    }

    private static Player? GetPlayerBySlot(RunState runState, int slot)
    {
        if (slot < 0 || slot >= runState.Players.Count)
            return null;

        return runState.Players[slot];
    }

    private static int ParseSlot(string? raw)
    {
        return int.TryParse(raw, out var slot) && slot >= 0 ? slot : 0;
    }

    private static Dictionary<string, object?> CloneForSharedScreen(Dictionary<string, object?> state)
    {
        var shared = new Dictionary<string, object?>(state);
        shared.Remove("player");
        shared.Remove("card_select");
        shared.Remove("hand_select");
        return shared;
    }

    private static List<Dictionary<string, object?>> BuildCouchPlayersState(RunState runState)
    {
        bool inCombat = CombatManager.Instance.IsInProgress;
        var players = new List<Dictionary<string, object?>>();

        for (int i = 0; i < runState.Players.Count; i++)
        {
            var player = runState.Players[i];
            var entry = new Dictionary<string, object?>
            {
                ["slot"] = i,
                ["id"] = player.NetId.ToString(),
                ["character"] = SafeGetText(() => player.Character.Title),
                ["hp"] = player.Creature.CurrentHp,
                ["max_hp"] = player.Creature.MaxHp,
                ["gold"] = player.Gold,
                ["is_alive"] = player.Creature.IsAlive,
                ["is_local_context"] = LocalContext.IsMe(player)
            };

            if (inCombat)
            {
                entry["block"] = player.Creature.Block;
                if (RunManager.Instance.NetService.Type.IsMultiplayer())
                    entry["is_ready_to_end_turn"] = CombatManager.Instance.IsPlayerReadyToEndTurn(player);
            }

            players.Add(entry);
        }

        return players;
    }
}
