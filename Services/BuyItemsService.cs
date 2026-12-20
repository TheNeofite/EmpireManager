using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using EmpireManager.Models;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace EmpireManager.Services;

/// <summary>
/// Runs the buy step (step 3): for every character in the stock plan it logs in, travels to the
/// apartment, buys that character's item from its mannequin and returns to the FC house.
/// </summary>
/// <remarks>
/// The purchase uses only verified game UI APIs: the mannequin interaction, the MerchantShop
/// row checkbox's own ButtonClick event (inner-button param, traced), the addon's checked
/// state / "Grand Total" line as verification, the Purchase button (param 26) and the
/// SelectYesno Yes button's own registered event. The live Gil is read through
/// <c>InventoryManager.GetGil()</c> and every purchase is checked against the planned price
/// and the configured offset before it is confirmed.
/// </remarks>
public class BuyItemsService : IDisposable
{
    private const int TravelTimeoutMs = 5 * 60 * 1000;
    private const int PurchaseTimeoutMs = 15 * 1000;

    private readonly IPluginLog _log;
    private readonly CharacterSwitchService _characterSwitch;
    private readonly AutoRetainerService _autoRetainer;
    private readonly LifestreamService _lifestream;
    private readonly MannequinService _mannequins;
    private readonly IObjectTable _objectTable;
    private readonly IClientState _clientState;
    private readonly IFramework _framework;
    private readonly ICondition _condition;

    private CancellationTokenSource? _cts;
    private TaskCompletionSource<bool>? _completion;

    public bool IsRunning { get; private set; }
    public string? CurrentCharacter { get; private set; }
    public int CurrentIndex { get; private set; }
    public int TotalCount { get; private set; }

    public event Action<string>? OnLog;
    public event Action<bool>? OnFinished;

    public BuyItemsService(
        IPluginLog log,
        CharacterSwitchService characterSwitch,
        AutoRetainerService autoRetainer,
        LifestreamService lifestream,
        MannequinService mannequins,
        IObjectTable objectTable,
        IClientState clientState,
        IFramework framework,
        ICondition condition)
    {
        _log = log;
        _characterSwitch = characterSwitch;
        _autoRetainer = autoRetainer;
        _lifestream = lifestream;
        _mannequins = mannequins;
        _objectTable = objectTable;
        _clientState = clientState;
        _framework = framework;
        _condition = condition;
    }

    /// <summary>Starts buying the pending plan entries in the background.</summary>
    public void Start(IReadOnlyList<StockPlan> plans) => _ = StartAsync(plans);

    /// <summary>
    /// Starts buying the pending plan entries and returns a task that completes with true when
    /// every pending item was bought.
    /// </summary>
    public Task<bool> StartAsync(IReadOnlyList<StockPlan> plans)
    {
        if (IsRunning)
        {
            Log("Buying is already running.");
            return Task.FromResult(false);
        }

        var pending = plans
            .Where(p => !p.IsBought && !IsBuyExcluded(p.Character))
            .ToList();
        if (pending.Count == 0)
        {
            Log("No pending items to buy (all bought or excluded).");
            return Task.FromResult(false);
        }

        var excluded = plans
            .Where(p => !p.IsBought && IsBuyExcluded(p.Character))
            .Select(p => $"{p.Character.Name}@{p.Character.World}")
            .Distinct()
            .ToList();
        if (excluded.Count > 0)
            Log($"Skipping excluded characters: {string.Join(", ", excluded)}");

        var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        _completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunAsync(pending, cts);
        return _completion.Task;
    }

    public void Stop()
    {
        if (!IsRunning)
            return;

        Log("Stopping buying...");
        _cts?.Cancel();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task RunAsync(List<StockPlan> pending, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var success = false;
        try
        {
            // One login per character: group the plan entries, keeping the plan order.
            var groups = pending
                .GroupBy(p => p.Character.CID)
                .Select(g => (Character: g.First().Character, Items: g.ToList()))
                .ToList();

            TotalCount = pending.Count;
            CurrentIndex = 0;
            Log($"Buying {pending.Count} items for {groups.Count} characters...");

            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                CurrentCharacter = group.Character.Name;

                if (!await _characterSwitch.SwitchToAsync(
                        group.Character.Name, group.Character.World, token, Log))
                {
                    foreach (var plan in group.Items)
                        plan.Error = "Character switch failed";
                    continue;
                }

                if (!await TravelAsync("gil", "apartment", token))
                {
                    foreach (var plan in group.Items)
                        plan.Error = "Travel to the apartment failed";
                }
                else
                {
                    foreach (var plan in group.Items)
                    {
                        token.ThrowIfCancellationRequested();
                        CurrentIndex++;
                        await BuyItemAsync(plan, token);
                    }
                }

                await TravelAsync("fc", "FC house", token);
            }

            var bought = pending.Count(p => p.IsBought);
            var failed = pending.Count - bought;
            Log($"Buying done: {bought} bought, {failed} not bought.");
            success = failed == 0;

            // The buy step ends on the main character again (same in the workflow).
            if (!token.IsCancellationRequested)
                await ReturnToMainAsync(token);
        }
        catch (OperationCanceledException)
        {
            Log("Buying cancelled.");
        }
        catch (Exception ex)
        {
            Log($"✗ Buying failed: {ex.Message}");
        }
        finally
        {
            CurrentCharacter = null;
            IsRunning = false;
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            cts.Dispose();
            OnFinished?.Invoke(success);
            _completion?.TrySetResult(success);
            _completion = null;
        }
    }

    /// <summary>Buys one planned item from its mannequin after all price/Gil checks.</summary>
    private async Task<bool> BuyItemAsync(StockPlan plan, CancellationToken token)
    {
        var offset = Plugin.Config.Stock.GilOffset;
        Log($"[{CurrentIndex}/{TotalCount}] Mannequin {plan.MannequinIndex + 1}, {plan.SlotName}: " +
            $"'{plan.ItemName ?? "?"}' for {plan.TargetPrice:N0} Gil");

        // Without the stocked item name the shop entry can't be identified safely.
        if (string.IsNullOrEmpty(plan.ItemName))
            return Fail(plan, "No item name in the plan - run the stock step first.");
        if (plan.TargetPrice == 0)
            return Fail(plan, "Target price is 0 - nothing to buy.");

        var gil = await GetGilAsync();
        if (gil < plan.TargetPrice + offset)
        {
            return Fail(plan,
                $"Not enough Gil: has {gil:N0}, needs {plan.TargetPrice:N0} + offset {offset:N0} = {plan.TargetPrice + offset:N0}");
        }
        Log($"Gil check: {gil:N0} - {plan.TargetPrice:N0} = {gil - plan.TargetPrice:N0} left (offset {offset:N0} stays).");

        if (!await _mannequins.OpenMannequinForShoppingAsync(plan.MannequinIndex, token))
            return Fail(plan, "Could not open the mannequin.");

        if (!await _mannequins.IsAddonVisibleAsync("MerchantShop"))
        {
            var entries = await _mannequins.GetSelectStringEntriesAsync();
            Log("Mannequin menu: " + string.Join(" | ", entries.Select((e, i) => $"{i}: {e}")));

            var purchaseIndex = entries.FindIndex(e =>
                e.Contains("purchase", StringComparison.OrdinalIgnoreCase)
                || e.Contains("buy", StringComparison.OrdinalIgnoreCase));
            if (purchaseIndex < 0)
            {
                await _mannequins.CloseMenusAsync();
                return Fail(plan, "No purchase option in the mannequin menu.");
            }

            if (!await _mannequins.SelectStringOptionAsync(purchaseIndex))
            {
                await _mannequins.CloseMenusAsync();
                return Fail(plan, "Could not select the purchase option.");
            }

            if (!await _mannequins.WaitForAddonOpenAsync("MerchantShop", 5000))
            {
                await _mannequins.CloseMenusAsync();
                return Fail(plan, "MerchantShop did not open.");
            }
        }

        // The MerchantShop rows carry the item text; wait until OUR item shows up - the addon
        // also has static labels ("Grand Total", "Purchase"), so "any text" is no readiness signal.
        List<MannequinService.MerchantShopRow> rows = new();
        var rowsStart = Environment.TickCount64;
        while (Environment.TickCount64 - rowsStart < 10_000)
        {
            rows = await _mannequins.GetMerchantShopRowsAsync();
            if (rows.Any(r => r.Text.Contains(plan.ItemName!, StringComparison.OrdinalIgnoreCase)))
                break;
            await Task.Delay(250, token);
        }

        Log("MerchantShop rows: " + (rows.Count == 0
            ? "(none)"
            : string.Join(" ; ", rows.Select(r =>
                $"[{r.Index}] x {r.X:F0} y {r.Y:F0} w {r.Width:F0} h {r.Height:F0} flags {r.Flags} param {r.EventParam}/btn {r.ButtonParam}: {(string.IsNullOrWhiteSpace(r.Text) ? "(no text)" : r.Text)}"))));

        var textNodes = await _mannequins.GetMerchantShopTextNodesAsync();
        Log("MerchantShop texts: " + (textNodes.Count == 0
            ? "(none)"
            : string.Join(" ; ", textNodes.Select(t =>
                $"{(t.Visible ? "vis" : "hid")} x {t.X:F0} y {t.Y:F0}: {t.Text}"))));

        if (rows.Count == 0)
        {
            await CloseShopAndMenusAsync();
            return Fail(plan, "MerchantShop has no item rows.");
        }

        var matches = rows
            .Where(r => r.Text.Contains(plan.ItemName!, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count != 1)
        {
            var values = await _mannequins.GetAddonValuesTextAsync("MerchantShop");
            Log($"MerchantShop values: {values}");
            await CloseShopAndMenusAsync();
            return Fail(plan, matches.Count == 0
                ? $"Item '{plan.ItemName}' not found in the MerchantShop rows."
                : $"{matches.Count} rows match '{plan.ItemName}' - ambiguous, not buying.");
        }

        var row = matches[0];

        // Double check with the live Gil right before the click.
        gil = await GetGilAsync();
        if (gil < plan.TargetPrice + offset)
        {
            await CloseShopAndMenusAsync();
            return Fail(plan, $"Gil changed: has {gil:N0}, buying {plan.TargetPrice:N0} would leave less than the offset {offset:N0}.");
        }

        // Select the row with the checkbox's own ButtonClick event (inner-button param) - the
        // exact event a real click on the row produces. No pre-toggle: the addon toggles the
        // checkbox itself. Then let the addon confirm the selection before Purchase is clicked.
        if (!await _mannequins.SelectMerchantShopItemAsync(row.Index))
        {
            await CloseShopAndMenusAsync();
            return Fail(plan, "Could not select the shop item.");
        }

        await Task.Delay(500, token);

        var afterRows = await _mannequins.GetMerchantShopRowsAsync();
        Log("MerchantShop rows after selection: " + (afterRows.Count == 0
            ? "(none)"
            : string.Join(" ; ", afterRows.Select(r =>
                $"[{r.Index}] flags {r.Flags} param {r.EventParam}/btn {r.ButtonParam}: {(string.IsNullOrWhiteSpace(r.Text) ? "(no text)" : r.Text)}"))));
        Log($"MerchantShop values after selection: {await _mannequins.GetAddonValuesTextAsync("MerchantShop")}");

        // The addon itself is the only truth for the selection: the checked row and the
        // "Grand Total" line. If the row is not checked, nothing was selected and the
        // Purchase button would only produce a 0 gil dialog - stop before clicking it.
        var selection = await _mannequins.GetMerchantShopSelectionAsync(row.Index);
        if (selection == null)
        {
            await CloseShopAndMenusAsync();
            return Fail(plan, "MerchantShop closed before the selection could be verified.");
        }

        Log($"MerchantShop selection: row {row.Index} checked={selection.TargetChecked}, " +
            $"checked rows [{string.Join(", ", selection.CheckedRows)}], total '{selection.TotalText}'");

        if (!selection.TargetChecked)
        {
            // Second signal: the addon's own "Grand Total" line. Hovering previews a price,
            // but the bot never hovers - a total equal to the plan price means the addon
            // really has this item in its purchase list.
            var totalDigits = selection.TotalText.Replace(",", "").Replace(".", "").Replace(" ", "");
            if (!totalDigits.Contains(plan.TargetPrice.ToString(), StringComparison.Ordinal))
            {
                await CloseShopAndMenusAsync();
                return Fail(plan,
                    $"Row {row.Index} was not checked after the click (total '{selection.TotalText}') - " +
                    "not clicking Purchase.");
            }

            Log($"Row {row.Index} is not checked but the total '{selection.TotalText}' matches the " +
                $"price - continuing with the Purchase button.");
        }

        if (!await _mannequins.ClickMerchantShopPurchaseAsync())
        {
            await CloseShopAndMenusAsync();
            return Fail(plan, "Could not click the Purchase button.");
        }

        var bought = await WaitForPurchaseAsync(plan, gil, token);

        await CloseShopAndMenusAsync();

        if (!bought)
            return Fail(plan, "Purchase was not verified - stopping on this item.");

        plan.IsBought = true;
        plan.Error = null;
        Log($"✓ Bought '{plan.ItemName}' for {plan.TargetPrice:N0} Gil.");
        return true;
    }

    /// <summary>
    /// Waits for the purchase outcome: a SelectYesno confirmation (confirmed only when its
    /// prompt contains the price) followed by a Gil decrease of exactly the price.
    /// </summary>
    private async Task<bool> WaitForPurchaseAsync(StockPlan plan, uint gilBefore, CancellationToken token)
    {
        var price = plan.TargetPrice;
        var start = Environment.TickCount64;
        var confirmed = false;
        long shopClosedSince = 0;

        while (Environment.TickCount64 - start < PurchaseTimeoutMs)
        {
            token.ThrowIfCancellationRequested();

            var gil = await GetGilAsync();
            if (gil < gilBefore)
            {
                var spent = gilBefore - gil;
                if (spent == price)
                {
                    Log($"Purchase verified: Gil {gilBefore:N0} -> {gil:N0} (-{spent:N0}).");
                    return true;
                }

                Log($"✗ Gil changed by {spent:N0} instead of {price:N0} - not retrying.");
                return false;
            }

            if (!confirmed && await _mannequins.IsAddonVisibleAsync("SelectYesno"))
            {
                confirmed = true;
                if (!await _mannequins.ConfirmSelectYesnoAsync(price))
                    return false;
                Log("Confirmed the purchase dialog, waiting for the Gil change...");
                start = Environment.TickCount64;
                shopClosedSince = 0;
            }
            else if (!await _mannequins.IsAddonVisibleAsync("MerchantShop"))
            {
                // Give the game a moment to open a dialog or apply the Gil change.
                shopClosedSince = shopClosedSince == 0 ? Environment.TickCount64 : shopClosedSince;
                if (Environment.TickCount64 - shopClosedSince > 3000)
                {
                    Log("✗ MerchantShop closed but no Gil was spent - purchase failed.");
                    return false;
                }
            }
            else
            {
                shopClosedSince = 0;
            }

            await Task.Delay(250, token);
        }

        Log("✗ Timeout waiting for the purchase to complete.");
        return false;
    }

    /// <summary>Switches back to the configured main character after the buy step.</summary>
    private async Task ReturnToMainAsync(CancellationToken token)
    {
        var main = _autoRetainer.FindMainCharacter();
        if (main == null)
        {
            Log("No main character selected - staying on the current character.");
            return;
        }

        Log($"Returning to main character {main.Name}@{main.World}...");
        if (!await _characterSwitch.SwitchToAsync(main.Name, main.World, token, Log))
            Log("✗ Could not switch back to the main character.");
    }

    /// <summary>
    /// Travels with Lifestream ("/li gil" or "/li fc") and waits until the zone is ready.
    /// Used by the buy step and by the workflow (stocking needs the main character at the
    /// apartment mannequins - "/li gil" enters the house on its own, from anywhere).
    /// </summary>
    public async Task<bool> TravelAsync(string alias, string label, CancellationToken token)
    {
        // "/li gil" while already inside the apartment would teleport again unnecessarily:
        // the mannequins are only present in the apartment, so their presence means "arrived".
        if (alias == "gil" && await _mannequins.GetMannequinCountAsync() > 0)
        {
            Log($"Already at the {label} - no travel needed.");
            return true;
        }

        if (!await _characterSwitch.WaitUntilIdleAsync(60_000, token))
        {
            Log("✗ Lifestream/AutoRetainer stayed busy - cannot travel.");
            return false;
        }

        Log($"Travelling to the {label} (/li {alias})...");
        await OnMainThreadAsync(() => _lifestream.ExecuteCommand(alias));

        var started = await WaitUntilAsync(
            () => _lifestream.IsBusy() || !_clientState.IsLoggedIn, 10_000, token);
        if (started)
        {
            if (!await WaitUntilAsync(() => !_lifestream.IsBusy(), TravelTimeoutMs, token))
            {
                Log($"✗ Timeout waiting for Lifestream to reach the {label}.");
                return false;
            }
        }
        else
        {
            Log("Lifestream did not start - checking whether we are already there.");
        }

        if (!await WaitUntilAsync(
                () => _clientState.IsLoggedIn && _objectTable.LocalPlayer != null
                      && !_condition[ConditionFlag.BetweenAreas],
                60_000, token))
        {
            Log($"✗ The {label} did not load.");
            return false;
        }

        // Let the zone settle after the loading screen before any interaction.
        await Task.Delay(3000, token);

        // "Lifestream did not start" or a wrong destination must not be mistaken for arrival:
        // the apartment is the only place with mannequin objects.
        if (alias == "gil" && await _mannequins.GetMannequinCountAsync() == 0)
        {
            Log($"✗ No mannequins in this zone - not at the {label}.");
            return false;
        }

        Log($"Arrived at the {label}.");
        return true;
    }

    private async Task CloseShopAndMenusAsync()
    {
        // Unconfirmed dialogs are closed without confirming - nothing was bought yet.
        await _mannequins.CloseAddonAsync("SelectYesno");
        await _mannequins.CloseShopAsync();
        await _mannequins.CloseMenusAsync();
    }

    private static bool IsBuyExcluded(SubmarineCharacter character)
        => CharacterFilter.IsExcluded(character, Plugin.Config.BuyExcludedCharacters ?? new List<string>());

    private bool Fail(StockPlan plan, string message)
    {
        plan.Error = message;
        Log($"✗ {message}");
        return false;
    }

    /// <summary>Reads the live Gil of the logged-in character.</summary>
    private async Task<uint> GetGilAsync()
        => await OnMainThreadAsync(() =>
        {
            unsafe
            {
                var inventoryManager = InventoryManager.Instance();
                return inventoryManager == null ? 0u : inventoryManager->GetGil();
            }
        });

    private async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs, CancellationToken token)
    {
        var start = Environment.TickCount64;
        while (Environment.TickCount64 - start < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            if (await OnMainThreadAsync(condition))
                return true;
            await Task.Delay(500, token);
        }
        return false;
    }

    private Task<T> OnMainThreadAsync<T>(Func<T> func)
        => _framework.IsInFrameworkUpdateThread ? Task.FromResult(func()) : _framework.RunOnFrameworkThread(func);

    private Task OnMainThreadAsync(Action action)
    {
        if (_framework.IsInFrameworkUpdateThread)
        {
            action();
            return Task.CompletedTask;
        }
        return _framework.RunOnFrameworkThread(action);
    }

    private void Log(string message)
    {
        _log.Information($"[Buy] {message}");
        OnLog?.Invoke(message);
    }
}
