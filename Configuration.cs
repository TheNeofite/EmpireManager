using System.Numerics;
using Dalamud.Configuration;
using EmpireManager.Models;

namespace EmpireManager;

/// <summary>
/// Everything the plugin remembers between sessions: the stock settings and the look of the UI.
/// </summary>
public sealed class EmpireConfiguration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Settings of the stocking step (step 1).</summary>
    public StockConfig Stock { get; set; } = new();

    /// <summary>Whether the light palette is used.</summary>
    public bool LightMode { get; set; }

    /// <summary>The accent colour of the interface.</summary>
    public Vector4 AccentColor { get; set; } = new(76f / 255f, 154f / 255f, 1f, 1f);

    /// <summary>Characters excluded from the stock step ("Name@World").</summary>
    public List<string> StockExcludedCharacters { get; set; } = new();

    /// <summary>Characters excluded from the buy step ("Name@World").</summary>
    public List<string> BuyExcludedCharacters { get; set; } = new();

    /// <summary>Whether step 1 returns to the main character after the last submarine character.</summary>
    public bool ReturnToMainAfterPreparation { get; set; } = true;

    /// <summary>
    /// The main character as "Name@World". Excluded from the submarine/mannequin lists and the
    /// target of "Relog back to main". Empty means no main character is configured.
    /// </summary>
    public string MainCharacter { get; set; } = "";

    /// <summary>Character names the preparation step skips (e.g. they already sell at a retainer).</summary>
    public List<string> PreparationExcludedCharacters { get; set; } = new();

    /// <summary>Whether the workflow (General page) runs step 1 - Preparation.</summary>
    public bool WorkflowRunPreparation { get; set; } = true;

    /// <summary>Whether the workflow (General page) runs step 2 - Stock Items.</summary>
    public bool WorkflowRunStock { get; set; } = true;

    /// <summary>Whether the workflow (General page) runs step 3 - Buy Items.</summary>
    public bool WorkflowRunBuy { get; set; } = true;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
