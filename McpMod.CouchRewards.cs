using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

public static partial class McpMod
{
    private sealed class PendingCouchRewardSet
    {
        public required Player Player { get; init; }
        public required List<Reward> Rewards { get; init; }
        public required bool IsTerminal { get; init; }
        public required bool DisallowSkipping { get; init; }
        public required TaskCompletionSource Completion { get; init; }
        public Reward? ActiveReward { get; set; }
    }

    private static readonly ConcurrentDictionary<ulong, List<PendingCouchRewardSet>> _pendingCouchRewards = new();

    private static void PushPendingCouchRewards(PendingCouchRewardSet pending)
    {
        lock (_pendingCouchRewards)
        {
            var rewards = _pendingCouchRewards.GetOrAdd(pending.Player.NetId, _ => new List<PendingCouchRewardSet>());
            rewards.Add(pending);
        }
    }

    private static bool TryPeekPendingCouchRewards(Player player, out PendingCouchRewardSet pending)
    {
        lock (_pendingCouchRewards)
        {
            if (_pendingCouchRewards.TryGetValue(player.NetId, out var rewards) && rewards.Count > 0)
            {
                pending = rewards[^1];
                return true;
            }
        }

        pending = null!;
        return false;
    }

    private static void RemovePendingCouchRewards(PendingCouchRewardSet pending)
    {
        lock (_pendingCouchRewards)
        {
            if (!_pendingCouchRewards.TryGetValue(pending.Player.NetId, out var rewards))
                return;

            rewards.Remove(pending);
            if (rewards.Count == 0)
                _pendingCouchRewards.TryRemove(pending.Player.NetId, out _);
        }
    }

    private static bool TryBuildPendingCouchRewardState(
        Player player,
        Dictionary<string, object?> currentState,
        out Dictionary<string, object?> state)
    {
        state = new Dictionary<string, object?>();
        if (!TryPeekPendingCouchRewards(player, out var pending))
            return false;

        if (pending.ActiveReward is CardReward
            && currentState.TryGetValue("state_type", out var stateTypeObj)
            && stateTypeObj as string == "card_reward")
        {
            return false;
        }

        if (pending.ActiveReward != null)
        {
            state = new Dictionary<string, object?>
            {
                ["is_terminal"] = pending.IsTerminal,
                ["can_proceed"] = false,
                ["remote_reward"] = true,
                ["is_resolving"] = true,
                ["message"] = $"Resolving reward: {GetRewardTypeName(pending.ActiveReward)}",
                ["items"] = Array.Empty<Dictionary<string, object?>>()
            };
            return true;
        }

        state = new Dictionary<string, object?>
        {
            ["is_terminal"] = pending.IsTerminal,
            ["can_proceed"] = !pending.DisallowSkipping || pending.Rewards.Count == 0,
            ["remote_reward"] = true,
            ["items"] = pending.Rewards.Select((reward, index) => BuildCouchRewardItemState(reward, index)).ToList()
        };
        return true;
    }

    private static Dictionary<string, object?> BuildCouchRewardItemState(Reward reward, int index)
    {
        var item = new Dictionary<string, object?>
        {
            ["index"] = index,
            ["type"] = GetRewardTypeName(reward),
            ["description"] = SafeGetText(() => reward.Description),
            ["keywords"] = BuildHoverTips(reward.HoverTips)
        };

        if (reward is GoldReward goldReward)
        {
            item["gold_amount"] = goldReward.Amount;
        }
        else if (reward is PotionReward potionReward && potionReward.Potion != null)
        {
            item["potion_id"] = potionReward.Potion.Id.Entry;
            item["potion_name"] = SafeGetText(() => potionReward.Potion.Title);
            item["potion_description"] = SafeGetText(() => potionReward.Potion.DynamicDescription);
        }
        else if (reward is RelicReward relicReward)
        {
            var relic = GetInstanceFieldValue(relicReward, "_relic") as RelicModel;
            if (relic != null)
            {
                item["relic_id"] = relic.Id.Entry;
                item["relic_name"] = SafeGetText(() => relic.Title);
                item["relic_description"] = SafeGetText(() => relic.DynamicDescription);
            }
        }
        else if (reward is CardReward cardReward)
        {
            item["cards"] = cardReward.Cards.Select((card, cardIndex) =>
            {
                var cardInfo = BuildCardInfo(card);
                cardInfo["index"] = cardIndex;
                return cardInfo;
            }).ToList();
        }

        return item;
    }

    private static Dictionary<string, object?>? TryExecutePendingCouchRewardAction(
        Player player,
        string action,
        Dictionary<string, JsonElement> data)
    {
        if (!TryPeekPendingCouchRewards(player, out var pending))
            return null;

        if (action == "claim_reward")
        {
            if (pending.ActiveReward != null)
                return Error($"Reward is already resolving: {GetRewardTypeName(pending.ActiveReward)}");

            if (!data.TryGetValue("index", out var indexElem))
                return Error("Missing 'index' (reward index)");

            int index = indexElem.GetInt32();
            if (index < 0 || index >= pending.Rewards.Count)
                return Error($"Reward index {index} out of range ({pending.Rewards.Count} rewards available)");

            var reward = pending.Rewards[index];
            pending.ActiveReward = reward;
            TaskHelper.RunSafely(ClaimPendingCouchReward(pending, reward));

            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = $"Claiming remote reward: {GetRewardTypeName(reward)}"
            };
        }

        if (action == "proceed")
        {
            if (pending.DisallowSkipping && pending.Rewards.Count > 0)
                return Error("This reward screen cannot be skipped");

            CompletePendingCouchRewards(pending, skipRemaining: true);
            return new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["message"] = "Proceeding from rewards"
            };
        }

        return null;
    }

    private static async Task ClaimPendingCouchReward(PendingCouchRewardSet pending, Reward reward)
    {
        try
        {
            int appliedCountBefore = GetAppliedRewardCount(reward);
            bool removeReward = reward is RelicReward relicReward && ShouldHandleAsCouchRemoteChoice(pending.Player)
                ? await SelectRemoteCouchRelicReward(relicReward)
                : await SelectCouchRewardWithLocalContext(pending.Player, reward, appliedCountBefore);

            if (removeReward)
                pending.Rewards.Remove(reward);

            if (pending.Rewards.Count == 0 && !pending.IsTerminal)
                CompletePendingCouchRewards(pending, skipRemaining: false);
        }
        finally
        {
            if (ReferenceEquals(pending.ActiveReward, reward))
                pending.ActiveReward = null;
        }
    }

    private static async Task<bool> SelectCouchRewardWithLocalContext(Player player, Reward reward, int appliedCountBefore)
    {
        using (UseCouchLocalContext(player))
            return await InvokeRewardSelect(reward, appliedCountBefore);
    }

    private static async Task<bool> SelectRemoteCouchRelicReward(RelicReward reward)
    {
        var relic = GetInstanceFieldValue(reward, "_relic") as RelicModel;
        if (relic == null)
            return false;

        GD.Print($"[STS2 MCP] Couch remote relic reward obtain: player={reward.Player.NetId} relic={relic.Id.Entry}");
        RunManager.Instance.RewardSynchronizer.SyncLocalObtainedRelic(relic);
        ObtainCouchRemoteRelicWithoutAfterObtained(relic, reward.Player);
        using (UseCouchLocalContext(reward.Player))
            await relic.AfterObtained();

        await Hook.AfterRewardTaken(reward.Player.RunState, reward.Player, reward);
        if (reward.ParentRewardSet != null)
        {
            reward.ParentRewardSet.RemoveReward(reward);
            await InvokeRewardSelect(reward.ParentRewardSet, 0);
        }

        return true;
    }

    private static void CompletePendingCouchRewards(PendingCouchRewardSet pending, bool skipRemaining)
    {
        if (skipRemaining)
        {
            using (UseCouchLocalContext(pending.Player))
            {
                foreach (var reward in pending.Rewards.ToList())
                    reward.OnSkipped();
            }
        }

        pending.Rewards.Clear();
        RemovePendingCouchRewards(pending);
        pending.Completion.TrySetResult();
        GD.Print($"[STS2 MCP] Couch remote rewards completed: player={pending.Player.NetId} skipped={skipRemaining}");
    }

    private static async Task RunCouchRemoteRewardOffer(RewardsSet rewardsSet)
    {
        var player = rewardsSet.Player;
        if (player.Creature.IsDead)
            return;

        await rewardsSet.GenerateWithoutOffering();
        bool isTerminal = rewardsSet.Room is CombatRoom;
        if (rewardsSet.Rewards.Count <= 0 && !isTerminal)
            return;

        await InvokeBeforeRewardsOffered(player, rewardsSet.Rewards);
        var pending = new PendingCouchRewardSet
        {
            Player = player,
            Rewards = rewardsSet.Rewards.ToList(),
            IsTerminal = isTerminal,
            DisallowSkipping = rewardsSet.DisallowSkipping,
            Completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };

        PushPendingCouchRewards(pending);
        GD.Print($"[STS2 MCP] Couch remote rewards pending: player={player.NetId} rewards={pending.Rewards.Count} terminal={isTerminal}");
        await pending.Completion.Task;
    }

    private static async Task<bool> InvokeRewardSelect(Reward reward, int appliedCountBefore)
    {
        var wrapperMethod = FindRewardSelectWrapperMethod();
        if (wrapperMethod != null)
            return await InvokeRewardSelectMethod(reward, wrapperMethod, appliedCountBefore);

        var onSelectMethod = FindRewardOnSelectMethod();
        if (onSelectMethod == null)
            throw new InvalidOperationException("Reward.OnSelectWrapper and Reward.OnSelect were not found");

        GD.Print("[STS2 MCP] Reward.OnSelectWrapper was not found; falling back to Reward.OnSelect.");
        return await InvokeRewardOnSelectFallback(reward, onSelectMethod, appliedCountBefore);
    }

    private static async Task<bool> InvokeRewardSelectMethod(Reward reward, MethodInfo method, int appliedCountBefore)
    {
        try
        {
            var task = (Task<bool>)method.Invoke(reward, Array.Empty<object>())!;
            bool removeReward = await task;
            return removeReward || GetAppliedRewardCount(reward) > appliedCountBefore;
        }
        catch (Exception ex) when (GetAppliedRewardCount(reward) > appliedCountBefore)
        {
            GD.PrintErr($"[STS2 MCP] Reward selection threw after applying reward; treating as selected: {ex.GetBaseException().Message}");
            return true;
        }
    }

    private static async Task<bool> InvokeRewardOnSelectFallback(Reward reward, MethodInfo onSelectMethod, int appliedCountBefore)
    {
        try
        {
            bool success = await InvokeRewardOnSelectOnly(reward, onSelectMethod);
            if (success)
                await Hook.AfterRewardTaken(reward.Player.RunState, reward.Player, reward);

            if (reward.ParentRewardSet != null)
            {
                var parentRewardSet = reward.ParentRewardSet;
                parentRewardSet.RemoveReward(reward);
                await InvokeRewardOnSelectOnly(parentRewardSet, onSelectMethod);
            }

            return success || GetAppliedRewardCount(reward) > appliedCountBefore;
        }
        catch (Exception ex) when (GetAppliedRewardCount(reward) > appliedCountBefore)
        {
            GD.PrintErr($"[STS2 MCP] Reward selection threw after applying reward; treating as selected: {ex.GetBaseException().Message}");
            return true;
        }
    }

    private static async Task<bool> InvokeRewardOnSelectOnly(Reward reward, MethodInfo onSelectMethod)
    {
        var task = (Task<bool>)onSelectMethod.Invoke(reward, Array.Empty<object>())!;
        return await task;
    }

    private static MethodInfo? FindRewardSelectWrapperMethod()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        return typeof(Reward).GetMethod("OnSelectWrapper", flags);
    }

    private static MethodInfo? FindRewardOnSelectMethod()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        return typeof(Reward).GetMethod("OnSelect", flags);
    }

    private static int GetAppliedRewardCount(Reward reward)
    {
        if (reward is RelicReward relicReward)
        {
            var relic = GetInstanceFieldValue(relicReward, "_relic") as RelicModel;
            if (relic == null)
                return 0;

            return reward.Player.Relics.Count(playerRelic => playerRelic.Id == relic.Id);
        }

        return 0;
    }

    private static async Task InvokeBeforeRewardsOffered(Player player, List<Reward> rewards)
    {
        var method = typeof(Hook).GetMethod(
            "BeforeRewardsOffered",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (method == null)
            return;

        if (method.Invoke(null, new object[] { player.RunState, player, rewards }) is Task task)
            await task;
    }

    [HarmonyPatch(typeof(NPotionContainer), nameof(NPotionContainer.AnimatePotion))]
    private static class CouchPotionContainerAnimatePotionPatch
    {
        private static bool Prefix(NPotionContainer __instance, PotionModel potion)
        {
            if (!IsCouchLocalMultiplayerRun())
                return true;

            if (GetInstanceFieldValue(__instance, "_holders") is not IEnumerable<NPotionHolder> holders)
                return true;

            if (holders.Any(holder => holder.Potion?.Model == potion))
                return true;

            GD.Print($"[STS2 MCP] Couch remote potion animation skipped: player={potion.Owner.NetId} potion={potion.Id.Entry}");
            return false;
        }
    }

    [HarmonyPatch(typeof(RewardsSet), nameof(RewardsSet.Offer))]
    private static class CouchRewardsOfferPatch
    {
        private static bool Prefix(RewardsSet __instance, ref Task __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(__instance.Player))
            {
                if (IsCouchLocalMultiplayerRun())
                    GD.Print($"[STS2 MCP] Couch remote rewards pass-through: player={__instance.Player.NetId} rewards={__instance.Rewards.Count}");
                return true;
            }

            __result = RunCouchRemoteRewardOffer(__instance);
            GD.Print($"[STS2 MCP] Couch remote rewards opened for player {__instance.Player.NetId} with {__instance.Rewards.Count} rewards.");
            return false;
        }
    }

    [HarmonyPatch(typeof(NeowsBones), nameof(NeowsBones.AfterObtained))]
    private static class CouchNeowsBonesAfterObtainedPatch
    {
        private static bool Prefix(NeowsBones __instance, ref Task __result)
        {
            var player = __instance.Owner;
            if (!ShouldHandleAsCouchRemoteChoice(player))
                return true;

            __result = RunCouchNeowsBonesAfterObtained(__instance, player);
            return false;
        }
    }

    private static async Task RunCouchNeowsBonesAfterObtained(NeowsBones relic, Player player)
    {
        var candidates = ModelDb.Event<Neow>().AllPossibleOptions
            .Where(option => option.Relic != null
                && option.Relic.IsAllowed(player.RunState)
                && option.Relic is not NeowsBones)
            .Select(option => option.Relic!)
            .OfType<RelicModel>()
            .ToList();
        player.PlayerRng.Rewards.Shuffle(candidates);
        var rewards = candidates
            .Take(relic.DynamicVars["Relics"].IntValue)
            .Select(rewardRelic => new RelicReward(rewardRelic, player))
            .Cast<Reward>()
            .ToList();

        var rewardsSet = new RewardsSet(player)
            .WithCustomRewards(rewards)
            .WithSkippingDisallowed();
        await RunCouchRemoteRewardOffer(rewardsSet);

        var availableCurses = ModelDb.CardPool<CurseCardPool>()
            .GetUnlockedCards(player.UnlockState, player.RunState.CardMultiplayerConstraint)
            .Where(card => card.CanBeGeneratedByModifiers)
            .ToHashSet();
        var curseResults = new List<CardPileAddResult>();
        using (UseCouchLocalContext(player))
        {
            for (int i = 0; i < relic.DynamicVars["Curses"].IntValue; i++)
            {
                var curseModel = player.RunState.Rng.Niche.NextItem(availableCurses);
                if (curseModel == null)
                    break;

                availableCurses.Remove(curseModel);
                var curse = player.RunState.CreateCard(curseModel, player);
                var result = await CardPileCmd.Add(curse, PileType.Deck);
                curseResults.Add(result);
                RunManager.Instance.RewardSynchronizer.SyncLocalObtainedCard(result.cardAdded);
            }

            CardCmd.PreviewCardPileAdd(curseResults, 2f);
            await Cmd.Wait(0.75f);
        }
    }

}
