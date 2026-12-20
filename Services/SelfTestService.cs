using System.IO;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using EmpireManager.Models;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace EmpireManager.Services;

/// <summary>Outcome of one dry-run check.</summary>
public enum SelfTestStatus
{
    Passed,
    Warning,
    Failed,
    Info,
    Skipped,
}

/// <summary>One line of the dry run: area, tested function, status and details.</summary>
public sealed record SelfTestResult(string Area, string Test, SelfTestStatus Status, string Message)
{
    public string Symbol => Status switch
    {
        SelfTestStatus.Passed => "✓",
        SelfTestStatus.Warning => "!",
        SelfTestStatus.Failed => "✗",
        SelfTestStatus.Skipped => "–",
        _ => "•",
    };

    public override string ToString() => $"[{Area}] {Test}: {Message}";
}

/// <summary>
/// Read-only self test ("dry run") of all plugin functions: game state, plugin IPC, AutoRetainer
/// data, exclusion filters, mannequin objects, open addons and the current plan. Nothing is
/// clicked, bought, sold, switched or teleported - it only reads and reports.
/// </summary>
public class SelfTestService : IDisposable
{
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly AutoRetainerService _autoRetainer;
    private readonly LifestreamService _lifestream;
    private readonly MannequinService _mannequins;
    private readonly PreparationService _preparation;
    private readonly BuyItemsService _buy;
    private readonly IObjectTable _objectTable;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IFramework _framework;

    private readonly List<SelfTestResult> _results = new();
    private readonly object _resultsLock = new();
    private CancellationTokenSource? _cts;

    public bool IsRunning { get; private set; }

    public event Action<string>? OnLog;

    public SelfTestService(
        IPluginLog log,
        IDalamudPluginInterface pluginInterface,
        AutoRetainerService autoRetainer,
        LifestreamService lifestream,
        MannequinService mannequins,
        PreparationService preparation,
        BuyItemsService buy,
        IObjectTable objectTable,
        IClientState clientState,
        ICondition condition,
        IFramework framework)
    {
        _log = log;
        _pluginInterface = pluginInterface;
        _autoRetainer = autoRetainer;
        _lifestream = lifestream;
        _mannequins = mannequins;
        _preparation = preparation;
        _buy = buy;
        _objectTable = objectTable;
        _clientState = clientState;
        _condition = condition;
        _framework = framework;
    }

    /// <summary>A snapshot of the results collected so far.</summary>
    public List<SelfTestResult> GetResults()
    {
        lock (_resultsLock)
            return _results.ToList();
    }

    public void ClearResults()
    {
        lock (_resultsLock)
            _results.Clear();
    }

    /// <summary>Runs every check once in the background (read-only).</summary>
    public void Start(IReadOnlyList<StockPlan> plans)
    {
        if (IsRunning)
        {
            Log("Dry run is already running.");
            return;
        }

        ClearResults();
        var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        _ = RunAsync(plans.ToList(), cts);
    }

    public void Stop()
    {
        if (!IsRunning)
            return;

        Log("Stopping dry run...");
        _cts?.Cancel();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task RunAsync(List<StockPlan> plans, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var success = false;
        try
        {
            Log("Dry run started - read-only, nothing is clicked or changed.");

            await CheckConfigAsync(token);
            await CheckGameAsync(token);
            await CheckPluginsAsync(token);
            await CheckAutoRetainerAsync(token);
            await CheckFiltersAsync(token);
            await CheckMannequinsAsync(token);
            await CheckOpenAddonsAsync(token);
            await CheckPlanAsync(plans, token);
            await CheckServicesAsync(token);
            await CheckFilesAsync(token);

            token.ThrowIfCancellationRequested();
            var results = GetResults();
            var failed = results.Count(r => r.Status == SelfTestStatus.Failed);
            var warnings = results.Count(r => r.Status == SelfTestStatus.Warning);
            success = failed == 0;
            Log($"Dry run finished: {results.Count} checks, {failed} failed, {warnings} warnings.");
        }
        catch (OperationCanceledException)
        {
            Log("Dry run cancelled.");
        }
        catch (Exception ex)
        {
            Report("Dry run", "Exception", SelfTestStatus.Failed, ex.Message);
            Log($"✗ Dry run failed: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            cts.Dispose();

            if (!success)
                Log("Dry run did not pass - see the results above.");
        }
    }

    private async Task CheckConfigAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var config = Plugin.Config;
        Report("Config", "Loaded", SelfTestStatus.Passed,
            $"v{config.Version}, main '{config.MainCharacter}', " +
            $"{config.PreparationExcludedCharacters?.Count ?? 0} prep / " +
            $"{config.StockExcludedCharacters?.Count ?? 0} stock / " +
            $"{config.BuyExcludedCharacters?.Count ?? 0} buy exclusions");
        await Task.CompletedTask;
    }

    private async Task CheckGameAsync(CancellationToken token)
    {
        var state = await OnMainThreadAsync(() => (
            LoggedIn: _clientState.IsLoggedIn,
            PlayerName: _objectTable.LocalPlayer?.Name.TextValue,
            Territory: _clientState.TerritoryType,
            BetweenAreas: _condition[ConditionFlag.BetweenAreas],
            Gil: ReadGil()));

        token.ThrowIfCancellationRequested();

        Report("Game", "Logged in",
            state.LoggedIn && state.PlayerName != null ? SelfTestStatus.Passed : SelfTestStatus.Failed,
            state.PlayerName ?? "no local player");
        Report("Game", "Territory", SelfTestStatus.Info, state.Territory.ToString());
        Report("Game", "Between areas",
            state.BetweenAreas ? SelfTestStatus.Warning : SelfTestStatus.Passed,
            state.BetweenAreas ? "still loading" : "ready");
        Report("Game", "Gil readable",
            state.Gil != null ? SelfTestStatus.Passed : SelfTestStatus.Failed,
            state.Gil != null ? $"{state.Gil.Value:N0} Gil" : "InventoryManager is null");
    }

    private async Task CheckPluginsAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var ar = _autoRetainer.IsLoaded;
        var li = IsPluginLoaded("Lifestream");
        var nav = IsPluginLoaded("vnavmesh");

        Report("Plugins", "AutoRetainer",
            ar ? SelfTestStatus.Passed : SelfTestStatus.Failed,
            ar ? "loaded" : "not loaded - character switching is unavailable");
        Report("Plugins", "Lifestream",
            li ? SelfTestStatus.Passed : SelfTestStatus.Warning,
            li ? "loaded" : "not loaded - no travel and no relog fallback");
        Report("Plugins", "vnavmesh",
            nav ? SelfTestStatus.Passed : SelfTestStatus.Warning,
            nav ? "loaded" : "not loaded - walking to vendor/mannequin is skipped");

        await Task.CompletedTask;
    }

    private async Task CheckAutoRetainerAsync(CancellationToken token)
    {
        var state = await OnMainThreadAsync(() => (
            ArBusy: _autoRetainer.IsBusy(),
            LiBusy: _lifestream.IsBusy(),
            MultiMode: _autoRetainer.GetMultiModeStatus(),
            NpcSell: _autoRetainer.GetNpcSellEnabled(),
            CanAutoLogin: _autoRetainer.CanAutoLogin()));

        token.ThrowIfCancellationRequested();

        Report("AutoRetainer", "Idle",
            state.ArBusy ? SelfTestStatus.Warning : SelfTestStatus.Passed,
            state.ArBusy ? "busy - wait before starting a run" : "not busy");
        Report("Lifestream", "Idle",
            state.LiBusy ? SelfTestStatus.Warning : SelfTestStatus.Passed,
            state.LiBusy ? "busy" : "not busy");
        Report("AutoRetainer", "MultiMode",
            state.MultiMode ? SelfTestStatus.Warning : SelfTestStatus.Passed,
            state.MultiMode ? "enabled - the preparation is blocked" : "disabled");
        Report("AutoRetainer", "NPC sale option",
            state.NpcSell == true ? SelfTestStatus.Passed : SelfTestStatus.Warning,
            state.NpcSell == true ? "enabled"
                : state.NpcSell == false ? "disabled - the preparation is blocked"
                : "not readable");
        Report("AutoRetainer", "Title screen relog", SelfTestStatus.Info,
            state.CanAutoLogin ? "available (at the title screen)" : "not available (normal in game - '/ays relog' is used)");

        var (all, subs, main) = await OnMainThreadAsync(() => (
            _autoRetainer.GetAllCharacters(),
            _autoRetainer.GetSubmarineCharacters(),
            _autoRetainer.FindMainCharacter()));

        Report("AutoRetainer", "Characters",
            all.Count > 0 ? SelfTestStatus.Passed : SelfTestStatus.Failed,
            $"{all.Count} known, {subs.Count} with submarines");
        Report("AutoRetainer", "Main character",
            main != null ? SelfTestStatus.Passed
                : string.IsNullOrWhiteSpace(Plugin.Config.MainCharacter) ? SelfTestStatus.Info
                : SelfTestStatus.Warning,
            main != null ? $"{main.Name}@{main.World}"
                : string.IsNullOrWhiteSpace(Plugin.Config.MainCharacter)
                    ? "none selected - no character is excluded and 'Relog back to main' is disabled"
                    : $"'{Plugin.Config.MainCharacter}' not found in AutoRetainer data");
    }

    private async Task CheckFiltersAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var matching = CharacterFilter.Matches("Test", "World", "test@world")
                       && !CharacterFilter.Matches("Test", "Other", "test@world")
                       && CharacterFilter.Matches("Test", "Other", "test");
        Report("Filters", "Name@World matching",
            matching ? SelfTestStatus.Passed : SelfTestStatus.Failed,
            "case-insensitive Name@World, plain name matches every world");

        var characters = await OnMainThreadAsync(() => _autoRetainer.GetAllCharacters());
        CheckExclusionList("Preparation", Plugin.Config.PreparationExcludedCharacters, characters);
        CheckExclusionList("Stock", Plugin.Config.StockExcludedCharacters, characters);
        CheckExclusionList("Buy", Plugin.Config.BuyExcludedCharacters, characters);

        await Task.CompletedTask;
    }

    private void CheckExclusionList(string name, List<string>? entries, List<SubmarineCharacter> characters)
    {
        entries ??= new List<string>();
        if (entries.Count == 0)
        {
            Report("Filters", $"{name} exclusions", SelfTestStatus.Info, "empty");
            return;
        }

        var unresolved = entries
            .Where(entry => !characters.Any(c => CharacterFilter.Matches(c.Name, c.World, entry)))
            .ToList();
        Report("Filters", $"{name} exclusions",
            unresolved.Count == 0 ? SelfTestStatus.Passed : SelfTestStatus.Warning,
            unresolved.Count == 0
                ? $"{entries.Count} entries, all match a character"
                : $"{entries.Count} entries, unresolved: {string.Join(", ", unresolved)}");
    }

    private async Task CheckMannequinsAsync(CancellationToken token)
    {
        var names = await _mannequins.GetMannequinNamesAsync();
        token.ThrowIfCancellationRequested();

        Report("Mannequin", "Objects in zone",
            names.Count > 0 ? SelfTestStatus.Passed : SelfTestStatus.Info,
            names.Count > 0
                ? $"{names.Count} found: {string.Join(", ", names.Select((n, i) => $"{i}: {n}"))}"
                : "none - be in the apartment to test the mannequin flow");
    }

    private async Task CheckOpenAddonsAsync(CancellationToken token)
    {
        foreach (var addon in new[]
                 {
                     "SelectString", "MerchantSetting", "MerchantEquipSelect", "RetainerSell",
                     "MerchantShop", "SelectYesno",
                 })
        {
            token.ThrowIfCancellationRequested();
            var open = await _mannequins.IsAddonVisibleAsync(addon);
            Report("UI", addon, open ? SelfTestStatus.Info : SelfTestStatus.Skipped,
                open ? "open" : "not open");
        }

        if (await _mannequins.IsAddonVisibleAsync("SelectString"))
        {
            var entries = await _mannequins.GetSelectStringEntriesAsync();
            Report("UI", "SelectString reader", SelfTestStatus.Passed,
                string.Join(" | ", entries.Select((e, i) => $"{i}: {e}")));
        }

        if (await _mannequins.IsAddonVisibleAsync("MerchantShop"))
        {
            var rows = await _mannequins.GetMerchantShopRowsAsync();
            Report("UI", "MerchantShop reader", SelfTestStatus.Passed,
                rows.Count == 0
                    ? "(no rows)"
                    : string.Join(" ; ", rows.Select(r =>
                        $"[{r.Index}] x {r.X:F0} y {r.Y:F0} w {r.Width:F0} h {r.Height:F0} flags {r.Flags} param {r.EventParam}/btn {r.ButtonParam}: {(string.IsNullOrWhiteSpace(r.Text) ? "(no text)" : r.Text)}")));

            var textNodes = await _mannequins.GetMerchantShopTextNodesAsync();
            Report("UI", "MerchantShop texts", SelfTestStatus.Info,
                textNodes.Count == 0
                    ? "(none)"
                    : string.Join(" ; ", textNodes.Select(t =>
                        $"{(t.Visible ? "vis" : "hid")} x {t.X:F0} y {t.Y:F0}: {t.Text}")));
        }
    }

    private async Task CheckPlanAsync(List<StockPlan> plans, CancellationToken token)
    {
        var offset = Plugin.Config.Stock.GilOffset;
        var characters = await OnMainThreadAsync(() => _autoRetainer.GetAllCharacters());
        var mannequinCount = (await _mannequins.GetMannequinNamesAsync()).Count;

        if (plans.Count == 0)
        {
            Report("Plan", "Entries", SelfTestStatus.Info, "empty - create a plan on Stock Items first");
            return;
        }

        var ready = 0;
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            var issues = new List<string>();

            if (string.IsNullOrEmpty(plan.ItemName))
                issues.Add("no item name (stock step not run)");
            if (plan.TargetPrice == 0)
                issues.Add("target price 0");
            if (plan.IsBought)
                issues.Add("already bought");
            if (CharacterFilter.IsExcluded(plan.Character, Plugin.Config.BuyExcludedCharacters ?? new List<string>()))
                issues.Add("buy-excluded");

            var character = characters.FirstOrDefault(c => c.CID == plan.Character.CID);
            if (character == null)
            {
                issues.Add("character not in AutoRetainer data");
            }
            else if (plan.TargetPrice + offset > character.Gil)
            {
                issues.Add($"offline Gil {character.Gil:N0} < price {plan.TargetPrice:N0} + offset {offset:N0}");
            }

            if (mannequinCount > 0 && plan.MannequinIndex >= mannequinCount)
                issues.Add($"mannequin index {plan.MannequinIndex} >= {mannequinCount} in this zone");

            if (issues.Count == 0)
                ready++;

            Report("Plan", $"Mannequin {plan.MannequinIndex + 1} {plan.SlotName} '{plan.ItemName ?? "?"}'",
                issues.Count == 0 ? SelfTestStatus.Passed : SelfTestStatus.Warning,
                issues.Count == 0
                    ? $"would buy for {plan.TargetPrice:N0} Gil"
                    : string.Join("; ", issues));
        }

        Report("Plan", "Summary", SelfTestStatus.Info,
            $"{ready}/{plans.Count} entries pass the dry-run checks (Gil values are AutoRetainer's offline data)");
    }

    private async Task CheckServicesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        Report("Services", "Preparation",
            _preparation.IsRunning ? SelfTestStatus.Warning : SelfTestStatus.Passed,
            _preparation.IsRunning ? "running" : "idle");
        Report("Services", "Buy",
            _buy.IsRunning ? SelfTestStatus.Warning : SelfTestStatus.Passed,
            _buy.IsRunning ? "running" : "idle");
        Report("Services", "Relog to main",
            _preparation.IsReturningToMain ? SelfTestStatus.Warning : SelfTestStatus.Passed,
            _preparation.IsReturningToMain ? "switching" : "idle");

        await Task.CompletedTask;
    }

    private async Task CheckFilesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var icon = Path.Combine(
            Plugin.PluginInterface.AssemblyLocation.DirectoryName!, "images", "icon.png");
        Report("Files", "Icon",
            File.Exists(icon) ? SelfTestStatus.Passed : SelfTestStatus.Warning,
            icon);

        var configDir = _pluginInterface.ConfigDirectory.FullName;
        Report("Files", "Config directory",
            Directory.Exists(configDir) ? SelfTestStatus.Passed : SelfTestStatus.Warning,
            configDir);

        await Task.CompletedTask;
    }

    private bool IsPluginLoaded(string internalName)
    {
        try
        {
            return _pluginInterface.InstalledPlugins
                .Any(p => p.InternalName == internalName && p.IsLoaded);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Reads the local player's Gil - main thread only.</summary>
    private static unsafe uint? ReadGil()
    {
        var inventoryManager = InventoryManager.Instance();
        return inventoryManager == null ? null : inventoryManager->GetGil();
    }

    private void Report(string area, string test, SelfTestStatus status, string message)
    {
        var result = new SelfTestResult(area, test, status, message);
        lock (_resultsLock)
            _results.Add(result);
        Log($"{result.Symbol} {result}");
    }

    private Task<T> OnMainThreadAsync<T>(Func<T> func)
        => _framework.IsInFrameworkUpdateThread ? Task.FromResult(func()) : _framework.RunOnFrameworkThread(func);

    private void Log(string message)
    {
        _log.Information($"[DryRun] {message}");
        OnLog?.Invoke(message);
    }
}
