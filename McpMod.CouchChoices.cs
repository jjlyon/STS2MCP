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
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

public static partial class McpMod
{
    private sealed class PendingCouchCardChoice
    {
        public required Player Player { get; init; }
        public required uint ChoiceId { get; init; }
        public required IReadOnlyList<CardModel> Cards { get; init; }
        public required bool CanSkip { get; init; }
        public required int MinSelect { get; init; }
        public required int MaxSelect { get; init; }
        public required bool SelectImmediately { get; init; }
        public required string Prompt { get; init; }
        public required string ScreenType { get; init; }
        public HashSet<int> SelectedIndices { get; } = new();
        public required TaskCompletionSource<IReadOnlyList<int>> Completion { get; init; }
    }

    private static readonly ConcurrentDictionary<ulong, PendingCouchCardChoice> _pendingCouchCardChoices = new();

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
        return true;
    }

    private static Dictionary<string, object?>? TryExecutePendingCouchCardChoice(
        Player player,
        string action,
        Dictionary<string, JsonElement> data)
    {
        if (!_pendingCouchCardChoices.TryGetValue(player.NetId, out var pending))
            return null;

        if (action == "select_card")
        {
            if (!data.TryGetValue("index", out var indexElem))
                return Error("Missing 'index' (card index)");

            int index = indexElem.GetInt32();
            if (index < 0 || index >= pending.Cards.Count)
                return Error($"Card index {index} out of range ({pending.Cards.Count} cards available)");

            if (pending.SelectImmediately)
            {
                pending.Completion.TrySetResult(new[] { index });
                return new Dictionary<string, object?>
                {
                    ["status"] = "ok",
                    ["message"] = $"Choosing card: {SafeGetText(() => pending.Cards[index].Title)}"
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

        if (action == "cancel_selection")
        {
            if (!pending.CanSkip)
                return Error("This card choice cannot be skipped");

            pending.Completion.TrySetResult(Array.Empty<int>());
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = "Skipping card choice"
            };
        }

        if (action == "confirm_selection")
        {
            if (pending.SelectImmediately)
                return Error("Choose-a-card prompts select immediately; use select_card(index)");
            if (pending.SelectedIndices.Count < pending.MinSelect)
                return Error($"Select at least {pending.MinSelect} card(s)");

            pending.Completion.TrySetResult(pending.SelectedIndices.OrderBy(i => i).ToArray());
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Confirmed {pending.SelectedIndices.Count} card(s)"
            };
        }

        return null;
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
            Cards = cards.ToList(),
            CanSkip = canSkip,
            MinSelect = 1,
            MaxSelect = 1,
            SelectImmediately = true,
            Prompt = "Choose a card.",
            ScreenType = "choose",
            Completion = new TaskCompletionSource<IReadOnlyList<int>>()
        };

        _pendingCouchCardChoices[player.NetId] = pending;

        try
        {
            var indices = await pending.Completion.Task;
            int index = indices.FirstOrDefault(-1);
            var result = PlayerChoiceResult.FromIndex(index);
            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(player, choiceId, result);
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
            Cards = cards.ToList(),
            CanSkip = prefs.Cancelable || prefs.MinSelect <= 0,
            MinSelect = Math.Max(0, prefs.MinSelect),
            MaxSelect = Math.Max(1, prefs.MaxSelect),
            SelectImmediately = false,
            Prompt = SafeGetText(() => prefs.Prompt) ?? "Select card(s).",
            ScreenType = "grid",
            Completion = new TaskCompletionSource<IReadOnlyList<int>>()
        };

        _pendingCouchCardChoices[player.NetId] = pending;

        try
        {
            var indices = await pending.Completion.Task;
            var indexList = indices.ToList();
            var result = PlayerChoiceResult.FromIndexes(indexList);
            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(player, choiceId, result);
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
}
