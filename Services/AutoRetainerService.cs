using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using EmpireManager.Models;

namespace EmpireManager.Services;

/// <summary>
/// Service to interact with AutoRetainer via IPC.
/// </summary>
public class AutoRetainerService
{
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commands;

    public AutoRetainerService(IPluginLog log, IDalamudPluginInterface pluginInterface, ICommandManager commands)
    {
        _log = log;
        _pluginInterface = pluginInterface;
        _commands = commands;
    }

    /// <summary>Whether the AutoRetainer plugin is installed and loaded.</summary>
    public bool IsLoaded
    {
        get
        {
            try
            {
                return _pluginInterface.InstalledPlugins.Any(p => p.InternalName == "AutoRetainer" && p.IsLoaded);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Gets all registered character CIDs from AutoRetainer.
    /// </summary>
    public List<ulong> GetRegisteredCharacters()
    {
        try
        {
            return _pluginInterface.GetIpcSubscriber<List<ulong>>("AutoRetainer.GetRegisteredCIDs").InvokeFunc();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to get registered characters from AutoRetainer");
            return new List<ulong>();
        }
    }

    /// <summary>
    /// Gets offline character data for a specific CID.
    /// </summary>
    public OfflineCharacterData? GetOfflineCharacterData(ulong cid)
    {
        try
        {
            return _pluginInterface.GetIpcSubscriber<ulong, OfflineCharacterData>("AutoRetainer.GetOfflineCharacterData").InvokeFunc(cid);
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"Failed to get offline character data for CID {cid}");
            return null;
        }
    }

    /// <summary>
    /// Gets every character AutoRetainer knows (main character included, independent of submarines).
    /// Used for the main character picker.
    /// </summary>
    public List<SubmarineCharacter> GetAllCharacters()
    {
        var result = new List<SubmarineCharacter>();

        try
        {
            foreach (var cid in GetRegisteredCharacters())
            {
                var data = GetOfflineCharacterData(cid);
                if (data == null) continue;

                result.Add(new SubmarineCharacter
                {
                    CID = data.CID,
                    Name = data.Name,
                    World = data.World,
                    Gil = data.Gil,
                    SubmarineCount = data.EnabledSubs?.Count ?? 0
                });
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to get AutoRetainer characters");
        }

        return result;
    }

    /// <summary>
    /// Gets all submarine characters (characters with EnabledSubs.Count > 0).
    /// Excludes the main character configured in the plugin settings.
    /// </summary>
    public List<SubmarineCharacter> GetSubmarineCharacters()
    {
        var result = new List<SubmarineCharacter>();

        try
        {
            var all = GetAllCharacters();
            _log.Information($"AutoRetainer: Found {all.Count} registered characters");

            foreach (var character in all)
            {
                if (IsMainCharacter(character.Name, character.World))
                {
                    _log.Debug($"Excluding main character: {character.Name}@{character.World}");
                    continue;
                }

                // Filter: only characters with submarines
                if (character.SubmarineCount > 0)
                    result.Add(character);
            }

            _log.Information($"AutoRetainer: Found {result.Count} submarine characters (excluding main character)");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to get submarine characters");
        }

        return result;
    }

    /// <summary>
    /// Finds a known AutoRetainer character by "Name@World" (case-insensitive), or null.
    /// A plain name also matches (first hit) for convenience.
    /// </summary>
    public SubmarineCharacter? FindCharacter(string nameWithWorld)
    {
        try
        {
            foreach (var cid in GetRegisteredCharacters())
            {
                var data = GetOfflineCharacterData(cid);
                if (data == null)
                    continue;

                var fullName = $"{data.Name}@{data.World}";
                var matches = nameWithWorld.Contains('@')
                    ? fullName.Equals(nameWithWorld, StringComparison.OrdinalIgnoreCase)
                    : data.Name.Equals(nameWithWorld, StringComparison.OrdinalIgnoreCase);
                if (!matches)
                    continue;

                return new SubmarineCharacter
                {
                    CID = data.CID,
                    Name = data.Name,
                    World = data.World,
                    Gil = data.Gil,
                    SubmarineCount = data.EnabledSubs?.Count ?? 0
                };
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"Failed to find character '{nameWithWorld}' in AutoRetainer data");
        }
        return null;
    }

    /// <summary>The configured main character, or null when none is selected or unknown to AutoRetainer.</summary>
    public SubmarineCharacter? FindMainCharacter()
    {
        var main = Plugin.Config.MainCharacter;
        return string.IsNullOrWhiteSpace(main) ? null : FindCharacter(main);
    }

    /// <summary>
    /// Whether the character is the configured main character. "Name@World" matches exactly,
    /// a plain name matches every world.
    /// </summary>
    public static bool IsMainCharacter(string name, string world)
    {
        var main = Plugin.Config.MainCharacter;
        if (string.IsNullOrWhiteSpace(main))
            return false;

        return CharacterFilter.Matches(name, world, main);
    }

    /// <summary>
    /// Whether AutoRetainer is currently busy with its own tasks (or Lifestream is busy).
    /// IPC: AutoRetainer.PluginState.IsBusy
    /// </summary>
    public bool IsBusy()
    {
        try
        {
            return _pluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.IsBusy").InvokeFunc();
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "AutoRetainer: IsBusy IPC not available");
            return false;
        }
    }

    /// <summary>
    /// Whether AutoRetainer can log in another character right now (title screen ready).
    /// IPC: AutoRetainer.PluginState.CanAutoLogin
    /// </summary>
    public bool CanAutoLogin()
    {
        try
        {
            return _pluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.CanAutoLogin").InvokeFunc();
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "AutoRetainer: CanAutoLogin IPC not available");
            return false;
        }
    }

    /// <summary>
    /// Logs in/out to the character with the given "Name@World" string.
    /// Only works while the title screen is ready (AutoRetainer guards this internally).
    /// IPC: AutoRetainer.PluginState.Relog
    /// </summary>
    public bool Relog(string characterNameWithWorld)
    {
        try
        {
            return _pluginInterface.GetIpcSubscriber<string, bool>("AutoRetainer.PluginState.Relog")
                .InvokeFunc(characterNameWithWorld);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "AutoRetainer: Relog IPC not available");
            return false;
        }
    }

    /// <summary>
    /// Requests a character switch. At the title screen the Relog IPC is used; in game the
    /// "/ays relog Name@World" command is used - that is the same code path as AutoRetainer's
    /// UI button (MultiMode.Relog, which drives Lifestream.ChangeCharacter via its task manager).
    /// The IPC alone cannot switch characters in game: it is gated behind CanAutoLogin().
    /// </summary>
    /// <returns>True when a switch was requested and should be watched for.</returns>
    public bool RequestCharacterSwitch(string characterNameWithWorld)
    {
        if (CanAutoLogin() && Relog(characterNameWithWorld))
        {
            _log.Information($"AutoRetainer: Relog IPC started for {characterNameWithWorld}");
            return true;
        }

        if (!IsLoaded)
            return false;

        _log.Information($"AutoRetainer: Sending '/ays relog {characterNameWithWorld}' (same path as the UI button)");
        _commands.ProcessCommand($"/ays relog {characterNameWithWorld}");
        return true;
    }

    /// <summary>
    /// Asks AutoRetainer to enter the current estate/apartment and run its NPC sale afterwards.
    /// There is no separate IPC for the sale - it is part of the house-enter task and only runs
    /// when "Enable NPC sale" is ticked in AutoRetainer's inventory management settings.
    /// IPC: AutoRetainer.PluginState.EnqueueHET
    /// </summary>
    /// <param name="onFailure">Called by AutoRetainer when no suitable house entrance is found.</param>
    public bool EnqueueHouseEnterAndSell(Action? onFailure = null)
    {
        try
        {
            var ipc = _pluginInterface.GetIpcSubscriber<Action, object>("AutoRetainer.PluginState.EnqueueHET");
            ipc.InvokeAction(onFailure ?? (() => _log.Warning("AutoRetainer: could not find a house entrance to enter")));
            _log.Information("AutoRetainer: Enqueued house enter + NPC sale");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "AutoRetainer: EnqueueHET IPC not available");
            return false;
        }
    }

    /// <summary>
    /// Whether AutoRetainer's "Enable selling items to housing NPC" option is on, or null when
    /// it cannot be read (AutoRetainer not loaded). Only AutoRetainer's default inventory cleanup
    /// settings are visible over IPC - per-character cleanup plans are not exposed.
    /// IPC: AutoRetainer.GetConfig.DefaultIMSettings
    /// </summary>
    public bool? GetNpcSellEnabled()
    {
        try
        {
            var settings = _pluginInterface
                .GetIpcSubscriber<AutoRetainerImSettings>("AutoRetainer.GetConfig.DefaultIMSettings")
                .InvokeFunc();
            return settings.IMEnableNpcSell;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "AutoRetainer: could not read the NPC sale option");
            return null;
        }
    }

    /// <summary>
    /// Whether AutoRetainer's MultiMode is enabled. It must be off while we drive the
    /// character loop ourselves, otherwise both loops fight over the login.
    /// IPC: AutoRetainer.PluginState.GetMultiModeStatus
    /// </summary>
    public bool GetMultiModeStatus()
    {
        try
        {
            return _pluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.GetMultiModeStatus").InvokeFunc();
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "AutoRetainer: GetMultiModeStatus IPC not available");
            return false;
        }
    }

    /// <summary>
    /// Runs AutoRetainer's "/ays itemsell": sells the configured hard-list items at the nearest
    /// housing NPC (or retainer bell). Requires the "Enable selling items to housing NPC" option.
    /// </summary>
    public void EnqueueVendorItems()
    {
        _log.Information("AutoRetainer: Sending '/ays itemsell'");
        _commands.ProcessCommand("/ays itemsell");
    }

    /// <summary>
    /// Aborts all tasks AutoRetainer is currently running.
    /// IPC: AutoRetainer.PluginState.AbortAllTasks
    /// </summary>
    public void AbortAllTasks()
    {
        try
        {
            _pluginInterface.GetIpcSubscriber<object>("AutoRetainer.PluginState.AbortAllTasks").InvokeAction();
            _log.Information("AutoRetainer: Aborted all tasks");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "AutoRetainer: AbortAllTasks IPC not available");
        }
    }
}

/// <summary>
/// Data transfer object for OfflineCharacterData (must match AutoRetainerAPI structure).
/// </summary>
[Serializable]
public class OfflineCharacterData
{
    public ulong CID { get; set; }
    public string Name { get; set; } = "Unknown";
    public string World { get; set; } = "";
    public bool Enabled { get; set; }
    public uint Gil { get; set; }
    public HashSet<string> EnabledSubs { get; set; } = new();
    public HashSet<string> EnabledAirships { get; set; } = new();
    public List<OfflineRetainerData> RetainerData { get; set; } = new();
}

[Serializable]
public class OfflineRetainerData
{
    public string Name { get; set; } = "";
    public bool HasVenture { get; set; }
}

/// <summary>
/// Subset of AutoRetainerAPI's InventoryManagementSettings - only the fields this plugin reads.
/// </summary>
[Serializable]
public class AutoRetainerImSettings
{
    public bool IMEnableNpcSell { get; set; }
}