namespace EmpireManager.Models;

/// <summary>
/// Represents a character from AutoRetainer with submarine data.
/// </summary>
public class SubmarineCharacter
{
    public ulong CID { get; set; }
    public string Name { get; set; } = "";
    public string World { get; set; } = "";
    public uint Gil { get; set; }
    public int SubmarineCount { get; set; }
    
    public override string ToString() => $"{Name}@{World} ({Gil:N0} Gil, {SubmarineCount} Subs)";
}

/// <summary>
/// Represents a planned stock action for a specific mannequin slot.
/// </summary>
public class StockPlan
{
    public int MannequinIndex { get; set; }      // 0-3 (which mannequin)
    public int SlotIndex { get; set; }           // 0-9 (which slot on the mannequin)
    public string SlotName { get; set; } = "";   // Human-readable slot name
    public SubmarineCharacter Character { get; set; } = null!;
    public uint TargetPrice { get; set; }        // Gil - offset
    public string? ItemName { get; set; }        // Filled when item is selected
    public bool IsCompleted { get; set; }
    public bool IsBought { get; set; }
    public string? Error { get; set; }
    
    public override string ToString() => 
        $"Puppe {MannequinIndex + 1}, {SlotName}: {Character.Name} → {TargetPrice:N0} Gil";
}

/// <summary>
/// Configuration for the stock operation.
/// </summary>
public class StockConfig
{
    public uint GilOffset { get; set; } = 1000;           // Minimum Gil kept on the character
    public uint TravelReserve { get; set; } = 1000;       // Extra buffer for teleport costs
    public int MannequinCount { get; set; } = 4;          // Number of mannequins
    public int ItemsPerMannequin { get; set; } = 10;      // Max items to stock per mannequin (1-10)
}

/// <summary>
/// Slot definitions in order.
/// </summary>
public static class SlotDefinitions
{
    public static readonly string[] SlotNames = new[]
    {
        "Waffe",           // 0: Main Hand
        "Kopf",            // 1: Head
        "Brust",           // 2: Body
        "Handschuhe",      // 3: Hands
        "Hose",            // 4: Legs
        "Schuhe",          // 5: Feet
        "Off Hand",        // 6: Off Hand
        "Ohrringe",        // 7: Ears
        "Halskette",       // 8: Neck
        "Handgelenke"      // 9: Wrists
    };
    
    public static string GetSlotName(int index) => 
        index >= 0 && index < SlotNames.Length ? SlotNames[index] : $"Slot {index}";
}

/// <summary>
/// Status of the stock operation.
/// </summary>
public enum StockStatus
{
    Idle,
    Scanning,
    Planning,
    Stocking,
    Completed,
    Error,
    Cancelled
}