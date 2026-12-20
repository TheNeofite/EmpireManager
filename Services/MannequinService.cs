using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using EmpireManager.Models;

namespace EmpireManager.Services;

/// <summary>
/// Service to interact with mannequin addons for stocking items.
/// All native game/UI access runs on the Dalamud framework (main) thread.
/// </summary>
public class MannequinService
{
    // All stages verified against DDT automation logs (Puppe 1 / Puppe 2, 16.12.2026):
    // 1) SelectString option 0 ("Select gear to sell.") -> opens MerchantSetting
    // 2) MerchantSetting ButtonClick (param = visible slot position + 1) -> opens MerchantEquipSelect
    // 3) MerchantEquipSelect List.DispatchItemEvent(0, ListItemClick) -> opens RetainerSell
    // 4) RetainerSell.AskingPrice.InnerSetValue(price, triggerCallback: true, false) -> ValueUpdate
    // 5) RetainerSell ButtonClick param 21 -> confirms sale and closes RetainerSell
    private const int RetainerSellConfirmParam = 21;
    private const int MerchantSettingCloseParam = 14;

    // Verified in AutomationLog_20261216_212453 (manual mannequin purchase, 21:24:02):
    // the Purchase button of MerchantShop (Node[63]) sends ButtonClick with eventParam 26.
    private const int MerchantShopPurchaseParam = 26;
    private const float MannequinInteractDistance = 2.5f;

    private readonly IPluginLog _log;
    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objectTable;
    private readonly ITargetManager _targetManager;
    private readonly IFramework _framework;
    private readonly IDalamudPluginInterface _pluginInterface;

    // Current state
    private bool _isStockingInProgress;

    // Mannequin index whose MerchantSetting window is currently open (kept open between slots).
    private int? _openMerchantSettingMannequin;

    public event Action<string>? OnLog;

    public MannequinService(
        IPluginLog log,
        IGameGui gameGui,
        IObjectTable objectTable,
        ITargetManager targetManager,
        IFramework framework,
        IDalamudPluginInterface pluginInterface)
    {
        _log = log;
        _gameGui = gameGui;
        _objectTable = objectTable;
        _targetManager = targetManager;
        _framework = framework;
        _pluginInterface = pluginInterface;
    }

    private void Log(string message)
    {
        _log.Information(message);
        OnLog?.Invoke(message);
    }

    /// <summary>
    /// Executes all main-thread (FFXIV/UI) work on the Dalamud framework thread.
    /// </summary>
    private Task<T> RunOnMainThreadAsync<T>(Func<T> func)
    {
        if (_framework.IsInFrameworkUpdateThread)
            return Task.FromResult(func());

        return _framework.RunOnFrameworkThread(func);
    }

    private Task RunOnMainThreadAsync(Action action)
    {
        if (_framework.IsInFrameworkUpdateThread)
        {
            action();
            return Task.CompletedTask;
        }

        return _framework.RunOnFrameworkThread(action);
    }

    /// <summary>
    /// Stocks a single item on a mannequin.
    /// </summary>
    public async Task<bool> StockItemAsync(StockPlan plan, CancellationToken token = default)
    {
        if (_isStockingInProgress)
        {
            Log("Already stocking an item, please wait...");
            return false;
        }

        _isStockingInProgress = true;

        try
        {
            Log($"Starting stock: {plan}");
            token.ThrowIfCancellationRequested();

            var settingOpen = await IsAddonVisibleAndReadyAsync("MerchantSetting");
            if (settingOpen && _openMerchantSettingMannequin == plan.MannequinIndex)
            {
                Log($"MerchantSetting is already open for mannequin {plan.MannequinIndex + 1}; continuing with slot {plan.SlotIndex} ({plan.SlotName}).");
            }
            else
            {
                if (settingOpen)
                {
                    Log("MerchantSetting is open for a different mannequin; closing it before switching...");
                    await CloseMenusAsync();
                }

                // Stage 1a: interact with the mannequin (main thread only, waits for SelectString)
                Log("Stage 1: interacting with mannequin...");
                if (!await InteractWithMannequinAsync(plan.MannequinIndex, token: token))
                {
                    plan.Error = "Mannequin interaction failed";
                    Log("Stage 1 failed: could not interact with mannequin");
                    return false;
                }

                // Stage 1b: select option 0 ("Select gear to sell.") - exactly one dispatch, no retries
                Log("Stage 1: selecting 'Select gear to sell.' (index 0)...");
                if (!await ClickSelectStringOptionAsync(0))
                {
                    plan.Error = "SelectString option failed";
                    Log("Stage 1 failed: could not dispatch SelectString option 0");
                    return false;
                }

                // Stage 1c: verified trace: option 0 opens MerchantSetting (NOT MerchantEquipSelect)
                if (!await WaitForAddonAsync("MerchantSetting", 5000, token))
                {
                    plan.Error = "MerchantSetting did not open";
                    Log("Stage 1 failed: MerchantSetting did not open");
                    return false;
                }

                _openMerchantSettingMannequin = plan.MannequinIndex;
                Log("Stage 1 OK: MerchantSetting opened.");

                // Give the freshly opened addon one frame to finish initializing before
                // the first slot click (observed once: an immediate click was ignored).
                await Task.Delay(200, token);
            }

            // Stages 2-5 for the planned slot.
            if (!await AttemptStages2To5Async(plan, plan.SlotIndex, token))
            {
                plan.Error ??= "Stocking failed - see log";
                return false;
            }

            plan.IsCompleted = true;
            Log($"Stage 5 OK: sale confirmed and RetainerSell closed. {plan}");
            return true;
        }
        catch (OperationCanceledException)
        {
            plan.Error = "Cancelled";
            Log($"Stocking cancelled: {plan}");
            return false;
        }
        catch (Exception ex)
        {
            plan.Error = ex.Message;
            Log($"Error stocking item: {ex.Message}");
            return false;
        }
        finally
        {
            _isStockingInProgress = false;
        }
    }

    /// <summary>
    /// Runs stages 2-5 for one equipment slot. Returns false as soon as a stage fails;
    /// after the sale confirmation was dispatched there is deliberately no retry.
    /// </summary>
    private async Task<bool> AttemptStages2To5Async(StockPlan plan, int slot, CancellationToken token)
    {
        var slotName = SlotDefinitions.GetSlotName(slot);

        // Stage 2: click the equipment slot cell in MerchantSetting
        Log($"Stage 2: selecting equipment slot {slot} ({slotName}) in MerchantSetting...");
        if (!await SelectEquipmentSlotAsync(slot))
        {
            Log($"Stage 2 failed: could not select slot {slot} ({slotName})");
            return false;
        }

        if (!await WaitForAddonAsync("MerchantEquipSelect", 2000, token))
        {
            // One conditional retry: the addon can ignore the first click right after opening.
            Log("Stage 2: MerchantEquipSelect did not open after the first click; retrying once...");
            if (!await SelectEquipmentSlotAsync(slot) ||
                !await WaitForAddonAsync("MerchantEquipSelect", 5000, token))
            {
                Log("Stage 2 failed: MerchantEquipSelect did not open");
                return false;
            }
        }
        Log("Stage 2 OK: MerchantEquipSelect opened.");

        // Stage 3: wait until the item list is populated, then select the first available item
        if (!await WaitForMerchantEquipSelectItemAsync(5000, token))
        {
            Log($"Stage 3 failed: item list in MerchantEquipSelect stayed empty for slot {slot} ({slotName})");
            return false;
        }

        if (!await SelectFirstAvailableItemAsync(plan))
        {
            Log("Stage 3 failed: could not dispatch item selection");
            return false;
        }

        if (!await WaitForAddonAsync("RetainerSell", 5000, token))
        {
            Log("Stage 3 failed: RetainerSell did not open");
            return false;
        }
        Log("Stage 3 OK: RetainerSell opened.");

        // Stage 4: set asking price and verify that RetainerSell accepted it
        Log($"Stage 4: setting price to {plan.TargetPrice:N0} Gil...");
        if (!await SetPriceAsync(plan.TargetPrice))
        {
            Log("Stage 4 failed: could not set asking price");
            return false;
        }

        if (!await WaitForRetainerSellPriceAsync(plan.TargetPrice, 2000, token))
        {
            Log($"Stage 4 failed: RetainerSell did not accept price {plan.TargetPrice:N0} Gil");
            return false;
        }
        Log($"Stage 4 OK: price {plan.TargetPrice:N0} Gil accepted by RetainerSell.");

        // Stage 5: confirm sale and wait for RetainerSell to close.
        // After the confirmation was dispatched there is no cancellation any more: the sale
        // may have gone through and must not be half-observed.
        Log("Stage 5: confirming sale...");
        if (!await ConfirmSaleAsync())
        {
            Log("Stage 5 failed: could not dispatch confirmation");
            return false;
        }

        if (!await WaitForAddonClosedAsync("RetainerSell", 5000, CancellationToken.None))
        {
            Log("Stage 5 failed: RetainerSell did not close after confirmation - not retrying to avoid a double sale");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Waits for an addon to be available and ready. All UI checks run on the main thread.
    /// </summary>
    private async Task<bool> WaitForAddonAsync(string addonName, int timeoutMs, CancellationToken token = default)
    {
        var startTime = Environment.TickCount64;
        var lastLog = startTime;

        while (Environment.TickCount64 - startTime < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            var state = await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName(addonName);
                return (IsNull: addonPtr.IsNull, IsReady: addonPtr.IsReady, IsVisible: addonPtr.IsVisible);
            });

            if (!state.IsNull && state.IsReady && state.IsVisible)
            {
                Log($"Addon '{addonName}' found and ready (Visible: {state.IsVisible})");
                return true;
            }

            if (Environment.TickCount64 - lastLog >= 1000)
            {
                Log($"Waiting for addon '{addonName}'... (Null: {state.IsNull}, Ready: {state.IsReady}, Visible: {state.IsVisible})");
                lastLog = Environment.TickCount64;
            }

            await Task.Delay(50, token);
        }

        Log($"Timeout waiting for addon '{addonName}' after {timeoutMs}ms");
        return false;
    }

    /// <summary>Waits until one of the addons is available and ready. Main-thread checks.</summary>
    private async Task<bool> WaitForAnyAddonAsync(string[] addonNames, int timeoutMs, CancellationToken token = default)
    {
        var startTime = Environment.TickCount64;
        var lastLog = startTime;

        while (Environment.TickCount64 - startTime < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            var readyName = await RunOnMainThreadAsync(() =>
            {
                foreach (var addonName in addonNames)
                {
                    var addonPtr = _gameGui.GetAddonByName(addonName);
                    if (!addonPtr.IsNull && addonPtr.IsReady && addonPtr.IsVisible)
                        return addonName;
                }
                return (string?)null;
            });

            if (readyName != null)
            {
                Log($"Addon '{readyName}' found and ready.");
                return true;
            }

            if (Environment.TickCount64 - lastLog >= 1000)
            {
                Log($"Waiting for one of [{string.Join(", ", addonNames)}]...");
                lastLog = Environment.TickCount64;
            }

            await Task.Delay(50, token);
        }

        Log($"Timeout waiting for one of [{string.Join(", ", addonNames)}] after {timeoutMs}ms");
        return false;
    }

    /// <summary>
    /// Waits until an addon is no longer present or no longer visible. Main-thread checks.
    /// </summary>
    private async Task<bool> WaitForAddonClosedAsync(string addonName, int timeoutMs, CancellationToken token = default)
    {
        var startTime = Environment.TickCount64;
        while (Environment.TickCount64 - startTime < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            var closed = await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName(addonName);
                return addonPtr.IsNull || !addonPtr.IsVisible;
            });
            if (closed)
            {
                Log($"Addon '{addonName}' closed.");
                return true;
            }
            await Task.Delay(50, token);
        }
        Log($"Timeout waiting for addon '{addonName}' to close after {timeoutMs}ms");
        return false;
    }

    private async Task<bool> IsAddonVisibleAndReadyAsync(string addonName)
    {
        return await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName(addonName);
            return !addonPtr.IsNull && addonPtr.IsVisible && addonPtr.IsReady;
        });
    }

    /// <summary>
    /// Interacts with a mannequin to open its menu. Walks into range first (vnavmesh, if
    /// available), then targets the mannequin and calls the native interaction on the main thread.
    /// With <paramref name="allowShop"/> either the SelectString menu or the Shop window counts
    /// as opened (visitors can get the shop directly).
    /// </summary>
    private async Task<bool> InteractWithMannequinAsync(int mannequinIndex, bool allowShop = false, CancellationToken token = default)
    {
        try
        {
            Log($"Interacting with mannequin {mannequinIndex}");

            var mannequin = await WaitForMannequinAsync(mannequinIndex, 5000, token);
            if (mannequin == null)
                return false;

            Log($"Interacting with: {mannequin.Name.TextValue}");

            await WalkIntoRangeAsync(mannequin, token);

            var interacted = await RunOnMainThreadAsync(() =>
            {
                _targetManager.Target = mannequin;

                unsafe
                {
                    var obj = (GameObject*)mannequin.Address;
                    if (obj == null)
                    {
                        Log("GameObject pointer is null");
                        return false;
                    }

                    var targetSystem = TargetSystem.Instance();
                    if (targetSystem == null)
                    {
                        Log("TargetSystem.Instance() is null");
                        return false;
                    }

                    targetSystem->InteractWithObject(obj, true);
                    Log("InteractWithObject called on main thread");
                    return true;
                }
            });

            if (!interacted)
                return false;

            // The game walks to the object on interaction, so give it time to arrive.
            var opened = allowShop
                ? await WaitForAnyAddonAsync(new[] { "SelectString", "MerchantShop" }, 8000, token)
                : await WaitForAddonAsync("SelectString", 8000, token);
            if (!opened)
            {
                Log(allowShop
                    ? "Neither SelectString nor MerchantShop opened after interaction"
                    : "SelectString did not open after interaction");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"Error interacting with mannequin: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Waits until the mannequin object exists (objects load a moment after zoning) and returns
    /// it, or null after the timeout.
    /// </summary>
    private async Task<IGameObject?> WaitForMannequinAsync(int mannequinIndex, int timeoutMs, CancellationToken token = default)
    {
        var start = Environment.TickCount64;
        while (Environment.TickCount64 - start < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            var mannequin = await RunOnMainThreadAsync(() => FindMannequin(mannequinIndex));
            if (mannequin != null)
                return mannequin;
            await Task.Delay(250, token);
        }
        return null;
    }

    /// <summary>Names and positions of the mannequin objects in the current zone, in the same
    /// left-to-right order the plugin uses for its mannequin indices (read-only). Includes the
    /// NPC base id: the name check is English ("Mannequin") - the base id is language-neutral.</summary>
    public async Task<List<string>> GetMannequinNamesAsync()
    {
        return await RunOnMainThreadAsync(() =>
            GetMannequins()
                .Select((o, i) => $"{i}: {o.Name.TextValue} (baseId {o.BaseId}) @ ({o.Position.X:F1}, {o.Position.Z:F1})")
                .ToList());
    }

    /// <summary>Number of mannequin objects in the current zone (0 when not in an apartment).</summary>
    public async Task<int> GetMannequinCountAsync()
        => await RunOnMainThreadAsync(() => GetMannequins().Count);

    /// <summary>Synchronous variant for UI drawing (already on the main thread).</summary>
    public int GetMannequinCount() => GetMannequins().Count;

    /// <summary>
    /// Mannequin objects in a stable spatial order (X, then Z). The object table order is load
    /// order, which made the mannequin indices jump around (observed 1-4-3-2).
    /// </summary>
    private List<IGameObject> GetMannequins()
        => _objectTable
            .Where(o => o != null
                        && o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc
                        && o.Name.TextValue.Contains("Mannequin"))
            .OrderBy(o => o.Position.X)
            .ThenBy(o => o.Position.Z)
            .ToList();

    private IGameObject? FindMannequin(int mannequinIndex)
    {
        var mannequins = GetMannequins();

        if (mannequins.Count == 0)
        {
            Log("No mannequins found in the world");
            return null;
        }

        if (mannequinIndex < 0 || mannequinIndex >= mannequins.Count)
        {
            Log($"Mannequin index {mannequinIndex} out of range ({mannequins.Count} found)");
            return null;
        }

        return mannequins[mannequinIndex];
    }

    /// <summary>
    /// Walks toward the mannequin with vnavmesh (if installed) until within interaction range.
    /// Movement is tracked by distance progress (PathfindInProgress only covers pathfinding,
    /// not walking). Falls back to just trying the interaction when vnavmesh is missing.
    /// </summary>
    private async Task WalkIntoRangeAsync(IGameObject target, CancellationToken token = default)
    {
        var distance = await RunOnMainThreadAsync(() => DistanceToLocalPlayer(target));
        if (distance <= MannequinInteractDistance)
            return;

        Log($"Mannequin is {distance:F1} yalms away - walking into range...");
        if (!await RunOnMainThreadAsync(() => TryVnavMoveTo(target.Position)))
        {
            Log("vnavmesh is not available or could not find a path - trying to interact from here.");
            return;
        }

        var start = Environment.TickCount64;
        var lastProgress = start;
        var bestDistance = distance;

        try
        {
            while (Environment.TickCount64 - start < 15000)
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(150, token);
                var current = await RunOnMainThreadAsync(() => DistanceToLocalPlayer(target));

                if (current <= MannequinInteractDistance)
                {
                    await RunOnMainThreadAsync(StopVnavMove);
                    Log($"In range ({current:F1} yalms).");
                    return;
                }

                if (current < bestDistance - 0.1f)
                {
                    bestDistance = current;
                    lastProgress = Environment.TickCount64;
                }
                else if (Environment.TickCount64 - lastProgress > 1500)
                {
                    // Not getting closer (no path / blocked) - stop and try the interaction instead.
                    break;
                }
            }
        }
        finally
        {
            await RunOnMainThreadAsync(StopVnavMove);
        }

        var finalDistance = await RunOnMainThreadAsync(() => DistanceToLocalPlayer(target));
        Log($"Stopped walking at {finalDistance:F1} yalms - trying to interact anyway.");
    }

    private float DistanceToLocalPlayer(IGameObject target)
    {
        var player = _objectTable.LocalPlayer;
        return player == null ? float.MaxValue : Vector3.Distance(player.Position, target.Position);
    }

    private bool TryVnavMoveTo(Vector3 destination)
    {
        try
        {
            var move = _pluginInterface.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");
            return move.InvokeFunc(destination, false);
        }
        catch (Exception ex)
        {
            Log($"vnavmesh move failed: {ex.Message}");
            return false;
        }
    }

    private void StopVnavMove()
    {
        try
        {
            _pluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction();
        }
        catch
        {
            // vnavmesh not available - nothing to stop
        }
    }

    /// <summary>
    /// Selects an option in the SelectString popup menu (main thread only).
    /// Verified via DDT trace: a manual click on entry 0 makes the game deliver
    /// AtkEventType.ListItemClick with eventParam = 0 to AddonSelectString.PopupMenu.
    /// Uses the game's own list dispatcher (AtkComponentList.DispatchItemEvent).
    /// </summary>
    private async Task<bool> ClickSelectStringOptionAsync(int optionIndex)
    {
        try
        {
            return await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName("SelectString");
                if (addonPtr.IsNull)
                {
                    Log("SelectString addon not found");
                    return false;
                }

                if (!addonPtr.IsVisible)
                {
                    Log("SelectString addon not visible");
                    return false;
                }

                unsafe
                {
                    var addon = (AtkUnitBase*)addonPtr.Address;
                    if (addon == null)
                    {
                        Log("SelectString addon pointer is null");
                        return false;
                    }

                    var selectString = (AddonSelectString*)addon;
                    var popup = (PopupMenu*)&selectString->PopupMenu;
                    var list = popup->List;

                    if (list == null)
                    {
                        Log("SelectString.PopupMenu.List is null");
                        return false;
                    }

                    var entryCount = popup->EntryCount;
                    if (optionIndex < 0 || optionIndex >= entryCount)
                    {
                        Log($"SelectString option index {optionIndex} out of range (EntryCount={entryCount})");
                        return false;
                    }

                    var entryName = "?";
                    try
                    {
                        if (popup->EntryNames != null)
                            entryName = popup->EntryNames[optionIndex].ToString() ?? "?";
                    }
                    catch
                    {
                        // only used for logging
                    }

                    Log($"Dispatching ListItemClick index {optionIndex} ('{entryName}') via AtkComponentList.DispatchItemEvent (ListLength={list->ListLength})");
                    list->DispatchItemEvent(optionIndex, AtkEventType.ListItemClick);
                    return true;
                }
            });
        }
        catch (Exception ex)
        {
            Log($"Error selecting SelectString option: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Stage 2: triggers the slot cell click in MerchantSetting.
    /// The addon itself receives ButtonClick with the param of the visible slot cell
    /// (live-verified: MainHand -> 1, Head -> 3, Feet -> 7, Ears -> 8).
    /// The game's own registered AtkEvent for that cell is copied and passed to the addon's
    /// ReceiveEvent virtual function on the main thread (no hand-built event fields).
    /// </summary>
    private async Task<bool> SelectEquipmentSlotAsync(int slotIndex)
    {
        var param = GetMerchantSettingSlotParam(slotIndex);
        if (param == null)
        {
            Log($"No MerchantSetting slot mapping for slot index {slotIndex}");
            return false;
        }

        try
        {
            return await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName("MerchantSetting");
                if (addonPtr.IsNull || !addonPtr.IsVisible)
                {
                    Log("MerchantSetting addon not found or not visible");
                    return false;
                }

                unsafe
                {
                    var addon = (AtkUnitBase*)addonPtr.Address;
                    if (addon == null)
                    {
                        Log("MerchantSetting addon pointer is null");
                        return false;
                    }

                    var evt = FindRegisteredEvent(addon, AtkEventType.ButtonClick, param.Value, requireAddonListener: true);
                    if (evt == null)
                    {
                        Log($"MerchantSetting: no registered ButtonClick event with param {param.Value} found (slot {slotIndex})");
                        return false;
                    }

                    var evtCopy = *evt;
                    evtCopy.NextEvent = null;
                    AtkEventData data = default;

                    Log($"Dispatching MerchantSetting ButtonClick param {param.Value} (slot {slotIndex}) via AtkUnitBase.ReceiveEvent (target=0x{(ulong)evtCopy.Target:X})");
                    addon->ReceiveEvent(AtkEventType.ButtonClick, param.Value, &evtCopy, &data);
                    return true;
                }
            });
        }
        catch (Exception ex)
        {
            Log($"Error selecting equipment slot: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Slot index (StockPlan.SlotIndex) to MerchantSetting ButtonClick eventParam.
    /// The mannequin UI param is the visible equipment slot position + 1.
    /// NOTE: do NOT use RaptureGearsetModule.GearsetItemIndex directly - that enum still
    /// contains the legacy "Belt" entry (value 5), which the mannequin UI no longer shows.
    /// Live-verified 16.12.2026: param 7 opened the Feet window, param 8 opened the Ears
    /// window, i.e. the UI order skips Belt (Legs = 6, Feet = 7, Ears = 8, Neck = 9, Wrists = 10).
    /// </summary>
    private static int? GetMerchantSettingSlotParam(int slotIndex)
    {
        return slotIndex switch
        {
            0 => 1,  // Waffe      (MainHand)
            1 => 3,  // Kopf       (Head)
            2 => 4,  // Brust      (Body)
            3 => 5,  // Handschuhe (Hands)
            4 => 6,  // Hose       (Legs)
            5 => 7,  // Schuhe     (Feet)
            6 => 2,  // Off Hand   (OffHand)
            7 => 8,  // Ohrringe   (Ears)
            8 => 9,  // Halskette  (Neck)
            9 => 10, // Handgelenke(Wrists)
            _ => null
        };
    }

    private async Task<bool> WaitForMerchantEquipSelectItemAsync(int timeoutMs, CancellationToken token = default)
    {
        var startTime = Environment.TickCount64;
        var lastLog = startTime;

        while (Environment.TickCount64 - startTime < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            var count = await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName("MerchantEquipSelect");
                if (addonPtr.IsNull || !addonPtr.IsVisible)
                    return -1;

                unsafe
                {
                    var addon = (AtkUnitBase*)addonPtr.Address;
                    if (addon == null) return -1;
                    var list = FindListComponent(addon);
                    if (list == null) return -1;
                    return list->ListLength;
                }
            });

            if (count > 0)
            {
                Log($"MerchantEquipSelect item list populated (ListLength={count}).");
                return true;
            }

            if (Environment.TickCount64 - lastLog >= 1000)
            {
                Log($"Waiting for MerchantEquipSelect item list... (ListLength={count})");
                lastLog = Environment.TickCount64;
            }
            await Task.Delay(50, token);
        }

        Log($"Timeout waiting for MerchantEquipSelect item list after {timeoutMs}ms");
        return false;
    }

    /// <summary>
    /// Stage 3: selects the first available item (index 0) in MerchantEquipSelect.
    /// Verified trace: manual click makes the addon receive ListItemClick param 0 and opens RetainerSell.
    /// Uses AtkComponentList.DispatchItemEvent(0, ListItemClick) on the list found in the addon node tree.
    /// </summary>
    private async Task<bool> SelectFirstAvailableItemAsync(StockPlan plan)
    {
        try
        {
            var result = await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName("MerchantEquipSelect");
                if (addonPtr.IsNull || !addonPtr.IsVisible)
                {
                    Log("MerchantEquipSelect addon not found or not visible");
                    return (Success: false, Label: "");
                }

                unsafe
                {
                    var addon = (AtkUnitBase*)addonPtr.Address;
                    if (addon == null)
                    {
                        Log("MerchantEquipSelect addon pointer is null");
                        return (Success: false, Label: "");
                    }

                    var list = FindListComponent(addon);
                    if (list == null)
                    {
                        Log("MerchantEquipSelect: list component not found in node tree");
                        return (Success: false, Label: "");
                    }

                    var itemCount = list->GetItemCount();
                    if (itemCount <= 0 || list->ListLength <= 0)
                    {
                        Log($"MerchantEquipSelect: list has no items (GetItemCount={itemCount}, ListLength={list->ListLength})");
                        return (Success: false, Label: "");
                    }

                    var rawLabel = "";
                    try { rawLabel = list->GetItemLabel(0).ToString() ?? ""; }
                    catch { rawLabel = ""; }
                    var cleanLabel = ExtractLongestPrintableRun(rawLabel);

                    Log($"Dispatching MerchantEquipSelect ListItemClick index 0 ('{cleanLabel}') via AtkComponentList.DispatchItemEvent (GetItemCount={itemCount}, ListLength={list->ListLength})");
                    list->DispatchItemEvent(0, AtkEventType.ListItemClick);
                    return (Success: true, Label: cleanLabel);
                }
            });

            if (result.Success && !string.IsNullOrWhiteSpace(result.Label))
            {
                plan.ItemName = result.Label;
            }
            return result.Success;
        }
        catch (Exception ex)
        {
            Log($"Error selecting item: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Stage 4: sets the asking price on RetainerSell.AskingPrice.
    /// Verified FCS API: AtkComponentNumericInput.InnerSetValue(int value, bool triggerCallback, bool playSoundEffect).
    /// triggerCallback=true makes the numeric input send ValueUpdate to RetainerSell, which updates
    /// AtkValues[5] and the total. The result is verified by WaitForRetainerSellPriceAsync before confirming.
    /// </summary>
    private async Task<bool> SetPriceAsync(uint price)
    {
        if (price == 0 || price > 999_999_999)
        {
            Log($"Invalid target price {price} (must be 1..999,999,999)");
            return false;
        }

        try
        {
            return await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName("RetainerSell");
                if (addonPtr.IsNull || !addonPtr.IsVisible)
                {
                    Log("RetainerSell addon not found or not visible");
                    return false;
                }

                unsafe
                {
                    var addon = (AtkUnitBase*)addonPtr.Address;
                    if (addon == null)
                    {
                        Log("RetainerSell addon pointer is null");
                        return false;
                    }

                    var retainerSell = (AddonRetainerSell*)addon;
                    var input = retainerSell->AskingPrice;
                    if (input == null)
                    {
                        Log("RetainerSell.AskingPrice is null");
                        return false;
                    }

                    var oldValue = input->Value;
                    Log($"Calling RetainerSell.AskingPrice.InnerSetValue({price}, triggerCallback: true, playSoundEffect: false) (old={oldValue}, digits={input->Digits})");
                    input->InnerSetValue((int)price, true, false);
                    return true;
                }
            });
        }
        catch (Exception ex)
        {
            Log($"Error setting price: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> WaitForRetainerSellPriceAsync(uint price, int timeoutMs, CancellationToken token = default)
    {
        var startTime = Environment.TickCount64;
        var lastLog = startTime;

        while (Environment.TickCount64 - startTime < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            var state = await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName("RetainerSell");
                if (addonPtr.IsNull || !addonPtr.IsVisible)
                    return (Open: false, InputValue: -1, AtkValue: -1, AtkValueType: "");

                unsafe
                {
                    var addon = (AtkUnitBase*)addonPtr.Address;
                    if (addon == null)
                        return (Open: false, InputValue: -1, AtkValue: -1, AtkValueType: "");

                    var retainerSell = (AddonRetainerSell*)addon;
                    var inputValue = retainerSell->AskingPrice != null ? retainerSell->AskingPrice->Value : -1;
                    var atkValue = -1;
                    var typeName = "";
                    if (addon->AtkValues != null && addon->AtkValuesCount > 5)
                    {
                        var value = addon->AtkValues[5];
                        typeName = value.Type.ToString();
                        atkValue = value.Type == AtkValueType.Int ? value.Int : -1;
                    }
                    return (Open: true, InputValue: inputValue, AtkValue: atkValue, AtkValueType: typeName);
                }
            });

            if (state.Open && state.InputValue == (int)price && state.AtkValue == (int)price)
            {
                Log($"RetainerSell price verified: AskingPrice.Value={state.InputValue}, AtkValues[5]={state.AtkValue} ({state.AtkValueType}).");
                return true;
            }

            if (Environment.TickCount64 - lastLog >= 500)
            {
                Log($"Waiting for RetainerSell price... Input={state.InputValue}, AtkValues[5]={state.AtkValue} ({state.AtkValueType}), expected={price}");
                lastLog = Environment.TickCount64;
            }
            await Task.Delay(50, token);
        }

        Log($"Timeout waiting for RetainerSell price {price} after {timeoutMs}ms");
        return false;
    }

    /// <summary>
    /// Stage 5: triggers the Confirm button click on RetainerSell.
    /// Verified trace: addon receives ButtonClick eventParam = 21 (registered AtkEvent on the Confirm node).
    /// The game's registered AtkEvent is copied and passed to AtkUnitBase.ReceiveEvent on the main thread.
    /// </summary>
    private async Task<bool> ConfirmSaleAsync()
    {
        try
        {
            return await RunOnMainThreadAsync(() =>
            {
                var addonPtr = _gameGui.GetAddonByName("RetainerSell");
                if (addonPtr.IsNull || !addonPtr.IsVisible)
                {
                    Log("RetainerSell addon not found or not visible");
                    return false;
                }

                unsafe
                {
                    var addon = (AtkUnitBase*)addonPtr.Address;
                    if (addon == null)
                    {
                        Log("RetainerSell addon pointer is null");
                        return false;
                    }

                    var evt = FindRegisteredEvent(addon, AtkEventType.ButtonClick, RetainerSellConfirmParam, requireAddonListener: true);
                    if (evt == null)
                    {
                        Log($"RetainerSell: no registered ButtonClick event with param {RetainerSellConfirmParam} found");
                        return false;
                    }

                    var evtCopy = *evt;
                    evtCopy.NextEvent = null;
                    AtkEventData data = default;

                    Log($"Dispatching RetainerSell ButtonClick param {RetainerSellConfirmParam} via AtkUnitBase.ReceiveEvent (target=0x{(ulong)evtCopy.Target:X})");
                    addon->ReceiveEvent(AtkEventType.ButtonClick, RetainerSellConfirmParam, &evtCopy, &data);
                    return true;
                }
            });
        }
        catch (Exception ex)
        {
            Log($"Error confirming sale: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Closes the mannequin windows: MerchantSetting via ButtonClick param 14 (verified in the
    /// DDT trace) and, if the game returns to the SelectString menu, its "Quit." entry.
    /// Safe to call at any time: does nothing while a sale/selection window is still open.
    /// </summary>
    public async Task CloseMenusAsync()
    {
        if (await IsAddonVisibleAndReadyAsync("RetainerSell") || await IsAddonVisibleAndReadyAsync("MerchantEquipSelect"))
        {
            Log("CloseMenus: RetainerSell/MerchantEquipSelect still open; not closing the mannequin menu.");
            return;
        }

        var closedSetting = await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName("MerchantSetting");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
                return false;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return false;

                var evt = FindRegisteredEvent(addon, AtkEventType.ButtonClick, MerchantSettingCloseParam, requireAddonListener: true);
                if (evt == null)
                {
                    Log($"MerchantSetting: no registered ButtonClick param {MerchantSettingCloseParam} found for closing");
                    return false;
                }

                var evtCopy = *evt;
                evtCopy.NextEvent = null;
                AtkEventData data = default;

                Log($"Closing MerchantSetting via ButtonClick param {MerchantSettingCloseParam}...");
                addon->ReceiveEvent(AtkEventType.ButtonClick, MerchantSettingCloseParam, &evtCopy, &data);
                return true;
            }
        });

        // Only closing MerchantSetting returns to the SelectString menu; when no
        // MerchantSetting was open (e.g. after a purchase) there is nothing to wait for.
        if (closedSetting)
        {
            await WaitForAddonClosedAsync("MerchantSetting", 2000);

            var selectStringReady = await WaitForAddonAsync("SelectString", 1200);
            if (selectStringReady)
            {
                var quitIndex = await FindSelectStringQuitIndexAsync();
                if (quitIndex >= 0)
                {
                    Log($"Closing SelectString menu via option {quitIndex} ('Quit.')...");
                    await ClickSelectStringOptionAsync(quitIndex);
                    await WaitForAddonClosedAsync("SelectString", 2000);
                }
            }
        }

        _openMerchantSettingMannequin = null;
    }

    // ============================================================================================
    // Public helpers for the buy step
    // ============================================================================================

    /// <summary>Opens the mannequin menu or shop of the given mannequin.</summary>
    public Task<bool> OpenMannequinForShoppingAsync(int mannequinIndex, CancellationToken token = default)
        => InteractWithMannequinAsync(mannequinIndex, allowShop: true, token);

    public Task<bool> IsAddonVisibleAsync(string addonName) => IsAddonVisibleAndReadyAsync(addonName);

    public Task<bool> WaitForAddonOpenAsync(string addonName, int timeoutMs) => WaitForAddonAsync(addonName, timeoutMs);

    public Task<bool> WaitForAddonCloseAsync(string addonName, int timeoutMs) => WaitForAddonClosedAsync(addonName, timeoutMs);

    public Task<bool> SelectStringOptionAsync(int index) => ClickSelectStringOptionAsync(index);

    /// <summary>Reads the entries of the open SelectString menu.</summary>
    public async Task<List<string>> GetSelectStringEntriesAsync()
    {
        return await RunOnMainThreadAsync(() =>
        {
            var result = new List<string>();
            var addonPtr = _gameGui.GetAddonByName("SelectString");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
                return result;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return result;

                var selectString = (AddonSelectString*)addon;
                var popup = (PopupMenu*)&selectString->PopupMenu;
                if (popup->EntryNames == null) return result;

                for (var i = 0; i < popup->EntryCount; i++)
                {
                    try { result.Add(popup->EntryNames[i].ToString() ?? ""); }
                    catch { result.Add("?"); }
                }
            }
            return result;
        });
    }

    /// <summary>A MerchantShop row: checkbox index, the ButtonClick params of the checkbox node and of its inner button, its state flags/geometry and the row texts.</summary>
    public sealed record MerchantShopRow(int Index, int EventParam, int ButtonParam, uint Flags, float X, float Y, float Width, float Height, string Text);

    /// <summary>Reads the MerchantShop rows (one per item checkbox): the checkbox's registered event param
    /// and the text nodes on the same screen row. Read-only diagnostic and matching source.
    /// </summary>
    public async Task<List<MerchantShopRow>> GetMerchantShopRowsAsync()
    {
        return await RunOnMainThreadAsync(() =>
        {
            var result = new List<MerchantShopRow>();
            var addonPtr = _gameGui.GetAddonByName("MerchantShop");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
                return result;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return result;

                var checkboxNodes = CollectComponentNodes(addon, ComponentType.CheckBox);
                var texts = new List<(float X, float Y, bool Visible, string Text)>();
                CollectTextNodes(&addon->UldManager, 0, new HashSet<IntPtr>(), texts);

                var rowTexts = new List<string>[checkboxNodes.Count];
                for (var i = 0; i < rowTexts.Length; i++)
                    rowTexts[i] = new List<string>();

                // Assign every visible text to exactly one checkbox: distance to the checkbox
                // rectangle in BOTH axes (the shop grid has two columns with identical Y rows,
                // so Y alone would map the same text to two checkboxes).
                foreach (var text in texts.Where(t => t.Visible))
                {
                    var cleaned = ExtractLongestPrintableRun(text.Text);
                    if (string.IsNullOrWhiteSpace(cleaned))
                        continue;

                    var bestIndex = -1;
                    var bestDistance = float.MaxValue;
                    for (var i = 0; i < checkboxNodes.Count; i++)
                    {
                        var candidate = (AtkResNode*)checkboxNodes[i].ToPointer();
                        if (candidate == null) continue;

                        var left = candidate->ScreenX;
                        var right = left + candidate->Width;
                        var top = candidate->ScreenY;
                        var bottom = top + candidate->Height;

                        var dx = text.X < left ? left - text.X : text.X > right ? text.X - right : 0f;
                        var dy = text.Y < top ? top - text.Y : text.Y > bottom ? text.Y - bottom : 0f;
                        var distance = MathF.Sqrt(dx * dx + dy * dy);
                        if (distance < bestDistance)
                        {
                            bestDistance = distance;
                            bestIndex = i;
                        }
                    }

                    if (bestIndex >= 0 && bestDistance <= 20f)
                        rowTexts[bestIndex].Add(cleaned);
                }

                for (var i = 0; i < checkboxNodes.Count; i++)
                {
                    var node = (AtkResNode*)checkboxNodes[i].ToPointer();
                    if (node == null) continue;

                    var component = node->GetComponent();
                    var evt = component == null
                        ? null
                        : FindComponentEvent(addon, component, AtkEventType.ButtonClick);
                    var buttonEvt = component == null
                        ? null
                        : FindInnerButtonClickEvent(addon, component, out _);
                    var flags = component == null ? 0u : ((AtkComponentButton*)component)->Flags;

                    result.Add(new MerchantShopRow(
                        i,
                        evt == null ? -1 : (int)evt->Param,
                        buttonEvt == null ? -1 : (int)buttonEvt->Param,
                        flags,
                        node->ScreenX,
                        node->ScreenY,
                        node->Width,
                        node->Height,
                        string.Join(" | ", rowTexts[i].Distinct())));
                }
            }
            return result;
        });
    }

    /// <summary>A raw MerchantShop text node: screen position, visibility flag and cleaned text.</summary>
    public sealed record MerchantShopText(float X, float Y, bool Visible, string Text);

    /// <summary>
    /// Reads all text nodes of MerchantShop with position and visibility (read-only diagnostic).
    /// Unlike the row assembly this does not filter by the visibility flag (child text nodes
    /// often render without it being set).
    /// </summary>
    public async Task<List<MerchantShopText>> GetMerchantShopTextNodesAsync()
    {
        return await RunOnMainThreadAsync(() =>
        {
            var result = new List<MerchantShopText>();
            var addonPtr = _gameGui.GetAddonByName("MerchantShop");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
                return result;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return result;

                var texts = new List<(float X, float Y, bool Visible, string Text)>();
                CollectTextNodes(&addon->UldManager, 0, new HashSet<IntPtr>(), texts);

                foreach (var text in texts)
                {
                    var cleaned = ExtractLongestPrintableRun(text.Text);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                        result.Add(new MerchantShopText(text.X, text.Y, text.Visible, cleaned));
                }
            }
            return result;
        });
    }

    /// <summary>What the mouse currently hovers inside MerchantShop: checkbox row and node path.</summary>
    public sealed record MerchantShopHover(int RowIndex, string NodePath);

    /// <summary>
    /// Reads the node the mouse currently hovers (AtkInputManager.FocusedNode, read-only) and
    /// walks up its parent chain to the MerchantShop checkbox row it belongs to.
    /// </summary>
    public async Task<MerchantShopHover?> GetMerchantShopHoverAsync()
    {
        return await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName("MerchantShop");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
                return (MerchantShopHover?)null;

            unsafe
            {
                var stage = AtkStage.Instance();
                var input = stage == null ? null : stage->AtkInputManager;
                var focused = input == null ? null : input->FocusedNode;
                if (focused == null)
                    return null;

                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return null;

                var checkboxNodes = CollectComponentNodes(addon, ComponentType.CheckBox);

                var path = new List<string>();
                var rowIndex = -1;
                var node = focused;
                for (var depth = 0; depth < 30 && node != null; depth++)
                {
                    path.Add(node->NodeId.ToString());
                    for (var i = 0; i < checkboxNodes.Count; i++)
                    {
                        if ((IntPtr)node == checkboxNodes[i])
                            rowIndex = i;
                    }
                    node = node->ParentNode;
                }

                return new MerchantShopHover(rowIndex, string.Join(" <- ", path));
            }
        });
    }

    /// <summary>
    /// Selects a buy-list row in MerchantShop by dispatching the row checkbox's own registered
    /// ButtonClick event (the checkbox is what the player clicks to select an item).
    /// </summary>
    /// <param name="expectedCount">Number of shop items - the checkbox count must match it.</param>
    public async Task<bool> SelectMerchantShopItemAsync(int index)
    {
        return await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName("MerchantShop");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
            {
                Log("MerchantShop addon not found or not visible");
                return false;
            }

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return false;

                var checkboxes = CollectComponentNodes(addon, ComponentType.CheckBox);
                Log($"MerchantShop checkboxes: {checkboxes.Count}");
                if (index < 0 || index >= checkboxes.Count)
                {
                    Log($"MerchantShop checkbox index {index} out of range ({checkboxes.Count} found)");
                    return false;
                }

                var checkbox = ((AtkResNode*)checkboxes[index].ToPointer())->GetComponent();
                if (checkbox == null)
                {
                    Log($"MerchantShop checkbox {index} has no component");
                    return false;
                }

                // The player clicks the inner Button of the checkbox (verified trace:
                // MerchantShop.Node[37].CheckBox.Node[2].Button); prefer that event, fall back
                // to the event registered on the checkbox node itself.
                var evt = FindInnerButtonClickEvent(addon, checkbox, out var innerSource);
                if (evt == null)
                    evt = FindComponentEvent(addon, checkbox, AtkEventType.ButtonClick);
                if (evt == null)
                {
                    Log($"MerchantShop: no registered ButtonClick event on checkbox {index}");
                    return false;
                }

                var evtCopy = *evt;
                evtCopy.NextEvent = null;
                AtkEventData data = default;

                // No SetChecked here: the addon's ButtonClick handler performs the checkbox
                // toggle itself (live trace 00:20: SetChecked(true) + dispatch flipped the
                // checkbox back to unchecked and the total stayed 0). Dispatching the row's
                // own ButtonClick once - the exact event the real mouse click produces
                // (verified DDT trace 21:24:00.372) - is the whole interaction.
                var button = (AtkComponentButton*)checkbox;
                Log($"MerchantShop checkbox {index} checked before: {button->IsChecked} (flags {button->Flags})");

                Log($"Dispatching MerchantShop checkbox {index} ButtonClick param {evtCopy.Param}" +
                    (innerSource != null ? $" via inner button ({innerSource})" : " via checkbox node"));
                addon->ReceiveEvent(AtkEventType.ButtonClick, (int)evtCopy.Param, &evtCopy, &data);
                Log($"MerchantShop checkbox {index} checked after: {button->IsChecked} (flags {button->Flags})");
                return true;
            }
        });
    }

    /// <summary>
    /// The current selection state of the purchase window: which checkbox rows are checked and
    /// what the "Grand Total" line below the grid shows. Read-only.
    /// </summary>
    public sealed record MerchantShopSelection(
        int TargetRow, bool TargetChecked, IReadOnlyList<int> CheckedRows, string TotalText);

    /// <summary>
    /// Reads the live selection of MerchantShop (checkbox component state + the "Grand Total"
    /// value text). The total line is located by its "Grand Total" label, not by fixed pixels.
    /// </summary>
    public async Task<MerchantShopSelection?> GetMerchantShopSelectionAsync(int targetRow)
    {
        return await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName("MerchantShop");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
                return (MerchantShopSelection?)null;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return null;

                var checkboxNodes = CollectComponentNodes(addon, ComponentType.CheckBox);
                var checkedRows = new List<int>();
                for (var i = 0; i < checkboxNodes.Count; i++)
                {
                    var component = ((AtkResNode*)checkboxNodes[i].ToPointer())->GetComponent();
                    if (component != null && ((AtkComponentButton*)component)->IsChecked)
                        checkedRows.Add(i);
                }

                var texts = new List<(float X, float Y, bool Visible, string Text)>();
                CollectTextNodes(&addon->UldManager, 0, new HashSet<IntPtr>(), texts);

                var total = "";
                var label = texts
                    .Select(t => (t.X, t.Y, Text: ExtractLongestPrintableRun(t.Text)))
                    .FirstOrDefault(t => t.Text.Contains("Grand Total", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(label.Text))
                {
                    var value = texts
                        .Select(t => (t.X, t.Y, Text: ExtractLongestPrintableRun(t.Text)))
                        .Where(t => t.Y > label.Y && t.Y <= label.Y + 60f && MathF.Abs(t.X - label.X) <= 80f)
                        .Where(t => t.Text.Any(char.IsDigit))
                        .OrderBy(t => t.Y)
                        .FirstOrDefault();
                    total = value.Text ?? "";
                }

                return new MerchantShopSelection(
                    targetRow,
                    targetRow >= 0 && checkedRows.Contains(targetRow),
                    checkedRows,
                    total);
            }
        });
    }

    /// <summary>Triggers the Purchase button of MerchantShop (ButtonClick param 26, traced).</summary>
    public async Task<bool> ClickMerchantShopPurchaseAsync()
    {
        return await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName("MerchantShop");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
            {
                Log("MerchantShop addon not found or not visible");
                return false;
            }

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return false;

                var evt = FindRegisteredEvent(
                    addon, AtkEventType.ButtonClick, MerchantShopPurchaseParam, requireAddonListener: true);
                if (evt == null)
                {
                    Log($"MerchantShop: no registered ButtonClick param {MerchantShopPurchaseParam} found");
                    return false;
                }

                var evtCopy = *evt;
                evtCopy.NextEvent = null;
                AtkEventData data = default;

                Log($"Dispatching MerchantShop Purchase ButtonClick param {MerchantShopPurchaseParam}");
                addon->ReceiveEvent(AtkEventType.ButtonClick, MerchantShopPurchaseParam, &evtCopy, &data);
                return true;
            }
        });
    }

    /// <summary>
    /// Confirms the open SelectYesno dialog - only when its prompt mentions the expected price.
    /// The Yes button's own registered AtkEvent is copied and dispatched (no guessed params).
    /// </summary>
    public async Task<bool> ConfirmSelectYesnoAsync(uint expectedPrice)
    {
        if (!await WaitForAddonAsync("SelectYesno", 5000))
            return false;

        var prompt = await GetAddonValuesTextAsync("SelectYesno");
        Log($"SelectYesno: {prompt}");
        if (!ContainsNumber(prompt, expectedPrice))
        {
            Log($"✗ SelectYesno prompt does not contain the expected price {expectedPrice:N0} - not confirming.");
            return false;
        }

        return await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName("SelectYesno");
            if (addonPtr.IsNull || !addonPtr.IsVisible) return false;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return false;

                var yesno = (AddonSelectYesno*)addon;
                var yesButton = yesno->YesButton;
                if (yesButton == null)
                {
                    Log("SelectYesno.YesButton is null");
                    return false;
                }

                var evt = FindComponentEvent(addon, (AtkComponentBase*)yesButton, AtkEventType.ButtonClick);
                if (evt == null)
                {
                    Log("SelectYesno: no registered ButtonClick event on YesButton");
                    return false;
                }

                var evtCopy = *evt;
                evtCopy.NextEvent = null;
                AtkEventData data = default;

                Log($"Dispatching SelectYesno Yes ButtonClick param {evtCopy.Param} via AtkUnitBase.ReceiveEvent");
                addon->ReceiveEvent(AtkEventType.ButtonClick, (int)evtCopy.Param, &evtCopy, &data);
                return true;
            }
        });
    }

    /// <summary>All AtkValues of an addon as readable text (read-only, for diagnostics).</summary>
    public async Task<string> GetAddonValuesTextAsync(string addonName)
    {
        return await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName(addonName);
            if (addonPtr.IsNull || !addonPtr.IsVisible) return "";
            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null || addon->AtkValues == null) return "";

                var parts = new List<string>();
                for (var i = 0; i < addon->AtkValuesCount; i++)
                {
                    try
                    {
                        var text = addon->AtkValues[i].GetValueAsString();
                        if (!string.IsNullOrWhiteSpace(text))
                            parts.Add($"[{i}] {text}");
                    }
                    catch
                    {
                        // value type without a string representation
                    }
                }
                return string.Join(" | ", parts);
            }
        });
    }

    /// <summary>Closes the MerchantShop window (after a purchase).</summary>
    public async Task CloseShopAsync()
    {
        var closed = await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName("MerchantShop");
            if (addonPtr.IsNull || !addonPtr.IsVisible) return false;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return false;
                Log("Closing MerchantShop addon...");
                addon->Close(true);
                return true;
            }
        });

        if (closed)
            await WaitForAddonClosedAsync("MerchantShop", 2000);
    }

    /// <summary>Closes a dialog addon (e.g. an unconfirmed SelectYesno) without confirming it.</summary>
    public async Task CloseAddonAsync(string addonName)
    {
        var closed = await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName(addonName);
            if (addonPtr.IsNull || !addonPtr.IsVisible) return false;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return false;
                Log($"Closing addon {addonName}...");
                addon->Close(true);
                return true;
            }
        });

        if (closed)
            await WaitForAddonClosedAsync(addonName, 2000);
    }

    private static bool ContainsNumber(string text, uint number)
    {
        var normalized = text.Replace(",", "").Replace(".", "").Replace(" ", "");
        return normalized.Contains(number.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Finds the ButtonClick event registered on the inner Button node of a component (the node
    /// the player actually clicks), by walking the component's own node tree. Returns null when
    /// no such event exists. The source label describes the node for the log.
    /// </summary>
    private static unsafe AtkEvent* FindInnerButtonClickEvent(
        AtkUnitBase* addon, AtkComponentBase* component, out string? source)
    {
        source = null;
        if (component == null)
            return null;

        var candidates = new List<(string Source, int Param, IntPtr Event)>();
        CollectButtonClickEvents(
            &component->UldManager, addon, 0, new HashSet<IntPtr>(), candidates);

        // Prefer events on Button components (the clickable row button), then anything else.
        var best = candidates
            .OrderByDescending(c => c.Source.Contains("Button", StringComparison.Ordinal))
            .ThenBy(c => c.Param)
            .FirstOrDefault();
        if (best.Event == IntPtr.Zero)
            return null;

        source = $"{best.Source}, param {best.Param}";
        return (AtkEvent*)best.Event.ToPointer();
    }

    private static unsafe void CollectButtonClickEvents(
        AtkUldManager* uld,
        AtkUnitBase* addon,
        int depth,
        HashSet<IntPtr> visited,
        List<(string Source, int Param, IntPtr Event)> result)
    {
        if (uld == null || uld->NodeList == null || depth > 4)
            return;

        var count = Math.Min((int)uld->NodeListCount, 2000);
        for (var i = 0; i < count; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;
            if (!visited.Add((IntPtr)node)) continue;

            AtkComponentBase* component = null;
            try { component = node->GetComponent(); }
            catch { component = null; }

            var label = $"node {node->NodeId}";
            if (component != null)
            {
                try { label += $" {component->GetComponentType()}"; }
                catch { label += " ?"; }
            }

            var evt = node->AtkEventManager.Event;
            var guard = 0;
            while (evt != null && guard++ < 64)
            {
                if (evt->State.EventType == AtkEventType.ButtonClick
                    && evt->Listener == (AtkEventListener*)addon)
                {
                    result.Add((label, (int)evt->Param, (IntPtr)evt));
                }
                evt = evt->NextEvent;
            }

            if (component != null && depth < 4)
                CollectButtonClickEvents(
                    &component->UldManager, addon, depth + 1, visited, result);
        }
    }

    /// <summary>
    /// Finds a registered AtkEvent for a specific component by walking the addon's node tree
    /// (the node whose GetComponent() is the component) and scanning its event chain.
    /// </summary>
    private static unsafe AtkEvent* FindComponentEvent(
        AtkUnitBase* addon, AtkComponentBase* component, AtkEventType eventType)
    {
        var visited = new HashSet<IntPtr>();
        return FindComponentEventInUld(
            &addon->UldManager, component, eventType, (AtkEventListener*)addon, 0, visited);
    }

    private static unsafe AtkEvent* FindComponentEventInUld(
        AtkUldManager* uld,
        AtkComponentBase* component,
        AtkEventType eventType,
        AtkEventListener* addonListener,
        int depth,
        HashSet<IntPtr> visited)
    {
        if (uld == null || uld->NodeList == null || depth > 4)
            return null;

        var count = Math.Min((int)uld->NodeListCount, 2000);
        for (var i = 0; i < count; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;
            if (!visited.Add((IntPtr)node)) continue;

            AtkComponentBase* nodeComponent = null;
            try { nodeComponent = node->GetComponent(); }
            catch { nodeComponent = null; }

            if (nodeComponent == component)
            {
                var evt = node->AtkEventManager.Event;
                var guard = 0;
                while (evt != null && guard++ < 64)
                {
                    if (evt->State.EventType == eventType && evt->Listener == addonListener)
                        return evt;
                    evt = evt->NextEvent;
                }
            }

            if (nodeComponent != null && depth < 4)
            {
                var found = FindComponentEventInUld(
                    &nodeComponent->UldManager, component, eventType, addonListener, depth + 1, visited);
                if (found != null)
                    return found;
            }
        }

        return null;
    }

    /// <summary>Collects all component nodes of a given type in node-tree order (as native pointers).</summary>
    private static unsafe List<IntPtr> CollectComponentNodes(AtkUnitBase* addon, ComponentType type)
    {
        var result = new List<IntPtr>();
        var visited = new HashSet<IntPtr>();
        CollectComponentNodesInUld(&addon->UldManager, type, 0, visited, result);
        return result;
    }

    private static unsafe void CollectComponentNodesInUld(
        AtkUldManager* uld,
        ComponentType type,
        int depth,
        HashSet<IntPtr> visited,
        List<IntPtr> result)
    {
        if (uld == null || uld->NodeList == null || depth > 4)
            return;

        var count = Math.Min((int)uld->NodeListCount, 2000);
        for (var i = 0; i < count; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;
            if (!visited.Add((IntPtr)node)) continue;

            AtkComponentBase* component = null;
            try { component = node->GetComponent(); }
            catch { component = null; }
            if (component == null) continue;

            ComponentType componentType;
            try { componentType = component->GetComponentType(); }
            catch { continue; }

            if (componentType == type)
                result.Add((IntPtr)node);
            else if (depth < 4)
                CollectComponentNodesInUld(&component->UldManager, type, depth + 1, visited, result);
        }
    }

    /// <summary>
    /// Collects all text nodes of an addon with their screen Y position and visibility flag
    /// (read-only). Callers decide whether to filter by visibility.
    /// </summary>
    private static unsafe void CollectTextNodes(
        AtkUldManager* uld,
        int depth,
        HashSet<IntPtr> visited,
        List<(float X, float Y, bool Visible, string Text)> texts)
    {
        if (uld == null || uld->NodeList == null || depth > 4)
            return;

        var count = Math.Min((int)uld->NodeListCount, 2000);
        for (var i = 0; i < count; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;
            if (!visited.Add((IntPtr)node)) continue;

            if (node->Type == NodeType.Text)
            {
                try
                {
                    var text = ((AtkTextNode*)node)->NodeText.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                        texts.Add((node->ScreenX, node->ScreenY, (node->NodeFlags & NodeFlags.Visible) != 0, text));
                }
                catch
                {
                    // text node not initialized
                }
            }

            AtkComponentBase* component = null;
            try { component = node->GetComponent(); }
            catch { component = null; }
            if (component != null && depth < 4)
                CollectTextNodes(&component->UldManager, depth + 1, visited, texts);
        }
    }

    private async Task<int> FindSelectStringQuitIndexAsync()
    {
        return await RunOnMainThreadAsync(() =>
        {
            var addonPtr = _gameGui.GetAddonByName("SelectString");
            if (addonPtr.IsNull || !addonPtr.IsVisible)
                return -1;

            unsafe
            {
                var addon = (AtkUnitBase*)addonPtr.Address;
                if (addon == null) return -1;

                var selectString = (AddonSelectString*)addon;
                var popup = (PopupMenu*)&selectString->PopupMenu;
                if (popup->EntryNames == null || popup->EntryCount == 0)
                    return -1;

                var fallback = popup->EntryCount - 1;
                for (var i = 0; i < popup->EntryCount; i++)
                {
                    try
                    {
                        var name = popup->EntryNames[i].ToString() ?? "";
                        if (name.Contains("Quit", StringComparison.OrdinalIgnoreCase))
                            return i;
                    }
                    catch { }
                }
                return fallback;
            }
        });
    }

    /// <summary>
    /// Searches all AtkEvents registered on the addon's node tree (including nested component UldManagers)
    /// for a matching event. Uses FFXIVClientStructs verified fields (AtkResNode.AtkEventManager.Event,
    /// AtkEvent.NextEvent, AtkComponentBase.UldManager, AtkResNode.GetComponent()).
    /// </summary>
    private static unsafe AtkEvent* FindRegisteredEvent(AtkUnitBase* addon, AtkEventType eventType, int param, bool requireAddonListener)
    {
        var visited = new HashSet<IntPtr>();
        return FindRegisteredEventInUld(&addon->UldManager, (AtkEventListener*)addon, eventType, param, requireAddonListener, 0, visited);
    }

    private static unsafe AtkEvent* FindRegisteredEventInUld(
        AtkUldManager* uld,
        AtkEventListener* addonListener,
        AtkEventType eventType,
        int param,
        bool requireAddonListener,
        int depth,
        HashSet<IntPtr> visited)
    {
        if (uld == null || uld->NodeList == null || depth > 4)
            return null;

        var count = Math.Min((int)uld->NodeListCount, 2000);
        for (var i = 0; i < count; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;
            if (!visited.Add((IntPtr)node)) continue;

            var evt = node->AtkEventManager.Event;
            var guard = 0;
            while (evt != null && guard++ < 64)
            {
                if (evt->State.EventType == eventType &&
                    evt->Param == (uint)param &&
                    (!requireAddonListener || evt->Listener == addonListener))
                {
                    return evt;
                }
                evt = evt->NextEvent;
            }

            AtkComponentBase* component = null;
            try { component = node->GetComponent(); }
            catch { component = null; }

            if (component != null && depth < 4)
            {
                var found = FindRegisteredEventInUld(&component->UldManager, addonListener, eventType, param, requireAddonListener, depth + 1, visited);
                if (found != null)
                    return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the first AtkComponentList in the addon's node tree (top-level or nested component UldManagers).
    /// </summary>
    private static unsafe AtkComponentList* FindListComponent(AtkUnitBase* addon)
    {
        var visited = new HashSet<IntPtr>();
        return FindListComponentInUld(&addon->UldManager, 0, visited);
    }

    private static unsafe AtkComponentList* FindListComponentInUld(AtkUldManager* uld, int depth, HashSet<IntPtr> visited)
    {
        if (uld == null || uld->NodeList == null || depth > 4)
            return null;

        var count = Math.Min((int)uld->NodeListCount, 2000);
        for (var i = 0; i < count; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;
            if (!visited.Add((IntPtr)node)) continue;

            AtkComponentBase* component = null;
            try { component = node->GetComponent(); }
            catch { component = null; }
            if (component == null) continue;

            ComponentType componentType;
            try { componentType = component->GetComponentType(); }
            catch { continue; }

            if (componentType == ComponentType.List)
                return (AtkComponentList*)component;

            if (depth < 4)
            {
                var nested = FindListComponentInUld(&component->UldManager, depth + 1, visited);
                if (nested != null)
                    return nested;
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts the longest printable text run from an ATK list label
    /// (item labels contain control/color payload bytes before and after the item name).
    /// </summary>
    private static string ExtractLongestPrintableRun(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";

        var best = "";
        var current = new StringBuilder();
        foreach (var ch in raw)
        {
            if (char.IsControl(ch) || ch == '\uFFFD')
            {
                if (current.Length > best.Length)
                    best = current.ToString().Trim();
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > best.Length)
            best = current.ToString().Trim();

        if (string.IsNullOrWhiteSpace(best))
            best = new string(raw.Where(ch => !char.IsControl(ch) && ch != '\uFFFD').ToArray()).Trim();
        return best;
    }

}
