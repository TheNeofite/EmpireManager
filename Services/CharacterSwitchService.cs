using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using EmpireManager.Models;

namespace EmpireManager.Services;

/// <summary>
/// Logs characters in and out: AutoRetainer's Relog IPC at the title screen,
/// "/ays relog Name@World" in game (the same path as AutoRetainer's UI button) and
/// Lifestream as fallback. All game/IPC access is marshalled onto the framework thread.
/// </summary>
public class CharacterSwitchService
{
    private const int LoginTimeoutMs = 5 * 60 * 1000;
    private const int SettleAfterLoginMs = 4000;

    private readonly AutoRetainerService _autoRetainer;
    private readonly LifestreamService _lifestream;
    private readonly IObjectTable _objectTable;
    private readonly IClientState _clientState;
    private readonly IFramework _framework;
    private readonly ICondition _condition;

    public CharacterSwitchService(
        AutoRetainerService autoRetainer,
        LifestreamService lifestream,
        IObjectTable objectTable,
        IClientState clientState,
        IFramework framework,
        ICondition condition)
    {
        _autoRetainer = autoRetainer;
        _lifestream = lifestream;
        _objectTable = objectTable;
        _clientState = clientState;
        _framework = framework;
        _condition = condition;
    }

    /// <summary>
    /// Makes sure the given character is logged in, switching via AutoRetainer or Lifestream.
    /// </summary>
    /// <param name="log">Receives the progress messages of the calling feature.</param>
    public async Task<bool> SwitchToAsync(string name, string world, CancellationToken token, Action<string> log)
    {
        var current = await OnMainThreadAsync(GetCurrentCharacter);
        if (current.Name == name
            && (string.IsNullOrEmpty(current.World) || current.World.Equals(world, StringComparison.OrdinalIgnoreCase)))
        {
            log($"{name} is already logged in.");
            // Even when already logged in, never continue during a loading screen.
            await WaitUntilAsync(IsGameReady, 60_000, token);
            return true;
        }

        // Never start a switch while AutoRetainer or Lifestream is still working.
        if (!await WaitUntilAsync(() => !_lifestream.IsBusy() && !_autoRetainer.IsBusy(), 120_000, token))
        {
            log("✗ Lifestream/AutoRetainer stayed busy - cannot switch character.");
            return false;
        }

        var target = $"{name}@{world}";
        var requestedByAr = await OnMainThreadAsync(() => _autoRetainer.RequestCharacterSwitch(target));
        if (requestedByAr)
        {
            // The command is processed on the next frame - verify that a switch actually started.
            var started = await WaitUntilAsync(
                () => _autoRetainer.IsBusy() || _lifestream.IsBusy() || !_clientState.IsLoggedIn,
                10_000, token);
            if (started)
            {
                log($"AutoRetainer character switch to {target} started.");
            }
            else
            {
                log("AutoRetainer did not start the character switch - falling back to Lifestream.");
                requestedByAr = false;
            }
        }

        if (!requestedByAr)
        {
            await OnMainThreadAsync(() => _lifestream.ExecuteCommand(target));
            log($"Lifestream character switch to {target} started.");
        }

        var start = Environment.TickCount64;
        while (Environment.TickCount64 - start < LoginTimeoutMs)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(1000, token);

            var state = await OnMainThreadAsync(() => (
                LoggedIn: _clientState.IsLoggedIn,
                PlayerName: _objectTable.LocalPlayer?.Name.TextValue,
                PlayerWorld: GetCurrentCharacter().World,
                StreamBusy: _lifestream.IsBusy(),
                ArBusy: _autoRetainer.IsBusy()));

            if (state.LoggedIn && state.PlayerName == name
                && (string.IsNullOrEmpty(state.PlayerWorld) || state.PlayerWorld.Equals(world, StringComparison.OrdinalIgnoreCase))
                && !state.StreamBusy && !state.ArBusy)
            {
                log($"Logged in as {name}.");
                // Wait for the loading screen after login to finish, then let the zone settle.
                await WaitUntilAsync(IsGameReady, 60_000, token);
                await Task.Delay(SettleAfterLoginMs, token);
                return true;
            }
        }

        log($"✗ Timeout waiting for {name} to log in.");
        return false;
    }

    /// <summary>Waits until AutoRetainer and Lifestream are idle.</summary>
    public async Task<bool> WaitUntilIdleAsync(int timeoutMs, CancellationToken token)
        => await WaitUntilAsync(() => !_lifestream.IsBusy() && !_autoRetainer.IsBusy(), timeoutMs, token);

    /// <summary>Logged in, local player available and not between areas (loading screen finished).</summary>
    private bool IsGameReady()
        => _clientState.IsLoggedIn && _objectTable.LocalPlayer != null
           && !_condition[ConditionFlag.BetweenAreas];

    /// <summary>Name and home world of the logged-in character (null when not logged in).</summary>
    private (string? Name, string? World) GetCurrentCharacter()
    {
        var player = _objectTable.LocalPlayer;
        if (player == null)
            return (null, null);

        var world = player.HomeWorld;
        var worldName = world.RowId != 0 ? world.Value.Name.ToString() : null;
        return (player.Name.TextValue, worldName);
    }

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
}
