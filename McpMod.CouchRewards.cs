using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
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

    private static readonly ConcurrentDictionary<ulong, PendingCouchRewardSet> _pendingCouchRewards = new();

    private static bool TryBuildPendingCouchRewardState(
        Player player,
        Dictionary<string, object?> currentState,
        out Dictionary<string, object?> state)
    {
        state = new Dictionary<string, object?>();
        if (!_pendingCouchRewards.TryGetValue(player.NetId, out var pending))
            return false;

        if (pending.ActiveReward is CardReward
            && currentState.TryGetValue("state_type", out var stateTypeObj)
            && stateTypeObj as string == "card_reward")
        {
            return false;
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
        if (!_pendingCouchRewards.TryGetValue(player.NetId, out var pending))
            return null;

        if (action == "claim_reward")
        {
            if (!data.TryGetValue("index", out var indexElem))
                return Error("Missing 'index' (reward index)");

            int index = indexElem.GetInt32();
            if (index < 0 || index >= pending.Rewards.Count)
                return Error($"Reward index {index} out of range ({pending.Rewards.Count} rewards available)");

            var reward = pending.Rewards[index];
            pending.ActiveReward = reward;
            if (reward is CardReward)
            {
                TaskHelper.RunSafely(ClaimPendingCouchReward(pending, reward));
            }
            else
            {
                try
                {
                    ClaimPendingCouchReward(pending, reward).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    if (ReferenceEquals(pending.ActiveReward, reward))
                        pending.ActiveReward = null;
                    return Error($"Failed to claim reward: {ex.GetBaseException().Message}");
                }
            }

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
            bool removeReward;
            using (UseCouchLocalContext(pending.Player))
                removeReward = await InvokeRewardOnSelectWrapper(reward);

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
        _pendingCouchRewards.TryRemove(pending.Player.NetId, out _);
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

        _pendingCouchRewards[player.NetId] = pending;
        GD.Print($"[STS2 MCP] Couch remote rewards pending: player={player.NetId} rewards={pending.Rewards.Count} terminal={isTerminal}");
        await pending.Completion.Task;
    }

    private static async Task<bool> InvokeRewardOnSelectWrapper(Reward reward)
    {
        var method = typeof(Reward).GetMethod(
            "OnSelectWrapper",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (method == null)
            throw new InvalidOperationException("Reward.OnSelectWrapper was not found");

        var task = (Task<bool>)method.Invoke(reward, Array.Empty<object>())!;
        return await task;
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

    [HarmonyPatch(typeof(RewardsSet), nameof(RewardsSet.Offer))]
    private static class CouchRewardsOfferPatch
    {
        private static bool Prefix(RewardsSet __instance, ref Task __result)
        {
            if (!ShouldHandleAsCouchRemoteChoice(__instance.Player))
                return true;

            __result = RunCouchRemoteRewardOffer(__instance);
            GD.Print($"[STS2 MCP] Couch remote rewards opened for player {__instance.Player.NetId} with {__instance.Rewards.Count} rewards.");
            return false;
        }
    }
}
