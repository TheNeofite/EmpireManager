using Dalamud.Plugin.Services;

namespace EmpireManager.Services;

/// <summary>
/// Diagnostic loop for the MerchantShop purchase window: while enabled and the addon is open it
/// snapshots the hovered node, the checkbox rows, the text nodes and the AtkValues every 250 ms
/// and logs only what changed. Read-only - nothing is clicked. Hovering rows in-game reveals
/// which row belongs to which item and which fields the window uses.
/// </summary>
public class ShopAnalyzerService : IDisposable
{
    private readonly MannequinService _mannequins;
    private readonly IPluginLog _log;
    private CancellationTokenSource? _cts;

    public ShopAnalyzerService(MannequinService mannequins, IPluginLog log)
    {
        _mannequins = mannequins;
        _log = log;
    }

    public bool IsRunning => _cts != null;

    /// <summary>Receives every logged line (also written to the Dalamud log).</summary>
    public event Action<string>? OnLog;

    public void Start()
    {
        if (IsRunning)
            return;

        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = Task.Run(() => LoopAsync(cts), cts.Token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void Emit(string message)
    {
        try { _log.Info($"[Analyzer] {message}"); }
        catch { /* plugin is unloading */ }
        try { OnLog?.Invoke(message); }
        catch { /* UI is gone */ }
    }

    private async Task LoopAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        var last = new List<string>();
        var shopOpen = false;
        Emit("started - open the mannequin shop and hover the rows");

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await _mannequins.IsAddonVisibleAsync("MerchantShop"))
                {
                    if (shopOpen)
                        Emit("MerchantShop closed - waiting for it to open again");
                    shopOpen = false;
                    last = new List<string>();
                    await Task.Delay(500, token);
                    continue;
                }

                if (!shopOpen)
                {
                    Emit("MerchantShop open - recording changes");
                    shopOpen = true;
                }

                var snapshot = new List<string>();

                var hover = await _mannequins.GetMerchantShopHoverAsync();
                if (hover != null)
                    snapshot.Add($"hover row {hover.RowIndex}: {hover.NodePath}");

                var rows = await _mannequins.GetMerchantShopRowsAsync();
                snapshot.AddRange(rows.Select(r =>
                    $"row [{r.Index}] x {r.X:F0} y {r.Y:F0} w {r.Width:F0} h {r.Height:F0} " +
                    $"flags {r.Flags} param {r.EventParam}/btn {r.ButtonParam}: " +
                    $"{(string.IsNullOrWhiteSpace(r.Text) ? "(no text)" : r.Text)}"));

                var texts = await _mannequins.GetMerchantShopTextNodesAsync();
                snapshot.AddRange(texts.Select(t =>
                    $"text {(t.Visible ? "vis" : "hid")} x {t.X:F0} y {t.Y:F0}: {t.Text}"));

                snapshot.Add($"values: {await _mannequins.GetAddonValuesTextAsync("MerchantShop")}");

                foreach (var line in snapshot.Except(last))
                    Emit("+ " + line);
                foreach (var line in last.Except(snapshot))
                    Emit("- " + line);

                last = snapshot;
                await Task.Delay(250, token);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        catch (Exception ex)
        {
            Emit($"error: {ex.Message}");
        }
        finally
        {
            Emit("stopped");
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            cts.Dispose();
        }
    }

    public void Dispose() => Stop();
}
