using Dalamud.Plugin.Services;

namespace EmpireManager.Services;

/// <summary>
/// Runs the selected steps of the Gil-consolidation workflow one after another:
/// step 1 Preparation -> step 2 Stock Items -> step 3 Buy Items. Each step is awaited through
/// the service that owns it; a failed or cancelled step stops the workflow (fail-safe).
/// </summary>
public class WorkflowService : IDisposable
{
    private readonly IPluginLog _log;
    private readonly PreparationService _preparation;
    private readonly StockingService _stocking;
    private readonly BuyItemsService _buy;
    private readonly CharacterSwitchService _characterSwitch;
    private readonly AutoRetainerService _autoRetainer;

    private CancellationTokenSource? _cts;

    public bool IsRunning { get; private set; }

    /// <summary>The step currently running (null when idle).</summary>
    public string? CurrentStep { get; private set; }

    public event Action<string>? OnLog;
    public event Action<bool>? OnFinished;

    public WorkflowService(
        IPluginLog log,
        PreparationService preparation,
        StockingService stocking,
        BuyItemsService buy,
        CharacterSwitchService characterSwitch,
        AutoRetainerService autoRetainer)
    {
        _log = log;
        _preparation = preparation;
        _stocking = stocking;
        _buy = buy;
        _characterSwitch = characterSwitch;
        _autoRetainer = autoRetainer;
    }

    public void Start(bool runPreparation, bool runStock, bool runBuy)
    {
        if (IsRunning)
        {
            Log("Workflow is already running.");
            return;
        }

        if (!runPreparation && !runStock && !runBuy)
        {
            Log("No step selected - tick at least one step on the General page.");
            return;
        }

        if (_preparation.IsRunning || _stocking.IsRunning || _buy.IsRunning || _preparation.IsReturningToMain)
        {
            Log("Another action is running - stop it before starting the workflow.");
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        _ = RunAsync(runPreparation, runStock, runBuy, cts);
    }

    public void Stop()
    {
        if (!IsRunning)
            return;

        Log("Stopping workflow...");
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }
        if (_preparation.IsRunning)
            _preparation.Stop();
        if (_stocking.IsRunning)
            _stocking.Cancel();
        if (_buy.IsRunning)
            _buy.Stop();
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }
        _cts = null;
    }

    private async Task RunAsync(bool runPreparation, bool runStock, bool runBuy, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var success = false;
        try
        {
            var steps = new List<string>();
            if (runPreparation) steps.Add("Preparation");
            if (runStock) steps.Add("Stock Items");
            if (runBuy) steps.Add("Buy Items");
            Log("Workflow started: " + string.Join(" → ", steps));

            if (runPreparation && !await RunPreparationAsync(token))
            {
                LogStepFailed("Step 1 (Preparation)", token);
                return;
            }

            // Step 1 always ends on the main character at the apartment mannequins.
            if (runPreparation && !await ReturnToMainAndApartmentAsync(token))
            {
                LogStepFailed("Step 1 (return to the apartment)", token);
                return;
            }

            if (runStock && !await RunStockAsync(token))
            {
                LogStepFailed("Step 2 (Stock Items)", token);
                return;
            }

            if (runBuy && !await RunBuyAsync(token))
            {
                LogStepFailed("Step 3 (Buy Items)", token);
                return;
            }

            success = true;
            Log("✓ Workflow finished.");
        }
        catch (OperationCanceledException)
        {
            Log("Workflow cancelled.");
        }
        catch (Exception ex)
        {
            Log($"✗ Workflow failed: {ex.Message}");
        }
        finally
        {
            CurrentStep = null;
            IsRunning = false;
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            cts.Dispose();
            OnFinished?.Invoke(success);
        }
    }

    /// <summary>
    /// Switches back to the main character (when one is configured) and travels to the apartment
    /// with "/li gil", which enters the house on its own - the mannequins are inside.
    /// </summary>
    private async Task<bool> ReturnToMainAndApartmentAsync(CancellationToken token)
    {
        var main = _autoRetainer.FindMainCharacter();
        if (main != null)
        {
            Log($"Returning to main character {main.Name}@{main.World}...");
            if (!await _characterSwitch.SwitchToAsync(main.Name, main.World, token, Log))
            {
                Log("✗ Could not switch back to the main character.");
                return false;
            }
        }
        else
        {
            Log("No main character selected - staying on the current character.");
        }

        token.ThrowIfCancellationRequested();
        return await _buy.TravelAsync("gil", "apartment", token);
    }

    private void LogStepFailed(string step, CancellationToken token)
        => Log(token.IsCancellationRequested
            ? $"Workflow cancelled in {step}."
            : $"✗ {step} failed - workflow stopped.");

    private async Task<bool> RunPreparationAsync(CancellationToken token)
    {
        CurrentStep = "Step 1 - Preparation";
        Log("── Step 1: Preparation ──");
        var ok = await _preparation.StartAsync(Plugin.Config.ReturnToMainAfterPreparation);
        if (!ok)
            return false;
        token.ThrowIfCancellationRequested();
        return true;
    }

    private async Task<bool> RunStockAsync(CancellationToken token)
    {
        CurrentStep = "Step 2 - Stock Items";
        Log("── Step 2: Stock Items ──");

        // Stocking sells from the bags of the main character. Switch there first when a main
        // character is configured; without one the current character is used.
        var main = _autoRetainer.FindMainCharacter();
        if (main != null)
        {
            if (!await _characterSwitch.SwitchToAsync(main.Name, main.World, token, Log))
            {
                Log("✗ Step 2: could not switch to the main character.");
                return false;
            }
        }
        else
        {
            Log("No main character selected - stocking uses the currently logged in character's bags.");
        }

        token.ThrowIfCancellationRequested();

        // The mannequins are inside the house: "/li gil" enters it on its own (even when not
        // standing in front of the apartment), so always travel there before stocking.
        if (!await _buy.TravelAsync("gil", "apartment", token))
        {
            Log("✗ Step 2: could not travel to the apartment.");
            return false;
        }

        token.ThrowIfCancellationRequested();

        if (_stocking.Characters.Count == 0)
            _stocking.ScanCharacters();
        if (!_stocking.Plans.Any(p => !p.IsCompleted))
            _stocking.CreatePlan();
        if (!_stocking.Plans.Any(p => !p.IsCompleted))
        {
            Log("✗ Step 2: no plan items to stock.");
            return false;
        }

        if (!await _stocking.StartAsync())
            return false;
        token.ThrowIfCancellationRequested();
        return true;
    }

    private async Task<bool> RunBuyAsync(CancellationToken token)
    {
        CurrentStep = "Step 3 - Buy Items";
        Log("── Step 3: Buy Items ──");

        if (_stocking.Plans.Count == 0)
        {
            Log("✗ Step 3: no plan - run step 2 (Stock Items) first.");
            return false;
        }

        var ok = await _buy.StartAsync(_stocking.Plans);
        token.ThrowIfCancellationRequested();
        return ok;
    }

    private void Log(string message)
    {
        _log.Information($"[Workflow] {message}");
        OnLog?.Invoke(message);
    }
}
