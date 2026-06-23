using System;
using System.Reflection;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

public static partial class McpMod
{
    private static bool TryInvokeCouchSharedEventVote(Player player, int optionIndex, out string error)
    {
        // Compatibility facade for EventSynchronizer.PlayerVotedForSharedOptionIndex(Player, uint, uint).
        // Native multiplayer exposes shared-event voting through this internal method from the event UI.
        error = "";
        var eventSync = RunManager.Instance.EventSynchronizer;
        var pageField = eventSync.GetType().GetField("_pageIndex", BindingFlags.Instance | BindingFlags.NonPublic);
        uint pageIndex = pageField?.GetValue(eventSync) is uint page ? page : 0;
        var voteMethod = eventSync.GetType().GetMethod(
            "PlayerVotedForSharedOptionIndex",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (voteMethod == null)
        {
            error = "EventSynchronizer.PlayerVotedForSharedOptionIndex was not found";
            return false;
        }

        voteMethod.Invoke(eventSync, new object[] { player, (uint)optionIndex, pageIndex });
        return true;
    }

    private static bool TryInvokeCouchChooseEventOption(Player player, int optionIndex, out string error)
    {
        // Compatibility facade for EventSynchronizer.ChooseOptionForEvent(Player, int).
        // This is the same internal path used after a local non-shared event option is chosen.
        error = "";
        var eventSync = RunManager.Instance.EventSynchronizer;
        var chooseMethod = eventSync.GetType().GetMethod(
            "ChooseOptionForEvent",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (chooseMethod == null)
        {
            error = "EventSynchronizer.ChooseOptionForEvent was not found";
            return false;
        }

        chooseMethod.Invoke(eventSync, new object[] { player, optionIndex });
        return true;
    }

    private static async Task CouchChooseRestOptionViaSynchronizer(Player player, int optionIndex)
    {
        // Compatibility facade for RestSiteSynchronizer.ChooseOption(Player, int).
        // Public rest-site APIs expose per-player options, but the actual selection entrypoint is internal.
        var method = RunManager.Instance.RestSiteSynchronizer.GetType().GetMethod(
            "ChooseOption",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (method == null)
            throw new InvalidOperationException("RestSiteSynchronizer.ChooseOption was not found");

        using (UseCouchLocalContext(player))
        {
            var task = (Task<bool>)method.Invoke(
                RunManager.Instance.RestSiteSynchronizer,
                new object[] { player, optionIndex })!;
            await task;
        }
    }

    private static void CouchNotifyMapLocationChanged()
    {
        // Compatibility facade for RunManager.AfterMapLocationChanged().
        // Used after couch-only event completion reopens the map without going through a normal map vote.
        var method = typeof(RunManager).GetMethod(
            "AfterMapLocationChanged",
            BindingFlags.Instance | BindingFlags.NonPublic);
        method?.Invoke(RunManager.Instance, Array.Empty<object>());
    }
}
