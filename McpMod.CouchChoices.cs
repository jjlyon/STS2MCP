using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

public static partial class McpMod
{
    private enum PendingCouchChoiceKind
    {
        Cards,
        Bundles,
        Relics,
        Players
    }

    private sealed class PendingCouchCardChoice
    {
        public required Player Player { get; init; }
        public required uint ChoiceId { get; init; }
        public required PendingCouchChoiceKind Kind { get; init; }
        public IReadOnlyList<CardModel> Cards { get; init; } = Array.Empty<CardModel>();
        public IReadOnlyList<IReadOnlyList<CardModel>> Bundles { get; init; } = Array.Empty<IReadOnlyList<CardModel>>();
        public IReadOnlyList<RelicModel> Relics { get; init; } = Array.Empty<RelicModel>();
        public IReadOnlyList<Player> Players { get; init; } = Array.Empty<Player>();
        public required bool CanSkip { get; init; }
        public required int MinSelect { get; init; }
        public required int MaxSelect { get; init; }
        public required bool SelectImmediately { get; init; }
        public bool IsDiscard { get; init; }
        public required string Prompt { get; init; }
        public required string ScreenType { get; init; }
        public HashSet<int> SelectedIndices { get; } = new();
        public int? SelectedBundleIndex { get; set; }
        public required TaskCompletionSource<IReadOnlyList<int>> Completion { get; init; }
    }

    private static readonly ConcurrentDictionary<ulong, PendingCouchCardChoice> _pendingCouchCardChoices = new();

    private static TaskCompletionSource<IReadOnlyList<int>> CreatePendingChoiceCompletion()
    {
        return new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static void CompletePendingChoice(PendingCouchCardChoice pending, IReadOnlyList<int> indices)
    {
        _pendingCouchCardChoices.TryRemove(pending.Player.NetId, out _);
        pending.Completion.TrySetResult(indices);
    }

    private static void DiscardCouchSelectedCards(PendingCouchCardChoice pending, IReadOnlyList<int> indices)
    {
        foreach (int index in indices)
        {
            if (index < 0 || index >= pending.Cards.Count)
                continue;

            var card = pending.Cards[index];
            var discardPile = PileType.Discard.GetPile(card.Owner);
            card.RemoveFromCurrentPile();
            discardPile.AddInternal(card);
            discardPile.InvokeContentsChanged();
        }
    }

    private static bool HasPendingCouchCardChoice(Player player)
    {
        return _pendingCouchCardChoices.ContainsKey(player.NetId);
    }

    private static bool TryBuildPendingCouchCardChoiceState(Player player, out Dictionary<string, object?> state)
    {
        state = new Dictionary<string, object?>();
        if (!_pendingCouchCardChoices.TryGetValue(player.NetId, out var pending))
            return false;

        var cards = new List<Dictionary<string, object?>>();
        for (int i = 0; i < pending.Cards.Count; i++)
        {
            var cardInfo = BuildCardInfo(pending.Cards[i]);
            cardInfo["index"] = i;
            cardInfo["selected"] = pending.SelectedIndices.Contains(i);
            cards.Add(cardInfo);
        }

        state = new Dictionary<string, object?>
        {
            ["screen_type"] = pending.ScreenType,
            ["prompt"] = pending.Prompt,
            ["cards"] = cards,
            ["can_skip"] = pending.CanSkip,
            ["preview_showing"] = false,
            ["can_confirm"] = !pending.SelectImmediately && pending.SelectedIndices.Count >= pending.MinSelect,
            ["can_cancel"] = pending.CanSkip,
            ["min_select"] = pending.MinSelect,
            ["max_select"] = pending.MaxSelect,
            ["selected_indices"] = pending.SelectedIndices.OrderBy(i => i).ToArray(),
            ["choice_id"] = pending.ChoiceId,
            ["remote_choice"] = true
        };

        if (pending.Kind == PendingCouchChoiceKind.Bundles)
        {
            var bundles = new List<Dictionary<string, object?>>();
            for (int bundleIndex = 0; bundleIndex < pending.Bundles.Count; bundleIndex++)
            {
                var bundleCards = new List<Dictionary<string, object?>>();
                for (int cardIndex = 0; cardIndex < pending.Bundles[bundleIndex].Count; cardIndex++)
                {
                    var cardInfo = BuildCardInfo(pending.Bundles[bundleIndex][cardIndex]);
                    cardInfo["index"] = cardIndex;
                    bundleCards.Add(cardInfo);
                }

                bundles.Add(new Dictionary<string, object?>
                {
                    ["index"] = bundleIndex,
                    ["selected"] = pending.SelectedBundleIndex == bundleIndex,
                    ["card_count"] = bundleCards.Count,
                    ["cards"] = bundleCards
                });
            }

            state["screen_type"] = "bundle";
            state["bundles"] = bundles;
            state["cards"] = Array.Empty<Dictionary<string, object?>>();
            state["can_confirm"] = pending.SelectedBundleIndex.HasValue;
        }
        else if (pending.Kind == PendingCouchChoiceKind.Relics)
        {
            var relics = new List<Dictionary<string, object?>>();
            for (int i = 0; i < pending.Relics.Count; i++)
            {
                var relic = pending.Relics[i];
                relics.Add(new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["id"] = relic.Id.Entry,
                    ["name"] = SafeGetText(() => relic.Title),
                    ["description"] = SafeGetText(() => relic.DynamicDescription),
                    ["rarity"] = relic.Rarity.ToString(),
                    ["keywords"] = BuildHoverTips(relic.HoverTipsExcludingRelic)
                });
            }

            state["screen_type"] = "relic";
            state["relics"] = relics;
            state["cards"] = Array.Empty<Dictionary<string, object?>>();
            state["can_confirm"] = false;
        }
        else if (pending.Kind == PendingCouchChoiceKind.Players)
        {
            var players = new List<Dictionary<string, object?>>();
            for (int i = 0; i < pending.Players.Count; i++)
            {
                var target = pending.Players[i];
                players.Add(new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["id"] = target.NetId.ToString(),
                    ["character"] = SafeGetText(() => target.Character.Title),
                    ["hp"] = target.Creature.CurrentHp,
                    ["max_hp"] = target.Creature.MaxHp,
                    ["is_alive"] = target.Creature.IsAlive
                });
            }

            state["screen_type"] = "player";
            state["players"] = players;
            state["cards"] = Array.Empty<Dictionary<string, object?>>();
            state["can_confirm"] = false;
        }
        return true;
    }

    private static Dictionary<string, object?>? TryExecutePendingCouchCardChoice(
        Player player,
        string action,
        Dictionary<string, JsonElement> data)
    {
        if (!_pendingCouchCardChoices.TryGetValue(player.NetId, out var pending))
            return null;

        if (action is "select_card" or "combat_select_card")
        {
            if (pending.Kind != PendingCouchChoiceKind.Cards)
                return null;

            if (!TryReadSelectionIndex(data, out int index))
                return Error("Missing 'index' (card index)");

            if (index < 0 || index >= pending.Cards.Count)
                return Error($"Card index {index} out of range ({pending.Cards.Count} cards available)");

            if (pending.SelectImmediately)
            {
                var message = $"Choosing card: {SafeGetText(() => pending.Cards[index].Title)}";
                if (pending.IsDiscard)
                {
                    DiscardCouchSelectedCards(pending, new[] { index });
                    CompletePendingChoice(pending, Array.Empty<int>());
                    message = $"Discarding card: {SafeGetText(() => pending.Cards[index].Title)}";
                }
                else
                {
                    CompletePendingChoice(pending, new[] { index });
                }
                return new Dictionary<string, object?>
                {
                    ["status"] = "ok",
                    ["message"] = message
                };
            }

            if (pending.SelectedIndices.Contains(index))
            {
                pending.SelectedIndices.Remove(index);
            }
            else
            {
                if (pending.SelectedIndices.Count >= pending.MaxSelect)
                    return Error($"Select at most {pending.MaxSelect} card(s)");
                pending.SelectedIndices.Add(index);
            }

            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Selected {pending.SelectedIndices.Count}/{pending.MaxSelect} card(s)"
            };
        }

        if (action == "select_bundle")
        {
            if (pending.Kind != PendingCouchChoiceKind.Bundles)
                return null;

            if (!data.TryGetValue("index", out var indexElem))
                return Error("Missing 'index' (bundle index)");

            int index = indexElem.GetInt32();
            if (index < 0 || index >= pending.Bundles.Count)
                return Error($"Bundle index {index} out of range ({pending.Bundles.Count} bundles available)");

            pending.SelectedBundleIndex = index;
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Selected bundle {index}"
            };
        }

        if (action == "confirm_bundle_selection")
        {
            if (pending.Kind != PendingCouchChoiceKind.Bundles)
                return null;
            if (!pending.SelectedBundleIndex.HasValue)
                return Error("Select a bundle first");

            CompletePendingChoice(pending, new[] { pending.SelectedBundleIndex.Value });
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Confirmed bundle {pending.SelectedBundleIndex.Value}"
            };
        }

        if (action == "cancel_bundle_selection")
        {
            if (pending.Kind != PendingCouchChoiceKind.Bundles)
                return null;
            if (!pending.CanSkip)
                return Error("This bundle choice cannot be cancelled");

            CompletePendingChoice(pending, Array.Empty<int>());
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = "Cancelled bundle choice"
            };
        }

        if (action == "select_relic")
        {
            if (pending.Kind != PendingCouchChoiceKind.Relics)
                return null;

            if (!data.TryGetValue("index", out var indexElem))
                return Error("Missing 'index' (relic index)");

            int index = indexElem.GetInt32();
            if (index < 0 || index >= pending.Relics.Count)
                return Error($"Relic index {index} out of range ({pending.Relics.Count} relics available)");

            CompletePendingChoice(pending, new[] { index });
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Choosing relic: {SafeGetText(() => pending.Relics[index].Title)}"
            };
        }

        if (action == "skip_relic_selection")
        {
            if (pending.Kind != PendingCouchChoiceKind.Relics)
                return null;
            if (!pending.CanSkip)
                return Error("This relic choice cannot be skipped");

            CompletePendingChoice(pending, Array.Empty<int>());
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = "Skipping relic choice"
            };
        }

        if (action == "select_player")
        {
            if (pending.Kind != PendingCouchChoiceKind.Players)
                return null;

            if (!data.TryGetValue("index", out var indexElem))
                return Error("Missing 'index' (player index)");

            int index = indexElem.GetInt32();
            if (index < 0 || index >= pending.Players.Count)
                return Error($"Player index {index} out of range ({pending.Players.Count} players available)");

            CompletePendingChoice(pending, new[] { index });
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Choosing player: {SafeGetText(() => pending.Players[index].Character.Title)}"
            };
        }

        if (action == "cancel_selection")
        {
            if (!pending.CanSkip)
                return Error("This card choice cannot be skipped");

            CompletePendingChoice(pending, Array.Empty<int>());
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = "Skipping card choice"
            };
        }

        if (action is "confirm_selection" or "combat_confirm_selection")
        {
            if (pending.SelectImmediately)
                return Error("Choose-a-card prompts select immediately; use select_card(index)");
            if (pending.SelectedIndices.Count < pending.MinSelect)
                return Error($"Select at least {pending.MinSelect} card(s)");

            CompletePendingChoice(pending, pending.SelectedIndices.OrderBy(i => i).ToArray());
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Confirmed {pending.SelectedIndices.Count} card(s)"
            };
        }

        return null;
    }

    private static bool TryReadSelectionIndex(Dictionary<string, JsonElement> data, out int index)
    {
        if (data.TryGetValue("index", out var indexElem))
        {
            index = indexElem.GetInt32();
            return true;
        }

        if (data.TryGetValue("card_index", out var cardIndexElem))
        {
            index = cardIndexElem.GetInt32();
            return true;
        }

        index = -1;
        return false;
    }

    private static bool IsDiscardPrompt(CardSelectorPrefs prefs)
    {
        var prompt = SafeGetText(() => prefs.Prompt);
        return prompt?.IndexOf("Discard", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool ShouldHandleAsCouchRemoteChoice(Player player)
    {
        if (RunManager.Instance?.IsInProgress != true)
            return false;
        if (!RunManager.Instance.NetService.Type.IsMultiplayer())
            return false;
        if (LocalContext.IsMe(player))
            return false;

        var runState = RunManager.Instance.DebugOnlyGetState();
        if (runState == null || !runState.Players.Contains(player))
            return false;

        // Couch bootstrap uses deterministic local pseudo-player IDs 1..4.
        // Avoid intercepting real online multiplayer choices.
        return runState.Players.Count is >= 2 and <= 4
            && runState.Players.All(p => p.NetId >= 1 && p.NetId <= 4);
    }

    private static bool IsCouchPseudoMultiplayerRun()
    {
        if (RunManager.Instance?.IsInProgress != true)
            return false;
        if (!RunManager.Instance.NetService.Type.IsMultiplayer())
            return false;

        var runState = RunManager.Instance.DebugOnlyGetState();
        return runState?.Players.Count is >= 2 and <= 4
            && runState.Players.All(p => p.NetId >= 1 && p.NetId <= 4);
    }

    private static async Task<CardModel?> RunCouchChooseACardPrompt(
        PlayerChoiceContext context,
        IReadOnlyList<CardModel> cards,
        Player player,
        bool canSkip)
    {
        if (cards.Count == 0)
            return null;

        uint choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        await context.SignalPlayerChoiceBegun(PlayerChoiceOptions.None);

        var pending = new PendingCouchCardChoice
        {
            Player = player,
            ChoiceId = choiceId,
            Kind = PendingCouchChoiceKind.Cards,
            Cards = cards.ToList(),
            CanSkip = canSkip,
            MinSelect = 1,
            MaxSelect = 1,
            SelectImmediately = true,
            Prompt = "Choose a card.",
            ScreenType = "choose",
            Completion = CreatePendingChoiceCompletion()
        };

        _pendingCouchCardChoices[player.NetId] = pending;

        try
        {
            var indices = await pending.Completion.Task;
            int index = indices.FirstOrDefault(-1);
            await context.SignalPlayerChoiceEnded();

            if (index < 0 || index >= pending.Cards.Count)
                return null;

            return pending.Cards[index];
        }
        finally
        {
            _pendingCouchCardChoices.TryRemove(player.NetId, out _);
        }
    }

    private static async Task<IEnumerable<CardModel>> RunCouchSimpleGridPrompt(
        PlayerChoiceContext context,
        IReadOnlyList<CardModel> cards,
        Player player,
        CardSelectorPrefs prefs)
    {
        if (cards.Count == 0 || prefs.MaxSelect <= 0)
            return Array.Empty<CardModel>();

        uint choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        await context.SignalPlayerChoiceBegun(PlayerChoiceOptions.None);

        var pending = new PendingCouchCardChoice
        {
            Player = player,
            ChoiceId = choiceId,
            Kind = PendingCouchChoiceKind.Cards,
            Cards = cards.ToList(),
            CanSkip = prefs.Cancelable || prefs.MinSelect <= 0,
            MinSelect = Math.Max(0, prefs.MinSelect),
            MaxSelect = Math.Max(1, prefs.MaxSelect),
            SelectImmediately = false,
            Prompt = SafeGetText(() => prefs.Prompt) ?? "Select card(s).",
            ScreenType = "grid",
            Completion = CreatePendingChoiceCompletion()
        };

        _pendingCouchCardChoices[player.NetId] = pending;

        try
        {
            var indices = await pending.Completion.Task;
            var indexList = indices.ToList();
            await context.SignalPlayerChoiceEnded();
            return indexList
                .Where(index => index >= 0 && index < pending.Cards.Count)
                .Select(index => pending.Cards[index])
                .ToArray();
        }
        finally
        {
            _pendingCouchCardChoices.TryRemove(player.NetId, out _);
        }
    }

    private static async Task<IEnumerable<CardModel>> RunCouchSimpleGridForRewardsPrompt(
        PlayerChoiceContext context,
        List<CardCreationResult> cards,
        Player player,
        CardSelectorPrefs prefs)
    {
        var selected = await RunCouchSimpleGridPrompt(context, cards.Select(c => c.Card).ToList(), player, prefs);
        return selected.ToArray();
    }

    private static async Task<IEnumerable<CardModel>> RunCouchDeckCardPrompt(
        IReadOnlyList<CardModel> cards,
        Player player,
        CardSelectorPrefs prefs)
    {
        if (cards.Count == 0)
            return Array.Empty<CardModel>();

        uint choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        var pending = new PendingCouchCardChoice
        {
            Player = player,
            ChoiceId = choiceId,
            Kind = PendingCouchChoiceKind.Cards,
            Cards = cards.ToList(),
            CanSkip = prefs.Cancelable || prefs.MinSelect <= 0,
            MinSelect = Math.Max(0, prefs.MinSelect),
            MaxSelect = Math.Max(1, prefs.MaxSelect),
            SelectImmediately = prefs.MaxSelect == 1 && prefs.MinSelect == 1 && !prefs.RequireManualConfirmation,
            Prompt = SafeGetText(() => prefs.Prompt) ?? "Select card(s).",
            ScreenType = "deck",
            Completion = CreatePendingChoiceCompletion()
        };

        _pendingCouchCardChoices[player.NetId] = pending;

        try
        {
            var indices = await pending.Completion.Task;
            var result = indices
                .Where(index => index >= 0 && index < pending.Cards.Count)
                .Select(index => pending.Cards[index])
                .ToArray();
            return result;
        }
        finally
        {
            _pendingCouchCardChoices.TryRemove(player.NetId, out _);
        }
    }

    private static async Task<IEnumerable<CardModel>> RunCouchHandCardPrompt(
        PlayerChoiceContext context,
        IReadOnlyList<CardModel> cards,
        Player player,
        CardSelectorPrefs prefs)
    {
        if (cards.Count == 0)
            return Array.Empty<CardModel>();

        uint choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        await context.SignalPlayerChoiceBegun(PlayerChoiceOptions.CancelPlayCardActions);
        var pending = new PendingCouchCardChoice
        {
            Player = player,
            ChoiceId = choiceId,
            Kind = PendingCouchChoiceKind.Cards,
            Cards = cards.ToList(),
            CanSkip = prefs.Cancelable || prefs.MinSelect <= 0,
            MinSelect = Math.Max(0, prefs.MinSelect),
            MaxSelect = Math.Max(1, prefs.MaxSelect),
            SelectImmediately = prefs.MaxSelect == 1 && prefs.MinSelect == 1 && !prefs.RequireManualConfirmation,
            IsDiscard = IsDiscardPrompt(prefs),
            Prompt = SafeGetText(() => prefs.Prompt) ?? "Select card(s).",
            ScreenType = "hand",
            Completion = CreatePendingChoiceCompletion()
        };

        _pendingCouchCardChoices[player.NetId] = pending;

        try
        {
            var indices = await pending.Completion.Task;
            var result = indices
                .Where(index => index >= 0 && index < pending.Cards.Count)
                .Select(index => pending.Cards[index])
                .ToArray();
            await context.SignalPlayerChoiceEnded();
            if (pending.IsDiscard)
            {
                await CardCmd.Discard(context, result);
                return Array.Empty<CardModel>();
            }
            return result;
        }
        finally
        {
            _pendingCouchCardChoices.TryRemove(player.NetId, out _);
        }
    }

    private static async Task<IEnumerable<CardModel>> RunCouchBundlePrompt(
        Player player,
        IReadOnlyList<IReadOnlyList<CardModel>> bundles)
    {
        if (bundles.Count == 0)
            return Array.Empty<CardModel>();

        uint choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        var pending = new PendingCouchCardChoice
        {
            Player = player,
            ChoiceId = choiceId,
            Kind = PendingCouchChoiceKind.Bundles,
            Bundles = bundles,
            CanSkip = false,
            MinSelect = 1,
            MaxSelect = 1,
            SelectImmediately = false,
            Prompt = "Choose a bundle.",
            ScreenType = "bundle",
            Completion = CreatePendingChoiceCompletion()
        };

        _pendingCouchCardChoices[player.NetId] = pending;

        try
        {
            int index = (await pending.Completion.Task).FirstOrDefault(-1);
            return index >= 0 && index < bundles.Count ? bundles[index] : Array.Empty<CardModel>();
        }
        finally
        {
            _pendingCouchCardChoices.TryRemove(player.NetId, out _);
        }
    }

    private static async Task<RelicModel?> RunCouchRelicPrompt(Player player, IReadOnlyList<RelicModel> relics)
    {
        if (relics.Count == 0)
            return null;

        uint choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        var pending = new PendingCouchCardChoice
        {
            Player = player,
            ChoiceId = choiceId,
            Kind = PendingCouchChoiceKind.Relics,
            Relics = relics,
            CanSkip = true,
            MinSelect = 0,
            MaxSelect = 1,
            SelectImmediately = true,
            Prompt = "Choose a relic.",
            ScreenType = "relic",
            Completion = CreatePendingChoiceCompletion()
        };

        _pendingCouchCardChoices[player.NetId] = pending;

        try
        {
            int index = (await pending.Completion.Task).FirstOrDefault(-1);
            return index >= 0 && index < relics.Count ? relics[index] : null;
        }
        finally
        {
            _pendingCouchCardChoices.TryRemove(player.NetId, out _);
        }
    }

    private static async Task<Player?> RunCouchPlayerTargetPrompt(Player owner)
    {
        var players = owner.RunState.Players.Where(p => !ReferenceEquals(p, owner)).ToList();
        if (players.Count == 0)
            return null;

        uint choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(owner);
        var pending = new PendingCouchCardChoice
        {
            Player = owner,
            ChoiceId = choiceId,
            Kind = PendingCouchChoiceKind.Players,
            Players = players,
            CanSkip = true,
            MinSelect = 0,
            MaxSelect = 1,
            SelectImmediately = true,
            Prompt = "Choose a player.",
            ScreenType = "player",
            Completion = CreatePendingChoiceCompletion()
        };

        _pendingCouchCardChoices[owner.NetId] = pending;

        try
        {
            int index = (await pending.Completion.Task).FirstOrDefault(-1);
            Player? target = index >= 0 && index < players.Count ? players[index] : null;
            return target;
        }
        finally
        {
            _pendingCouchCardChoices.TryRemove(owner.NetId, out _);
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseACardScreen))]
    private static class CouchChooseACardScreenPatch
    {
        private static bool Prefix(
            PlayerChoiceContext context,
            IReadOnlyList<CardModel> cards,
            Player player,
            bool canSkip,
            ref Task<CardModel?> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            __result = RunCouchChooseACardPrompt(context, cards, player, canSkip);
            GD.Print($"[STS2 MCP] Couch remote card choice opened for player {player.NetId} with {cards.Count} cards.");
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromSimpleGrid))]
    private static class CouchSimpleGridPatch
    {
        private static bool Prefix(
            PlayerChoiceContext context,
            IReadOnlyList<CardModel> cardsIn,
            Player player,
            CardSelectorPrefs prefs,
            ref Task<IEnumerable<CardModel>> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            __result = RunCouchSimpleGridPrompt(context, cardsIn, player, prefs);
            GD.Print($"[STS2 MCP] Couch remote simple-grid card choice opened for player {player.NetId} with {cardsIn.Count} cards.");
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromSimpleGridForRewards))]
    private static class CouchSimpleGridForRewardsPatch
    {
        private static bool Prefix(
            PlayerChoiceContext context,
            List<CardCreationResult> cards,
            Player player,
            CardSelectorPrefs prefs,
            ref Task<IEnumerable<CardModel>> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            __result = RunCouchSimpleGridForRewardsPrompt(context, cards, player, prefs);
            GD.Print($"[STS2 MCP] Couch remote reward-grid card choice opened for player {player.NetId} with {cards.Count} cards.");
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForUpgrade))]
    private static class CouchDeckUpgradePatch
    {
        private static bool Prefix(Player player, CardSelectorPrefs prefs, ref Task<IEnumerable<CardModel>> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            var cards = PileType.Deck.GetPile(player).Cards.Where(c => c.IsUpgradable).ToList();
            __result = RunCouchDeckCardPrompt(cards, player, prefs);
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForTransformation))]
    private static class CouchDeckTransformPatch
    {
        private static bool Prefix(Player player, CardSelectorPrefs prefs, Func<CardModel, CardTransformation>? cardToTransformation, ref Task<IEnumerable<CardModel>> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            var cards = PileType.Deck.GetPile(player).Cards.Where(c => c.Type != CardType.Quest && c.IsTransformable).ToList();
            __result = RunCouchDeckCardPrompt(cards, player, prefs);
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForEnchantment), new[] { typeof(IReadOnlyList<CardModel>), typeof(EnchantmentModel), typeof(int), typeof(CardSelectorPrefs) })]
    private static class CouchDeckEnchantPatch
    {
        private static bool Prefix(IReadOnlyList<CardModel> cards, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, ref Task<IEnumerable<CardModel>> __result)
        {
            if (cards.Count == 0 || !ShouldHandleAsCouchRemoteChoice(cards[0].Owner))
                return true;

            __result = RunCouchDeckCardPrompt(cards, cards[0].Owner, prefs);
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckGeneric))]
    private static class CouchDeckGenericPatch
    {
        private static bool Prefix(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, Func<CardModel, int>? sortingOrder, ref Task<IEnumerable<CardModel>> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            var cards = PileType.Deck.GetPile(player).Cards.ToList();
            cards = filter == null ? cards : cards.Where(filter).ToList();
            if (sortingOrder != null)
                cards = cards.OrderBy(sortingOrder).ToList();
            __result = RunCouchDeckCardPrompt(cards, player, prefs);
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHand))]
    private static class CouchHandPatch
    {
        private static bool Prefix(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, ref Task<IEnumerable<CardModel>> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            var cards = PileType.Hand.GetPile(player).Cards.Where(filter ?? (_ => true)).ToList();
            __result = RunCouchHandCardPrompt(context, cards, player, prefs);
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHandForUpgrade))]
    private static class CouchHandUpgradePatch
    {
        private static bool Prefix(PlayerChoiceContext context, Player player, AbstractModel source, ref Task<CardModel?> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            async Task<CardModel?> Run()
            {
                var cards = PileType.Hand.GetPile(player).Cards.Where(c => c.IsUpgradable).ToList();
                var selected = await RunCouchHandCardPrompt(context, cards, player, new CardSelectorPrefs(new MegaCrit.Sts2.Core.Localization.LocString("gameplay_ui", "CHOOSE_CARD_UPGRADE_HEADER"), 1));
                return selected.FirstOrDefault();
            }

            __result = Run();
            return false;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseABundleScreen))]
    private static class CouchBundlePatch
    {
        private static bool Prefix(Player player, IReadOnlyList<IReadOnlyList<CardModel>> bundles, ref Task<IEnumerable<CardModel>> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            __result = RunCouchBundlePrompt(player, bundles);
            return false;
        }
    }

    [HarmonyPatch(typeof(RelicSelectCmd), nameof(RelicSelectCmd.FromChooseARelicScreen))]
    private static class CouchRelicPatch
    {
        private static bool Prefix(Player player, IReadOnlyList<RelicModel> relics, ref Task<RelicModel?> __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            __result = RunCouchRelicPrompt(player, relics);
            return false;
        }
    }

    [HarmonyPatch(typeof(MendRestSiteOption), nameof(MendRestSiteOption.OnSelect))]
    private static class CouchMendPatch
    {
        private static bool Prefix(MendRestSiteOption __instance, ref Task<bool> __result)
        {
            var ownerProperty = typeof(RestSiteOption).GetProperty("Owner", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var owner = ownerProperty?.GetValue(__instance) as Player;
            if (owner == null || !ShouldHandleAsCouchRemoteChoice(owner))
                return true;

            async Task<bool> Run()
            {
                var target = await RunCouchPlayerTargetPrompt(owner);
                if (target == null)
                    return false;

                await CreatureCmd.Heal(target.Creature, MendRestSiteOption.GetHealAmount(target));
                await MegaCrit.Sts2.Core.Hooks.Hook.AfterRestSiteHeal(target.RunState, target, isMimicked: false);
                NRestSiteRoom.Instance?.AnimateDescriptionUp();
                return true;
            }

            __result = Run();
            return false;
        }
    }

    [HarmonyPatch(typeof(ReadyToBeginEnemyTurnAction), "ExecuteAction")]
    private static class CouchReadyToBeginEnemyTurnPatch
    {
        private static void Postfix()
        {
            if (!IsCouchPseudoMultiplayerRun())
                return;

            var runState = RunManager.Instance.DebugOnlyGetState();
            if (runState == null)
                return;

            foreach (var player in runState.Players)
            {
                if (LocalContext.IsMe(player))
                    continue;

                CombatManager.Instance.SetReadyToBeginEnemyTurn(player);
            }
        }
    }
}
