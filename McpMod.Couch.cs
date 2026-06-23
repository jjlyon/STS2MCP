using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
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
            EnsureCouchLifecycleReady();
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
                result.Remove("event");
            }
            else if (TryBuildPendingCouchRewardState(player, result, out var pendingRewardState))
            {
                result["state_type"] = "rewards";
                result["rewards"] = pendingRewardState;
                result.Remove("event");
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

            if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is RestSiteRoom
                && result.TryGetValue("state_type", out var restStateTypeObj)
                && restStateTypeObj as string == "rest_site")
            {
                result["rest_site"] = BuildCouchRestSiteState(player);
            }
            else if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is TreasureRoom
                     && result.TryGetValue("state_type", out var treasureStateTypeObj)
                     && treasureStateTypeObj as string == "treasure"
                     && result.TryGetValue("treasure", out var treasureObj)
                     && treasureObj is Dictionary<string, object?> treasureState)
            {
                AddCouchTreasureSlotState(treasureState, player);
            }
            else if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is MerchantRoom merchantRoom
                     && result.TryGetValue("state_type", out var shopStateTypeObj)
                     && shopStateTypeObj as string == "shop")
            {
                if (HasCouchShopClosed(player))
                {
                    result["state_type"] = "shop_waiting";
                    result["message"] = "Waiting for the other local players to leave the shop.";
                    result.Remove("shop");
                }
                else
                {
                    var inventory = slot == 0
                        ? GetMerchantInventory(merchantRoom)
                        : GetCouchMerchantInventory(player);
                    result["shop"] = BuildShopStateFromInventory(
                        inventory,
                        NMerchantRoom.Instance?.ProceedButton?.IsEnabled ?? false);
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

    private static Dictionary<string, object?> BuildCouchRestSiteState(Player player)
    {
        var state = new Dictionary<string, object?>();
        var options = new List<Dictionary<string, object?>>();
        var restSync = RunManager.Instance.RestSiteSynchronizer;
        var playerOptions = restSync.GetOptionsForPlayer(player);

        for (int index = 0; index < playerOptions.Count; index++)
        {
            var option = playerOptions[index];
            options.Add(new Dictionary<string, object?>
            {
                ["index"] = index,
                ["id"] = option.OptionId,
                ["name"] = SafeGetText(() => option.Title),
                ["description"] = SafeGetText(() => option.Description),
                ["is_enabled"] = option.IsEnabled
            });
        }

        state["options"] = options;
        state["chosen_option"] = restSync.GetChosenOptionIndex(player.NetId);
        state["hovered_option"] = restSync.GetHoveredOptionIndex(player.NetId);
        state["can_proceed"] = NRestSiteRoom.Instance?.ProceedButton?.IsEnabled ?? false;
        return state;
    }

    private static void AddCouchTreasureSlotState(Dictionary<string, object?> state, Player player)
    {
        try
        {
            var vote = RunManager.Instance.TreasureRoomRelicSynchronizer.GetPlayerVote(player);
            state["slot_vote_received"] = vote.voteReceived;
            state["slot_vote_relic_index"] = vote.index;
        }
        catch
        {
            state["slot_vote_received"] = false;
            state["slot_vote_relic_index"] = null;
        }
    }

    private static Dictionary<string, object?> ExecuteCouchAction(
        int slot,
        string action,
        Dictionary<string, JsonElement> data)
        => ExecuteCouchActionThroughAdapters(slot, action, data);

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
        if (!RequireCombatPlayPhase(out var phaseError))
            return phaseError;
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
        var canEnd = player.Creature.IsAlive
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
        if (!RequireRoom<EventRoom>(out var eventRoom, out var roomError))
            return roomError;

        EnsureCouchEventReady(eventRoom);
        var eventSync = RunManager.Instance.EventSynchronizer;
        var eventForPlayer = eventSync.GetEventForPlayer(player);
        if (index < 0 || index >= eventForPlayer.CurrentOptions.Count)
            return Error($"Event option index {index} out of range ({eventForPlayer.CurrentOptions.Count} options)");

        var option = eventForPlayer.CurrentOptions[index];
        if (option.IsLocked)
            return Error($"Event option {index} is locked");
        if (option.WasChosen && !option.IsProceed)
            return Error("Event option already chosen; use proceed");
        if (!option.IsProceed && HasCouchNonProceedEventChoice(player, eventForPlayer))
            return Error("This event reward has already been chosen for this slot; use proceed");

        if (eventSync.IsShared)
        {
            if (!TryInvokeCouchSharedEventVote(player, index, out var error))
                return Error(error);

            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Submitted event vote for {SafeGetText(() => player.Character.Title)}: {SafeGetText(() => option.Title)}"
            };
        }

        if (!option.IsProceed)
            MarkCouchNonProceedEventChoice(player, eventForPlayer);

        try
        {
            if (!TryInvokeCouchChooseEventOption(player, index, out var error))
                return Error(error);
        }
        catch
        {
            if (!option.IsProceed)
                _couchEventNonProceedChoices.TryRemove(CouchEventChoiceKey(player, eventForPlayer), out _);
            throw;
        }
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
        bool hasChosenNonProceedOption = HasCouchNonProceedEventChoice(player, eventModel);

        for (int i = 0; i < eventModel.CurrentOptions.Count; i++)
        {
            var option = eventModel.CurrentOptions[i];
            hasChosenNonProceedOption |= option.WasChosen && !option.IsProceed;
            var optionData = new Dictionary<string, object?>
            {
                ["index"] = i,
                ["title"] = SafeGetEventText(eventModel, option.Title),
                ["description"] = SafeGetEventText(eventModel, option.Description),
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

        if (isAncient && hasChosenNonProceedOption && !eventModel.IsFinished)
        {
            options.Clear();
            options.Add(BuildSyntheticProceedEventOption());
        }

        bool canProceed = (options.Count == 0 && eventModel.IsFinished)
            || (isAncient && hasChosenNonProceedOption);
        bool inDialogue = options.Count == 0 && !eventModel.IsFinished && !canProceed;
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
            ["body"] = SafeGetEventText(eventModel, eventModel.Description),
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

    private static Dictionary<string, object?> BuildSyntheticProceedEventOption()
    {
        return new Dictionary<string, object?>
        {
            ["index"] = 0,
            ["title"] = "Proceed",
            ["description"] = "",
            ["is_locked"] = false,
            ["is_proceed"] = true,
            ["was_chosen"] = false,
            ["keywords"] = Array.Empty<Dictionary<string, object?>>()
        };
    }

    private static Dictionary<string, object?> ExecuteCouchProceed(Player player)
    {
        if (NOverlayStack.Instance?.Peek() is NRewardsScreen
            && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is { RoomType: RoomType.Boss })
        {
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new VoteToMoveToNextActAction(player));
            RunManager.Instance.ActionExecutor.Unpause();
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Marked {SafeGetText(() => player.Character.Title)} ready for the next act"
            };
        }

        if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is EventRoom eventRoom)
        {
            EnsureCouchEventReady(eventRoom);
            var eventSync = RunManager.Instance.EventSynchronizer;
            var eventForPlayer = eventSync.GetEventForPlayer(player);
            if (IsCouchEventCompleteForProceed(eventForPlayer))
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

        if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is MerchantRoom)
        {
            MarkCouchShopClosed(player);
            if (!AreAllCouchShopsClosed())
            {
                return new Dictionary<string, object?>
                {
                    ["status"] = "ok",
                    ["message"] = "Waiting for the other local players to leave the shop"
                };
            }
        }

        return ExecuteProceed();
    }

    private static bool AreAllCouchShopsClosed()
    {
        var runState = RunManager.Instance.DebugOnlyGetState();
        if (runState == null)
            return false;

        foreach (var runPlayer in runState.Players)
        {
            if (!HasCouchShopClosed(runPlayer))
                return false;
        }

        return true;
    }

    private static bool IsCouchEventCompleteForProceed(EventModel eventModel)
    {
        if (eventModel.CurrentOptions.Count == 0 && eventModel.IsFinished)
            return true;

        return eventModel is AncientEventModel
            && ((eventModel.Owner != null && HasCouchNonProceedEventChoice(eventModel.Owner, eventModel))
                || eventModel.CurrentOptions.Any(option => option.WasChosen && !option.IsProceed));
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
            if (!IsCouchEventCompleteForProceed(eventForPlayer))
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

        CouchNotifyMapLocationChanged();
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

    private static Dictionary<string, object?> ExecuteCouchShopPurchase(
        Player player,
        Dictionary<string, JsonElement> data)
    {
        if (player.RunState.CurrentRoom is not MerchantRoom)
        {
            using (UseCouchLocalContext(player))
                return ExecuteShopPurchase(player, data);
        }

        if (ReferenceEquals(player, player.RunState.Players[0]))
            return ExecuteShopPurchase(player, data);

        if (!data.TryGetValue("index", out var indexElem))
            return Error("Missing 'index' (shop item index)");

        int index = indexElem.GetInt32();
        var inventory = GetCouchMerchantInventory(player);
        var allEntries = inventory.AllEntries.ToList();
        if (index < 0 || index >= allEntries.Count)
            return Error($"Shop item index {index} out of range ({allEntries.Count} items)");

        var entry = allEntries[index];
        if (!entry.IsStocked)
            return Error("Item is sold out");
        if (!entry.EnoughGold)
            return Error($"Not enough gold (need {entry.Cost}, have {player.Gold})");

        TaskHelper.RunSafely(PurchaseCouchShopEntry(player, inventory, entry));
        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["message"] = $"Purchasing item for {entry.Cost} gold"
        };
    }

    private static async Task PurchaseCouchShopEntry(
        Player player,
        MerchantInventory inventory,
        MerchantEntry entry)
    {
        using (UseCouchLocalContext(player))
        {
            await entry.OnTryPurchaseWrapper(inventory);
        }
    }

    private static Dictionary<string, object?> ExecuteCouchChooseRestOption(
        Player player,
        Dictionary<string, JsonElement> data)
    {
        if (!data.TryGetValue("index", out var indexElem))
            return Error("Missing 'index' (rest site option index)");

        int index = indexElem.GetInt32();
        if (!RequireRoom<RestSiteRoom>(out _, out var roomError))
            return roomError;

        var restSync = RunManager.Instance.RestSiteSynchronizer;
        var options = restSync.GetOptionsForPlayer(player);
        if (options.Count == 0)
            return Error("No rest site options available");
        if (index < 0 || index >= options.Count)
            return Error($"Rest option index {index} out of range ({options.Count} options)");

        var option = options[index];
        if (!option.IsEnabled)
            return Error($"Rest option {index} ({option.OptionId}) is disabled");

        TaskHelper.RunSafely(ChooseCouchRestOption(player, index));
        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["message"] = $"Selecting rest site option for {SafeGetText(() => player.Character.Title)}: {SafeGetText(() => option.Title) ?? option.OptionId}"
        };
    }

    private static async Task ChooseCouchRestOption(Player player, int index)
    {
        await CouchChooseRestOptionViaSynchronizer(player, index);
    }

    private static Dictionary<string, object?> ExecuteCouchClaimTreasureRelic(
        Player player,
        Dictionary<string, JsonElement> data)
    {
        if (!RequireRoom<TreasureRoom>(out _, out var roomError))
            return roomError;

        if (!data.TryGetValue("index", out var indexElem))
            return Error("Missing 'index' (relic index)");

        int index = indexElem.GetInt32();
        var treasureSync = RunManager.Instance.TreasureRoomRelicSynchronizer;
        var relics = treasureSync.CurrentRelics;
        if (relics == null)
            return Error("Treasure relic voting is not active; chest may not be opened yet");
        if (index < 0 || index >= relics.Count)
            return Error($"Relic index {index} out of range ({relics.Count} relics available)");

        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PickRelicAction(player, index));
        RunManager.Instance.ActionExecutor.Unpause();

        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["message"] = $"Submitted treasure relic vote for {SafeGetText(() => player.Character.Title)}: {SafeGetText(() => relics[index].Title)}"
        };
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

        bool completesMapVote = CompletesCouchMapVote(runState, player);

        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(
            new VoteForMapCoordAction(player, source, vote));
        RunManager.Instance.ActionExecutor.Unpause();

        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["message"] = completesMapVote
                ? $"Final couch map vote received; travel queued to {target.PointType} at ({target.coord.col},{target.coord.row})"
                : $"Submitted map vote for {SafeGetText(() => player.Character.Title)}: {target.PointType} at ({target.coord.col},{target.coord.row})"
        };
    }

    private static bool CompletesCouchMapVote(RunState runState, Player votingPlayer)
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
