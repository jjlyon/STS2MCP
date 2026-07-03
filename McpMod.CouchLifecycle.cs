using System;
using System.Collections.Concurrent;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

public static partial class McpMod
{
    // Couch lifecycle state services. These replace the per-client UI/session state that
    // real remote STS2 clients would normally hold in their own process.
    private static readonly ConcurrentDictionary<string, MerchantInventory> _couchMerchantInventories = new();
    private static readonly ConcurrentDictionary<string, bool> _couchEventNonProceedChoices = new();
    private static readonly ConcurrentDictionary<string, bool> _couchEventChoicesInProgress = new();
    private static readonly ConcurrentDictionary<string, bool> _couchShopClosedSlots = new();

    private static bool IsCouchLocalMultiplayerRun()
    {
        if (RunManager.Instance?.IsInProgress != true)
            return false;

        var runState = RunManager.Instance.DebugOnlyGetState();
        return runState?.Players.Count is >= 2 and <= 4
            && runState.Players.All(player => player.NetId >= 1 && player.NetId <= 4);
    }

    private static bool IsCouchPlayer(Player player)
    {
        var runState = RunManager.Instance?.DebugOnlyGetState();
        return runState != null
            && runState.Players.Any(runPlayer => runPlayer.NetId == player.NetId)
            && IsCouchLocalMultiplayerRun();
    }

    private static void EnsureCouchLifecycleReady()
    {
        if (!IsCouchLocalMultiplayerRun())
            return;

        var combatSync = RunManager.Instance.CombatStateSynchronizer;
        if (combatSync != null && !combatSync.IsDisabled)
        {
            combatSync.IsDisabled = true;
            GD.Print("[STS2 MCP] Couch lifecycle: disabled network combat-state sync barrier.");
        }
    }

    private static IDisposable UseCouchLocalContext(Player player)
    {
        var previous = LocalContext.NetId;
        LocalContext.NetId = player.NetId;
        GD.Print($"[STS2 MCP] Couch local context enter: player={player.NetId} previous={previous?.ToString() ?? "none"}");
        return new RestoreLocalContext(previous);
    }

    private sealed class RestoreLocalContext : IDisposable
    {
        private readonly ulong? _previous;

        public RestoreLocalContext(ulong? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            LocalContext.NetId = _previous;
            GD.Print($"[STS2 MCP] Couch local context restore: player={_previous?.ToString() ?? "none"}");
        }
    }

    private static void ClearCouchLifecycleState()
    {
        _pendingCouchCardChoices.Clear();
        _pendingCouchRewards.Clear();
        _couchMerchantInventories.Clear();
        _couchEventNonProceedChoices.Clear();
        _couchEventChoicesInProgress.Clear();
        _couchShopClosedSlots.Clear();
    }

    private static string CouchEventChoiceKey(Player player, EventModel eventModel)
    {
        var runState = player.RunState;
        var coord = runState.CurrentMapCoord;
        return $"{runState.CurrentActIndex}:{coord?.col ?? -1}:{coord?.row ?? -1}:{eventModel.Id.Entry}:{player.NetId}";
    }

    private static bool HasCouchNonProceedEventChoice(Player player, EventModel eventModel)
    {
        return _couchEventNonProceedChoices.ContainsKey(CouchEventChoiceKey(player, eventModel));
    }

    private static bool HasCouchEventChoiceInProgress(Player player, EventModel eventModel)
    {
        return _couchEventChoicesInProgress.ContainsKey(CouchEventChoiceKey(player, eventModel));
    }

    private static void MarkCouchEventChoiceInProgress(Player player, EventModel eventModel)
    {
        _couchEventChoicesInProgress[CouchEventChoiceKey(player, eventModel)] = true;
        GD.Print($"[STS2 MCP] Couch event choice in progress: player={player.NetId} event={eventModel.Id.Entry}");
    }

    private static void ClearCouchEventChoiceInProgress(Player player, EventModel eventModel)
    {
        _couchEventChoicesInProgress.TryRemove(CouchEventChoiceKey(player, eventModel), out _);
    }

    private static void MarkCouchNonProceedEventChoice(Player player, EventModel eventModel)
    {
        _couchEventNonProceedChoices[CouchEventChoiceKey(player, eventModel)] = true;
        GD.Print($"[STS2 MCP] Couch event marker set: player={player.NetId} event={eventModel.Id.Entry}");
    }

    private static MerchantInventory GetCouchMerchantInventory(Player player)
    {
        var runState = player.RunState;
        var key = $"{runState.CurrentActIndex}:{runState.TotalFloor}:{player.NetId}";
        return _couchMerchantInventories.GetOrAdd(key, _ =>
        {
            GD.Print($"[STS2 MCP] Couch shop inventory created: player={player.NetId} floor={runState.TotalFloor}");
            return MerchantInventory.CreateForNormalMerchant(player);
        });
    }

    private static string CouchShopSlotKey(Player player)
    {
        var runState = player.RunState;
        return $"{runState.CurrentActIndex}:{runState.TotalFloor}:{player.NetId}";
    }

    private static bool HasCouchShopClosed(Player player)
    {
        return _couchShopClosedSlots.ContainsKey(CouchShopSlotKey(player));
    }

    private static void MarkCouchShopClosed(Player player)
    {
        _couchShopClosedSlots[CouchShopSlotKey(player)] = true;
        GD.Print($"[STS2 MCP] Couch shop closed marker set: player={player.NetId}");
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class CouchLifecycleCleanupPatch
    {
        private static void Postfix()
        {
            ClearCouchLifecycleState();
        }
    }
}
