using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace EmpireManager.Services;

/// <summary>
/// Service to interact with Lifestream for teleportation.
/// </summary>
public class LifestreamService
{
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pluginInterface;

    public LifestreamService(IPluginLog log, IDalamudPluginInterface pluginInterface)
    {
        _log = log;
        _pluginInterface = pluginInterface;
    }

    /// <summary>
    /// Executes a Lifestream command (e.g. an alias like "fc" or "gil").
    /// IPC signature verified against Lifestream 2.6.2.0: void ExecuteCommand(string arguments).
    /// </summary>
    public void ExecuteCommand(string command)
    {
        try
        {
            var ipc = _pluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand");
            ipc.InvokeAction(command);
            _log.Information($"Lifestream: Executed command '{command}'");
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"Lifestream: Failed to execute command '{command}'");
        }
    }

    /// <summary>
    /// Checks if Lifestream is busy.
    /// </summary>
    public bool IsBusy()
    {
        try
        {
            return _pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy").InvokeFunc();
        }
        catch
        {
            return false;
        }
    }
}