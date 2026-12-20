using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using EmpireManager.Models;
using Lumina.Excel.Sheets;

namespace EmpireManager.Services;

/// <summary>
/// Runs the preparation step (step 1): logs through every submarine character and lets
/// AutoRetainer enter the house and sell items at the NPC vendor.
/// </summary>
/// <remarks>
/// The character switch is delegated to AutoRetainer: at the title screen via its Relog IPC,
/// in game via "/ays relog Name@World" - the same path as AutoRetainer's UI button
/// (MultiMode.Relog). Lifestream's "/li Name@World" is only used as a fallback.
/// All game/IPC access is marshalled onto the framework thread.
/// </remarks>
public class PreparationService : IDisposable
{
    private const int SellTimeoutMs = 5 * 60 * 1000;
    private const int IdleAfterSellMs = 3000;
    private const int StartBusyTimeoutMs = 15000;
    private const float VendorInteractDistance = 4.5f;

    private readonly IPluginLog _log;
    private readonly AutoRetainerService _autoRetainer;
    private readonly CharacterSwitchService _characterSwitch;
    private readonly IObjectTable _objectTable;
    private readonly IClientState _clientState;
    private readonly IFramework _framework;
    private readonly IDataManager _dataManager;
    private readonly ICondition _condition;
    private readonly IDalamudPluginInterface _pluginInterface;

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _switchCts;
    private TaskCompletionSource<bool>? _completion;
    private uint[]? _vendorDataIds;

    public bool IsRunning { get; private set; }

    /// <summary>Whether a manual "back to main character" switch is in progress.</summary>
    public bool IsReturningToMain { get; private set; }
    public string? CurrentCharacter { get; private set; }
    public int CurrentIndex { get; private set; }
    public int TotalCount { get; private set; }

    public event Action<string>? OnLog;
    public event Action<bool>? OnFinished;

    public PreparationService(
        IPluginLog log,
        AutoRetainerService autoRetainer,
        CharacterSwitchService characterSwitch,
        IObjectTable objectTable,
        IClientState clientState,
        IFramework framework,
        IDataManager dataManager,
        ICondition condition,
        IDalamudPluginInterface pluginInterface)
    {
        _log = log;
        _autoRetainer = autoRetainer;
        _characterSwitch = characterSwitch;
        _objectTable = objectTable;
        _clientState = clientState;
        _framework = framework;
        _dataManager = dataManager;
        _condition = condition;
        _pluginInterface = pluginInterface;
    }

    /// <summary>Starts the preparation in the background.</summary>
    public void Start(bool returnToMain) => _ = StartAsync(returnToMain);

    /// <summary>
    /// Starts the preparation and returns a task that completes with true when every character
    /// was prepared (and the optional return to the main character succeeded).
    /// </summary>
    public Task<bool> StartAsync(bool returnToMain)
    {
        if (IsRunning)
        {
            Log("Preparation is already running.");
            return Task.FromResult(false);
        }

        if (IsReturningToMain)
        {
            Log("Switching back to the main character is running - wait until it is done.");
            return Task.FromResult(false);
        }

        // AutoRetainer can't be reconfigured from outside: its NPC sale option must be on.
        if (_autoRetainer.GetNpcSellEnabled() != true)
        {
            Log("✗ AutoRetainer option 'Enable selling items to housing NPC' is off - " +
                "enable it in AutoRetainer → Settings → Inventory Cleanup → General Settings first.");
            return Task.FromResult(false);
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        _completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunAsync(returnToMain, cts);
        return _completion.Task;
    }

    /// <summary>Requests cancellation; the current character switch finishes or is abandoned.</summary>
    public void Stop()
    {
        if (!IsRunning)
            return;

        Log("Stopping preparation...");
        _cts?.Cancel();
    }

    /// <summary>
    /// Logs back to the configured main character outside of a preparation run, e.g. after
    /// the user stopped it or when they are stuck on a submarine character.
    /// </summary>
    public void ReturnToMain()
    {
        if (IsRunning)
        {
            Log("Preparation is running - stop it first (it returns to the main character on its own when enabled).");
            return;
        }

        if (IsReturningToMain)
        {
            Log("Already switching back to the main character.");
            return;
        }

        if (string.IsNullOrWhiteSpace(Plugin.Config.MainCharacter))
        {
            Log("No main character selected - choose one on the Preparation page first.");
            return;
        }

        var main = _autoRetainer.FindMainCharacter();
        if (main == null)
        {
            Log($"Main character '{Plugin.Config.MainCharacter}' not found in AutoRetainer data.");
            return;
        }

        var cts = new CancellationTokenSource();
        _switchCts = cts;
        IsReturningToMain = true;
        _ = ReturnToMainAsync(main, cts);
    }

    private async Task ReturnToMainAsync(SubmarineCharacter main, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            Log($"Switching back to main character {main.Name}@{main.World}...");
            await _characterSwitch.SwitchToAsync(main.Name, main.World, token, Log);
        }
        catch (OperationCanceledException)
        {
            Log("Return to main character cancelled.");
        }
        catch (Exception ex)
        {
            Log($"✗ Return to main character failed: {ex.Message}");
        }
        finally
        {
            IsReturningToMain = false;
            if (ReferenceEquals(_switchCts, cts))
                _switchCts = null;
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _switchCts?.Cancel();
        _switchCts?.Dispose();
        _switchCts = null;
    }

    private async Task RunAsync(bool returnToMain, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var success = false;
        var started = false;
        try
        {
            var targets = _autoRetainer.GetSubmarineCharacters();
            var excluded = Plugin.Config.PreparationExcludedCharacters ?? new List<string>();
            var skipped = targets.Where(t => IsExcluded(t, excluded)).ToList();
            if (skipped.Count > 0)
            {
                targets = targets.Except(skipped).ToList();
                Log($"Skipping excluded characters: {string.Join(", ", skipped.Select(t => $"{t.Name}@{t.World}"))}");
            }

            if (targets.Count == 0)
            {
                Log("No submarine characters left to prepare.");
                return;
            }

            if (_autoRetainer.GetMultiModeStatus())
            {
                Log("✗ AutoRetainer MultiMode is enabled - please disable it before running the preparation.");
                return;
            }

            var main = returnToMain
                ? _autoRetainer.FindMainCharacter()
                : null;

            started = true;
            CurrentIndex = 0;
            TotalCount = targets.Count;
            Log($"Preparing {targets.Count} characters (AutoRetainer: enter house + sell at NPC)...");

            var failed = 0;
            for (var i = 0; i < targets.Count; i++)
            {
                token.ThrowIfCancellationRequested();

                var target = targets[i];
                CurrentIndex = i;
                CurrentCharacter = target.Name;
                Log($"[{i + 1}/{targets.Count}] {target.Name}@{target.World}");

                if (!await _characterSwitch.SwitchToAsync(target.Name, target.World, token, Log))
                {
                    failed++;
                    continue;
                }

                if (!await EnterHouseAndSellAsync(target.Name, token))
                    failed++;
            }

            var returnOk = true;
            if (returnToMain)
            {
                token.ThrowIfCancellationRequested();
                if (main == null)
                {
                    Log($"Main character '{Plugin.Config.MainCharacter}' not found in AutoRetainer data - staying on the last character.");
                    returnOk = false;
                }
                else
                {
                    Log($"Returning to main character {main.Name}@{main.World}...");
                    returnOk = await _characterSwitch.SwitchToAsync(main.Name, main.World, token, Log);
                }
            }

            Log($"Preparation done: {targets.Count - failed} succeeded, {failed} failed.");
            success = failed == 0 && returnOk;
        }
        catch (OperationCanceledException)
        {
            Log("Preparation cancelled.");
        }
        catch (Exception ex)
        {
            Log($"✗ Preparation failed: {ex.Message}");
        }
        finally
        {
            CurrentCharacter = null;
            CurrentIndex = 0;
            TotalCount = 0;
            IsRunning = false;
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            cts.Dispose();

            if (started)
            {
                // The option can't be switched off programmatically - remind the user.
                Log("Reminder: turn 'Enable selling items to housing NPC' off again in AutoRetainer.");
                OnFinished?.Invoke(success);
            }

            _completion?.TrySetResult(success);
            _completion = null;
        }
    }

    /// <summary>
    /// Lets AutoRetainer enter the house, stops it before it runs to the workshop, walks to the
    /// housing vendor and lets AutoRetainer sell the items there ("/ays itemsell").
    /// </summary>
    private async Task<bool> EnterHouseAndSellAsync(string characterName, CancellationToken token)
    {
        var startTerritory = await OnMainThreadAsync(() => _clientState.TerritoryType);
        var failedFlag = 0;
        var started = await OnMainThreadAsync(() =>
            _autoRetainer.EnqueueHouseEnterAndSell(() => Interlocked.Exchange(ref failedFlag, 1)));

        if (!started)
        {
            Log("✗ AutoRetainer house-enter IPC could not be called.");
            return false;
        }

        // Wait until the interior has loaded (the territory changes when entering the house).
        var entered = false;
        var enterStart = Environment.TickCount64;
        while (Environment.TickCount64 - enterStart < SellTimeoutMs)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(250, token);

            if (Volatile.Read(ref failedFlag) == 1)
                break;

            if (await OnMainThreadAsync(() => _clientState.TerritoryType != startTerritory))
            {
                entered = true;
                break;
            }
        }

        if (!entered)
        {
            // Left over from a previous run: we may already be inside the house.
            var vendorNearby = await OnMainThreadAsync(() => FindNearestVendor(30f));
            if (vendorNearby != null)
            {
                Log("AutoRetainer found no house entrance, but a vendor is nearby - assuming we are already inside.");
                return await SellAtVendorAsync(vendorNearby, characterName, token);
            }

            Log(Volatile.Read(ref failedFlag) == 1
                ? $"✗ AutoRetainer could not find the house entrance for {characterName}. Is the character standing in front of the house?"
                : $"✗ Timeout waiting for the house to load for {characterName}.");
            await OnMainThreadAsync(() => _autoRetainer.AbortAllTasks());
            return false;
        }

        // Inside now: stop AutoRetainer before it runs past the vendor into the workshop.
        await OnMainThreadAsync(() => _autoRetainer.AbortAllTasks());
        Log("Entered the house - stopped AutoRetainer before it runs to the workshop.");

        if (!await WaitUntilAsync(
                () => _objectTable.LocalPlayer != null && !_condition[ConditionFlag.BetweenAreas],
                30_000, token))
        {
            Log("✗ The house interior did not become ready.");
            return false;
        }
        await Task.Delay(1000, token);

        var vendor = await OnMainThreadAsync(() => FindNearestVendor());
        if (vendor == null)
        {
            Log("✗ No housing vendor (NPC that sells items) found inside the house.");
            return false;
        }

        return await SellAtVendorAsync(vendor, characterName, token);
    }

    /// <summary>Walks to the vendor and lets AutoRetainer run the actual NPC sale.</summary>
    private async Task<bool> SellAtVendorAsync(IGameObject vendor, string characterName, CancellationToken token)
    {
        await WalkIntoRangeAsync(vendor, token);

        if (!await WaitUntilAsync(() => !_autoRetainer.IsBusy(), 30_000, token))
        {
            Log("✗ AutoRetainer is still busy - cannot start the NPC sale.");
            return false;
        }

        await OnMainThreadAsync(() => _autoRetainer.EnqueueVendorItems());
        Log($"Asked AutoRetainer to sell items at the NPC for {characterName}.");

        var start = Environment.TickCount64;
        var sawBusy = false;
        long idleSince = 0;

        while (Environment.TickCount64 - start < SellTimeoutMs)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(500, token);

            var busy = await OnMainThreadAsync(() => _autoRetainer.IsBusy());
            if (busy)
            {
                sawBusy = true;
                idleSince = 0;
            }
            else if (sawBusy)
            {
                idleSince = idleSince == 0 ? Environment.TickCount64 : idleSince;
                if (Environment.TickCount64 - idleSince >= IdleAfterSellMs)
                {
                    Log($"✓ NPC sale finished for {characterName}.");
                    return true;
                }
            }
            else if (Environment.TickCount64 - start > StartBusyTimeoutMs)
            {
                Log("✗ AutoRetainer did not start the NPC sale (no sellable items, vendor out of range or option off?).");
                return false;
            }
        }

        Log($"✗ Timeout waiting for the NPC sale for {characterName}.");
        await OnMainThreadAsync(() => _autoRetainer.AbortAllTasks());
        return false;
    }

    /// <summary>
    /// Finds the nearest housing vendor NPC (the same NPCs AutoRetainer sells to: those linked
    /// to a GilShop) or null.
    /// </summary>
    private IGameObject? FindNearestVendor(float maxDistance = float.MaxValue)
    {
        var player = _objectTable.LocalPlayer;
        if (player == null)
            return null;

        var ids = GetVendorDataIds();
        return _objectTable
            .Where(o => o != null && o.ObjectKind == ObjectKind.EventNpc && ids.Contains(o.BaseId))
            .Where(o => Vector3.Distance(player.Position, o.Position) <= maxDistance)
            .OrderBy(o => Vector3.Distance(player.Position, o.Position))
            .FirstOrDefault();
    }

    /// <summary>Data IDs of NPCs that open a GilShop (same filter AutoRetainer uses).</summary>
    private uint[] GetVendorDataIds()
    {
        _vendorDataIds ??= _dataManager.GetExcelSheet<ENpcBase>()
            .Where(npc => npc.ENpcData.Any(data =>
                (data.Is<PreHandler>() && data.TryGetValue(out PreHandler preHandler) && preHandler.Target.Is<GilShop>())
                || data.Is<GilShop>()
                || (data.Is<TopicSelect>() && data.TryGetValue(out TopicSelect topicSelect)
                    && topicSelect.Shop.Any(shop => shop.Is<GilShop>()))))
            .Select(npc => npc.RowId)
            .ToArray();
        return _vendorDataIds;
    }

    /// <summary>
    /// Walks toward the vendor with vnavmesh (if installed) until within interaction range.
    /// Movement is tracked by distance progress (PathfindInProgress only covers pathfinding,
    /// not walking). Falls back to trying the sale from here when vnavmesh is missing.
    /// </summary>
    private async Task WalkIntoRangeAsync(IGameObject target, CancellationToken token)
    {
        var distance = await OnMainThreadAsync(() => DistanceToLocalPlayer(target));
        if (distance <= VendorInteractDistance)
            return;

        Log($"Vendor is {distance:F1} yalms away - walking into range...");
        if (!await OnMainThreadAsync(() => TryVnavMoveTo(target.Position)))
        {
            Log("vnavmesh is not available or could not find a path - trying to sell from here.");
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
                var current = await OnMainThreadAsync(() => DistanceToLocalPlayer(target));

                if (current <= VendorInteractDistance)
                {
                    await OnMainThreadAsync(StopVnavMove);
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
                    // Not getting closer (no path / blocked) - stop and try the sale anyway.
                    break;
                }
            }
        }
        finally
        {
            await OnMainThreadAsync(StopVnavMove);
        }

        var finalDistance = await OnMainThreadAsync(() => DistanceToLocalPlayer(target));
        Log($"Stopped walking at {finalDistance:F1} yalms - trying to sell anyway.");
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
    /// Matches an exclusion entry: "Name@World" matches exactly, a plain name is kept working
    /// for older entries and matches every world.
    /// </summary>
    private static bool IsExcluded(SubmarineCharacter character, List<string> excluded)
        => CharacterFilter.IsExcluded(character, excluded);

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

    private Task OnMainThreadAsync(System.Action action)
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
        _log.Information($"[Preparation] {message}");
        OnLog?.Invoke(message);
    }
}
