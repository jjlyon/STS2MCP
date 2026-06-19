using System;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Rooms;

namespace STS2_MCP;

public static partial class McpMod
{
    private static bool IsCombatPlayPhase()
    {
        var property = typeof(CombatManager).GetProperty(
            "IsPlayPhase",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (property?.GetValue(CombatManager.Instance) is bool isPlayPhase)
            return isPlayPhase;

        return CombatManager.Instance.IsInProgress && !CombatManager.Instance.PlayerActionsDisabled;
    }

    private static MerchantInventory? GetMerchantInventory(MerchantRoom merchantRoom)
    {
        var property = typeof(MerchantRoom).GetProperty(
            "Inventory",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        return property?.GetValue(merchantRoom) as MerchantInventory;
    }
}
