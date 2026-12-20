using EmpireManager.Models;

namespace EmpireManager.Services;

/// <summary>
/// Queue-based execution system with cancel support and fail-safes.
/// Similar to AutoRetainer's multimode queue.
/// </summary>
public class ExecutionQueue
{
    private readonly Queue<StockPlan> _queue = new();
    private readonly List<StockPlan> _completed = new();
    private readonly List<StockPlan> _failed = new();
    private readonly MannequinService _mannequinService;
    
    private bool _isRunning;
    private bool _isCancelled;
    private StockPlan? _currentItem;
    private CancellationTokenSource? _itemCts;
    private const int STUCK_TIMEOUT_MS = 180000; // Backstop only; every UI wait inside the mannequin service has its own timeout

    public event Action<string>? OnLog;
    public event Action? OnQueueCompleted;
    public event Action? OnQueueCancelled;
    public event Action<int, int>? OnProgressChanged; // Current index, total count

    public bool IsRunning => _isRunning;

    public ExecutionQueue(MannequinService mannequinService)
    {
        _mannequinService = mannequinService;
    }

    /// <summary>
    /// Adds items to the queue.
    /// </summary>
    public void Enqueue(IEnumerable<StockPlan> plans)
    {
        if (_isRunning)
        {
            Log("Cannot enqueue items while the queue is running");
            return;
        }

        var added = 0;
        foreach (var plan in plans)
        {
            _queue.Enqueue(plan);
            added++;
        }
        Log($"Enqueued {added} items ({_queue.Count} waiting)");
        OnProgressChanged?.Invoke(0, _queue.Count + _completed.Count + _failed.Count);
    }

    /// <summary>
    /// Clears the queue.
    /// </summary>
    public void Clear()
    {
        if (_isRunning)
        {
            Log("Cannot clear the queue while it is running");
            return;
        }

        _queue.Clear();
        _completed.Clear();
        _failed.Clear();
        _currentItem = null;
        Log("Queue cleared");
        OnProgressChanged?.Invoke(0, 0);
    }

    /// <summary>
    /// Starts processing the queue.
    /// </summary>
    public async Task StartAsync()
    {
        if (_isRunning)
        {
            Log("Queue is already running");
            return;
        }

        if (_queue.Count == 0)
        {
            Log("Queue is empty");
            return;
        }

        _isRunning = true;
        _isCancelled = false;
        Log($"Starting queue processing ({_queue.Count} items)");

        while (_queue.Count > 0 && !_isCancelled)
        {
            _currentItem = _queue.Dequeue();

            try
            {
                Log($"Processing: {_currentItem}");
                
                // Execute the item with timeout
                var success = await ExecuteWithTimeoutAsync(_currentItem);
                
                if (success)
                {
                    _completed.Add(_currentItem);
                    Log($"✓ Completed: {_currentItem}");
                }
                else
                {
                    _failed.Add(_currentItem);
                    Log($"✗ Failed: {_currentItem}");
                }
            }
            catch (Exception ex)
            {
                _failed.Add(_currentItem);
                Log($"✗ Error: {_currentItem} - {ex.Message}");
            }
            finally
            {
                _currentItem = null;
                
                // Small delay between items
                await Task.Delay(500);
                
                OnProgressChanged?.Invoke(_completed.Count + _failed.Count, 
                    _queue.Count + _completed.Count + _failed.Count);
            }
        }

        // Close the mannequin windows (bottom button + SelectString "Quit.") so the next
        // run or the next mannequin starts from a clean state.
        try
        {
            await _mannequinService.CloseMenusAsync();
        }
        catch (Exception ex)
        {
            Log($"Cleanup after queue failed: {ex.Message}");
        }

        _isRunning = false;

        if (_isCancelled)
        {
            Log("Queue cancelled by user");
            OnQueueCancelled?.Invoke();
        }
        else
        {
            Log($"Queue completed: {_completed.Count} succeeded, {_failed.Count} failed");
            OnQueueCompleted?.Invoke();
        }
    }

    /// <summary>
    /// Cancels the current operation: the running item receives a cancellation token through all
    /// of its waits and unwinds immediately; no further items are started.
    /// </summary>
    public void Cancel()
    {
        if (!_isRunning)
        {
            Log("Queue is not running");
            return;
        }

        _isCancelled = true;
        try { _itemCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        Log("Cancelling queue...");
    }

    /// <summary>
    /// Executes an item with a timeout. The timeout cancels the item itself (token flows through
    /// every wait in MannequinService) instead of leaving a stuck task running in the background.
    /// </summary>
    private async Task<bool> ExecuteWithTimeoutAsync(StockPlan plan)
    {
        using var timeoutCts = new CancellationTokenSource();
        using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
        _itemCts = itemCts;
        try
        {
            var timeoutTask = Task.Delay(STUCK_TIMEOUT_MS, itemCts.Token);
            var executionTask = _mannequinService.StockItemAsync(plan, itemCts.Token);

            var completedTask = await Task.WhenAny(executionTask, timeoutTask);

            if (completedTask == timeoutTask)
            {
                if (!timeoutCts.IsCancellationRequested)
                {
                    // Cancelled by the user: the item unwinds through its token; report its result.
                    try { return await executionTask; }
                    catch (OperationCanceledException) { return false; }
                }

                // Real timeout: cancel the item and stop the queue.
                _isCancelled = true;
                timeoutCts.Cancel();
                Log($"Timeout: Item stuck for {STUCK_TIMEOUT_MS}ms");
                try { await executionTask.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* already logged by the item */ }
                return false;
            }

            return await executionTask;
        }
        finally
        {
            _itemCts = null;
        }
    }

    private void Log(string message)
    {
        OnLog?.Invoke(message);
    }
}