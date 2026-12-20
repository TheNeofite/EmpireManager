using Dalamud.Game.Inventory;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace EmpireManager.Services;

/// <summary>
/// Scans the player's bags for equipment pieces and maps them to mannequin slot indices.
/// Only bags 1-4 are scanned (no armoury chest), per user preference.
/// </summary>
public class InventoryScanService
{
    private static readonly GameInventoryType[] BagTypes =
    {
        GameInventoryType.Inventory1,
        GameInventoryType.Inventory2,
        GameInventoryType.Inventory3,
        GameInventoryType.Inventory4
    };

    private readonly IGameInventory _gameInventory;
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _log;

    public InventoryScanService(IGameInventory gameInventory, IDataManager dataManager, IPluginLog log)
    {
        _gameInventory = gameInventory;
        _dataManager = dataManager;
        _log = log;
    }

    /// <summary>
    /// Returns how many equipment pieces per mannequin slot index are in the bags.
    /// Slot indices follow <see cref="EmpireManager.Models.SlotDefinitions"/>:
    /// 0 = Waffe, 1 = Kopf, 2 = Brust, 3 = Handschuhe, 4 = Hose, 5 = Schuhe,
    /// 6 = Off Hand, 7 = Ohrringe, 8 = Halskette, 9 = Handgelenke.
    /// Rings/soul crystals are ignored on purpose (no mannequin slot).
    /// </summary>
    public Dictionary<int, int> ScanBagEquipmentBySlot()
    {
        var counts = new Dictionary<int, int>();

        try
        {
            var sheet = _dataManager.GetExcelSheet<Item>();
            if (sheet == null)
            {
                _log.Warning("Inventory scan: item sheet not available");
                return counts;
            }

            foreach (var bag in BagTypes)
            {
                foreach (var item in _gameInventory.GetInventoryItems(bag))
                {
                    if (item.IsEmpty)
                        continue;

                    var slot = GetMannequinSlot(item.BaseItemId, sheet);
                    if (slot == null)
                        continue;

                    counts[slot.Value] = counts.GetValueOrDefault(slot.Value) + 1;
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Inventory scan failed");
        }

        return counts;
    }

    /// <summary>
    /// Maps an item id to its mannequin slot index if it is an equippable piece, otherwise null.
    /// Uses the EquipSlotCategory sheet (verified Lumina fields: MainHand, OffHand, Head, Body,
    /// Gloves = Hands, Legs, Feet, Ears, Neck, Wrists).
    /// </summary>
    private static int? GetMannequinSlot(uint itemId, ExcelSheet<Item> sheet)
    {
        if (!sheet.TryGetRow(itemId, out var item))
            return null;

        var slotCategoryRef = item.EquipSlotCategory;
        if (!slotCategoryRef.IsValid)
            return null;

        var slotCategory = slotCategoryRef.Value;
        if (slotCategory.MainHand > 0) return 0;  // Waffe (auch 2H-Waffen)
        if (slotCategory.OffHand > 0) return 6;   // Off Hand (Schild etc.)
        if (slotCategory.Head > 0) return 1;    // Kopf
        if (slotCategory.Body > 0) return 2;    // Brust
        if (slotCategory.Gloves > 0) return 3;  // Handschuhe
        if (slotCategory.Legs > 0) return 4;    // Hose
        if (slotCategory.Feet > 0) return 5;    // Schuhe
        if (slotCategory.Ears > 0) return 7;    // Ohrringe
        if (slotCategory.Neck > 0) return 8;    // Halskette
        if (slotCategory.Wrists > 0) return 9;  // Handgelenke
        return null;
    }
}
