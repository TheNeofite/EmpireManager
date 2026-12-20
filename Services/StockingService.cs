using Dalamud.Plugin.Services;
using EmpireManager.Models;

namespace EmpireManager.Services;

/// <summary>
/// Owns the stocking state (characters, plan, queue) so both the UI and the
/// workflow sequence can drive it.
/// </summary>
public class StockingService
{
    private readonly AutoRetainerService _autoRetainer;
    private readonly InventoryScanService _inventoryScan;
    private readonly ExecutionQueue _queue;
    private readonly IPluginLog _log;

    public List<SubmarineCharacter> Characters { get; } = new();
    public List<StockPlan> Plans { get; } = new();
    public StockStatus Status { get; private set; } = StockStatus.Idle;
    public int CurrentProgress { get; private set; }
    public int TotalProgress { get; private set; }
    public bool IsRunning => _queue.IsRunning;

    public event Action<string>? OnLog;

    private static StockConfig Config => Plugin.Config.Stock;

    public StockingService(
        AutoRetainerService autoRetainer,
        InventoryScanService inventoryScan,
        MannequinService mannequinService,
        IPluginLog log)
    {
        _autoRetainer = autoRetainer;
        _inventoryScan = inventoryScan;
        _log = log;
        _queue = new ExecutionQueue(mannequinService);

        _queue.OnLog += Log;
        _queue.OnQueueCompleted += () =>
        {
            Status = StockStatus.Completed;
            Log("Queue completed!");
        };
        _queue.OnQueueCancelled += () =>
        {
            Status = StockStatus.Cancelled;
            Log("Queue cancelled!");
        };
        _queue.OnProgressChanged += (current, total) =>
        {
            CurrentProgress = current;
            TotalProgress = total;
        };
    }

    /// <summary>Reads the submarine characters from AutoRetainer.</summary>
    public void ScanCharacters()
    {
        Log("Scanning for submarine characters...");
        Status = StockStatus.Scanning;

        Characters.Clear();
        Characters.AddRange(CharacterFilter.Exclude(
            _autoRetainer.GetSubmarineCharacters(),
            Plugin.Config.StockExcludedCharacters ?? new List<string>()));

        Log($"Found {Characters.Count} submarine characters");

        if (Characters.Count > 0)
        {
            Status = StockStatus.Idle;
        }
        else
        {
            Status = StockStatus.Error;
            Log("No submarine characters found. Make sure AutoRetainer is running and characters have submarines enabled.");
        }
    }

    /// <summary>Builds the stock plan from the bag inventory. Returns false when nothing was planned.</summary>
    public bool CreatePlan()
    {
        if (Characters.Count == 0)
        {
            Log("No characters to plan. Scan first!");
            return false;
        }

        Log("Creating stock plan...");
        Status = StockStatus.Planning;
        Plans.Clear();

        var eligible = CharacterFilter
            .Exclude(Characters, Plugin.Config.StockExcludedCharacters ?? new List<string>())
            .Where(c => !AutoRetainerService.IsMainCharacter(c.Name, c.World))
            .ToList();
        var minimumGil = Config.GilOffset + Config.TravelReserve;
        var charsToProcess = eligible
            .Where(c => c.Gil > minimumGil)
            .ToList();

        var skippedForGil = eligible
            .Where(c => c.Gil <= minimumGil)
            .Select(c => $"{c.Name}@{c.World} ({c.Gil:N0} Gil)")
            .ToList();
        if (skippedForGil.Count > 0)
        {
            Log($"{skippedForGil.Count} characters skipped (Gil not above offset {Config.GilOffset:N0} + reserve {Config.TravelReserve:N0} = {minimumGil:N0}): " +
                string.Join(", ", skippedForGil));
        }

        if (charsToProcess.Count == 0)
        {
            Log($"No characters with Gil above {minimumGil:N0} - nothing to plan.");
            Status = StockStatus.Error;
            return false;
        }
        var currentIndex = 0;

        // Scan which equipment pieces are actually in the bags and assign plans to them:
        // one item per slot type per mannequin, leftovers go to the next mannequin.
        var availableBySlot = _inventoryScan.ScanBagEquipmentBySlot();
        if (availableBySlot.Count == 0)
        {
            Log("No equipment pieces found in the bags - nothing to plan.");
            Status = StockStatus.Error;
            return false;
        }

        Log("Equipment in bags: " + string.Join(", ", availableBySlot.OrderBy(kv => kv.Key)
            .Select(kv => $"{SlotDefinitions.GetSlotName(kv.Key)} x{kv.Value}")));

        for (var mannequinIdx = 0; mannequinIdx < Config.MannequinCount && currentIndex < charsToProcess.Count; mannequinIdx++)
        {
            var itemsOnThisMannequin = 0;
            for (var slotIdx = 0; slotIdx < SlotDefinitions.SlotNames.Length && currentIndex < charsToProcess.Count; slotIdx++)
            {
                if (itemsOnThisMannequin >= Config.ItemsPerMannequin)
                    break;

                if (!availableBySlot.TryGetValue(slotIdx, out var count) || count <= 0)
                    continue;

                var chara = charsToProcess[currentIndex];
                var targetPrice = chara.Gil > minimumGil ? chara.Gil - minimumGil : 0;

                Plans.Add(new StockPlan
                {
                    MannequinIndex = mannequinIdx,
                    SlotIndex = slotIdx,
                    SlotName = SlotDefinitions.GetSlotName(slotIdx),
                    Character = chara,
                    TargetPrice = targetPrice
                });

                availableBySlot[slotIdx] = count - 1;
                currentIndex++;
                itemsOnThisMannequin++;
            }
        }

        var leftover = availableBySlot.Values.Sum();
        if (leftover > 0)
        {
            Log($"{leftover} equipment piece(s) stay in the bags - not enough characters, mannequins or free slots.");
        }

        Log($"Created plan with {Plans.Count} items");
        Status = StockStatus.Idle;
        return Plans.Count > 0;
    }

    /// <summary>Runs the queue for all pending plans. Returns true when the queue completed.</summary>
    public async Task<bool> StartAsync()
    {
        var pending = Plans.Where(p => !p.IsCompleted).ToList();
        if (pending.Count == 0)
        {
            Log("No pending items in the plan. Create a plan first!");
            return false;
        }

        Log("Starting stock operation...");
        _queue.Clear();
        _queue.Enqueue(pending);
        Status = StockStatus.Stocking;

        try
        {
            await _queue.StartAsync();
        }
        catch (Exception ex)
        {
            Status = StockStatus.Error;
            Log($"✗ Stock operation failed: {ex.Message}");
            return false;
        }

        return Status == StockStatus.Completed;
    }

    /// <summary>Cancels the running queue after the current item.</summary>
    public void Cancel() => _queue.Cancel();

    /// <summary>Discards the plan and the queue results.</summary>
    public void ClearPlan()
    {
        if (IsRunning)
            return;

        Plans.Clear();
        _queue.Clear();
        Status = StockStatus.Idle;
    }

    private void Log(string message)
    {
        _log.Information(message);
        OnLog?.Invoke(message);
    }
}
