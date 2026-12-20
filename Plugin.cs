using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using EmpireManager.Services;
using EmpireManager.UI;

namespace EmpireManager;

/// <summary>
/// Main plugin entry point for EmpireManager.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    /// <summary>The saved configuration; set up before any UI is created.</summary>
    public static EmpireConfiguration Config { get; private set; } = null!;

    /// <summary>The plugin interface, used by the UI helpers.</summary>
    public static IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    /// <summary>Loads plugin images (icon in the sidebar).</summary>
    public static ITextureProvider TextureProvider { get; private set; } = null!;

    /// <summary>The Dalamud log, used by the UI helpers.</summary>
    public static IPluginLog Log { get; private set; } = null!;

    public string Name => "Empire Manager";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly WindowSystem _windowSystem = new("EmpireManager");
    private readonly StockWindow _stockWindow;
    private readonly ICommandManager _commands;

    // Services
    private readonly AutoRetainerService _autoRetainerService;
    private readonly LifestreamService _lifestreamService;
    private readonly MannequinService _mannequinService;
    private readonly CharacterSwitchService _characterSwitchService;
    private readonly PreparationService _preparationService;
    private readonly StockingService _stockingService;
    private readonly BuyItemsService _buyItemsService;
    private readonly WorkflowService _workflowService;
    private readonly SelfTestService _selfTestService;
    private readonly ShopAnalyzerService _shopAnalyzerService;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IPluginLog log,
        IGameGui gameGui,
        ICommandManager commands,
        IDataManager dataManager,
        IObjectTable objectTable,
        ITargetManager targetManager,
        IFramework framework,
        IGameInventory gameInventory,
        ITextureProvider textureProvider,
        IClientState clientState,
        ICondition condition)
    {
        _pluginInterface = pluginInterface;
        PluginInterface = pluginInterface;
        TextureProvider = textureProvider;
        Log = log;

        Config = pluginInterface.GetPluginConfig() as EmpireConfiguration ?? new EmpireConfiguration();

        // Initialize services
        _autoRetainerService = new AutoRetainerService(log, pluginInterface, commands);
        _lifestreamService = new LifestreamService(log, pluginInterface);
        _mannequinService = new MannequinService(log, gameGui, objectTable, targetManager, framework, pluginInterface);
        _characterSwitchService = new CharacterSwitchService(_autoRetainerService, _lifestreamService, objectTable, clientState, framework, condition);
        _preparationService = new PreparationService(log, _autoRetainerService, _characterSwitchService, objectTable, clientState, framework, dataManager, condition, pluginInterface);
        _buyItemsService = new BuyItemsService(log, _characterSwitchService, _autoRetainerService, _lifestreamService, _mannequinService, objectTable, clientState, framework, condition);
        _selfTestService = new SelfTestService(log, pluginInterface, _autoRetainerService, _lifestreamService, _mannequinService, _preparationService, _buyItemsService, objectTable, clientState, condition, framework);
        _shopAnalyzerService = new ShopAnalyzerService(_mannequinService, log);
        var inventoryScan = new InventoryScanService(gameInventory, dataManager, log);
        _stockingService = new StockingService(_autoRetainerService, inventoryScan, _mannequinService, log);
        _workflowService = new WorkflowService(log, _preparationService, _stockingService, _buyItemsService, _characterSwitchService, _autoRetainerService);

        // Initialize UI
        _stockWindow = new StockWindow(_autoRetainerService, _mannequinService, _preparationService, _stockingService, _buyItemsService, _selfTestService, _shopAnalyzerService, _workflowService);
        _windowSystem.AddWindow(_stockWindow);

        // Register UI draw and config
        _pluginInterface.UiBuilder.Draw += DrawUi;
        _pluginInterface.UiBuilder.OpenConfigUi += ToggleWindow;

        // Register commands
        _commands = commands;
        _commands.AddHandler("/empire", new CommandInfo((_, _) => ToggleWindow())
        {
            HelpMessage = "Opens the Empire Manager window",
            ShowInHelp = true
        });
        _commands.AddHandler("/em", new CommandInfo((_, _) => ToggleWindow())
        {
            HelpMessage = "Opens the Empire Manager window (alias)",
            ShowInHelp = true
        });

        log.Information("EmpireManager plugin loaded. Use /empire or /em to open.");
    }

    /// <summary>Saves the configuration, logging instead of throwing when the write fails.</summary>
    public static void SaveConfiguration()
    {
        try
        {
            Config.Save();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save the plugin configuration");
        }
    }

    private void DrawUi() => _windowSystem.Draw();

    private void ToggleWindow() => _stockWindow.Toggle();

    public void Dispose()
    {
        SaveConfiguration();
        _selfTestService.Dispose();
        _shopAnalyzerService.Dispose();
        _workflowService.Dispose();
        _buyItemsService.Dispose();
        _preparationService.Dispose();
        _pluginInterface.UiBuilder.Draw -= DrawUi;
        _pluginInterface.UiBuilder.OpenConfigUi -= ToggleWindow;
        _windowSystem.RemoveAllWindows();
        _commands.RemoveHandler("/empire");
        _commands.RemoveHandler("/em");
    }
}
