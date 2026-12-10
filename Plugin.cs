using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace ModCommandSwitcher;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string WindowCommand = "/modswitch";
    private const string TemporarySource = "Mod Command Switcher";
    private const int TemporaryKey = unchecked((int)0xD4C533A1);
    private static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromSeconds(2);
    private static readonly string[] EffectCategories =
    [
        "All",
        "Gear",
        "Emotes",
        "Mounts",
        "Companions",
        "Character",
        "Actions",
        "Models & NPCs",
        "World & Housing",
        "Effects & UI",
        "Other",
    ];

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    private readonly IUiBuilder uiBuilder;
    private readonly PluginConfiguration configuration;

    private readonly GetModList getModList;
    private readonly GetChangedItemAdapterList getChangedItems;
    private readonly GetCollections getCollections;
    private readonly GetCollectionForObject getCollectionForObject;
    private readonly GetCurrentModSettingsWithTemp getModSettings;
    private readonly QueryTemporaryModSettings queryTemporarySettings;
    private readonly SetTemporaryModSettings setTemporarySettings;
    private readonly RemoveTemporaryModSettings removeTemporarySettings;
    private readonly RemoveAllTemporaryModSettings removeAllTemporarySettings;
    private readonly RedrawObject redrawObject;
    private readonly IDisposable redrawnSubscriber;

    private readonly Dictionary<SwitchMember, string> commandIssues = new();
    private readonly Dictionary<string, SwitchMember> registeredCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SwitchGroup, string> activeEffectTabByGroup = new();
    private readonly HashSet<Guid> touchedCollections = [];
    private readonly HashSet<Guid> restoredSelectionsForCollections = [];
    private List<InstalledMod> installedMods = [];
    private List<EffectOption> availableEffects = [];
    private string groupFilter = string.Empty;
    private string modSearch = string.Empty;
    private string effectSearch = string.Empty;
    private string selectedModDirectory = string.Empty;
    private string activeCollectionName = "Not logged in";
    private string apiStatus = "Checking Penumbra...";
    private string lastAction = "No command has run yet.";
    private string? selectedFolderName;
    private string? folderToExpand;
    private string newFolderName = string.Empty;
    private string newGroupName = string.Empty;
    private string newFolderError = string.Empty;
    private string newGroupError = string.Empty;
    private string renameOriginalName = string.Empty;
    private string renameDraft = string.Empty;
    private string renameError = string.Empty;
    private string pendingGameCommand = string.Empty;
    private nint pendingRedrawActor;
    private DateTime nextStatusRefresh;
    private int selectedGroupIndex = -1;
    private int renameGroupIndex = -1;
    private bool uiVisible;
    private bool windowCommandRegistered;
    private bool disposed;
    private bool renamePopupRequested;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IFramework framework,
        IClientState clientState,
        IObjectTable objectTable,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.framework = framework;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.log = log;
        this.uiBuilder = pluginInterface.UiBuilder;
        this.configuration = pluginInterface.GetPluginConfig() as PluginConfiguration ?? new PluginConfiguration();
        this.configuration.Folders ??= [];
        this.configuration.Groups ??= [];
        var folders = this.configuration.Folders
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => folder.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var migratedConfiguration = this.configuration.Version < 6;
        foreach (var group in this.configuration.Groups)
        {
            group.Members ??= [];
            group.GameCommand ??= string.Empty;
            group.EffectCategory ??= string.Empty;
            group.EffectKey ??= string.Empty;
            if (this.configuration.Version < 4)
            {
                var legacyGameCommands = group.Members
                    .Select(member => NormalizeCommand(member.GameCommand ?? string.Empty))
                    .Where(command => command.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (legacyGameCommands.Length <= 1)
                {
                    if (group.GameCommand.Length == 0 && legacyGameCommands.Length == 1)
                        group.GameCommand = legacyGameCommands[0];

                    foreach (var member in group.Members)
                        member.GameCommand = string.Empty;
                }
            }

            group.FolderName = group.FolderName?.Trim() ?? string.Empty;
            if (group.FolderName.Length == 0)
            {
                group.FolderName = "Unfiled";
                migratedConfiguration = true;
            }

            var canonicalFolder = folders.FirstOrDefault(folder => string.Equals(folder, group.FolderName, StringComparison.OrdinalIgnoreCase));
            if (canonicalFolder is null)
            {
                folders.Add(group.FolderName);
                migratedConfiguration = true;
            }
            else
            {
                migratedConfiguration |= !string.Equals(group.FolderName, canonicalFolder, StringComparison.Ordinal);
                group.FolderName = canonicalFolder;
            }
        }

        this.configuration.Folders = folders;
        this.configuration.Version = 6;
        if (migratedConfiguration)
            this.pluginInterface.SavePluginConfig(this.configuration);

        this.getModList = new GetModList(pluginInterface);
        this.getChangedItems = new GetChangedItemAdapterList(pluginInterface);
        this.getCollections = new GetCollections(pluginInterface);
        this.getCollectionForObject = new GetCollectionForObject(pluginInterface);
        this.getModSettings = new GetCurrentModSettingsWithTemp(pluginInterface);
        this.queryTemporarySettings = new QueryTemporaryModSettings(pluginInterface);
        this.setTemporarySettings = new SetTemporaryModSettings(pluginInterface);
        this.removeTemporarySettings = new RemoveTemporaryModSettings(pluginInterface);
        this.removeAllTemporarySettings = new RemoveAllTemporaryModSettings(pluginInterface);
        this.redrawObject = new RedrawObject(pluginInterface);
        this.redrawnSubscriber = GameObjectRedrawn.Subscriber(pluginInterface, this.OnGameObjectRedrawn);

        this.uiBuilder.Draw += this.DrawUi;
        this.uiBuilder.OpenConfigUi += this.OpenWindow;
        this.uiBuilder.OpenMainUi += this.OpenWindow;
        this.framework.Update += this.OnFrameworkUpdate;

        this.framework.RunOnFrameworkThread(this.InitializeOnFrameworkThread);
    }

    public string Name => "Mod Command Switcher";

    public void Dispose()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        this.framework.Update -= this.OnFrameworkUpdate;
        this.uiBuilder.Draw -= this.DrawUi;
        this.uiBuilder.OpenConfigUi -= this.OpenWindow;
        this.uiBuilder.OpenMainUi -= this.OpenWindow;
        this.redrawnSubscriber.Dispose();

        this.pendingGameCommand = string.Empty;
        this.pendingRedrawActor = 0;
        if (this.framework.IsInFrameworkUpdateThread)
            this.CleanupOnFrameworkThread();
        else
            this.framework.RunOnFrameworkThread(this.CleanupOnFrameworkThread);
    }

    private void InitializeOnFrameworkThread()
    {
        if (this.disposed)
            return;

        this.windowCommandRegistered = this.commandManager.AddHandler(WindowCommand, new CommandInfo(this.OnOpenWindowCommand)
        {
            HelpMessage = "Open Mod Command Switcher.",
        });
        this.ClearOwnedTemporarySettings();
        this.RebuildCommandHandlers();
        this.RefreshRuntimeStatus();
    }

    private void CleanupOnFrameworkThread()
    {
        foreach (var command in this.registeredCommands.Keys.ToArray())
            this.commandManager.RemoveHandler(command);
        this.registeredCommands.Clear();
        if (this.windowCommandRegistered)
            this.commandManager.RemoveHandler(WindowCommand);

        this.ClearOwnedTemporarySettings();
    }

    private void OnOpenWindowCommand(string command, string arguments)
        => this.OpenWindow();

    private void OpenWindow()
    {
        if (!this.uiVisible)
        {
            this.RefreshInstalledMods();
            this.lastAction = "Installed mods and effects refreshed.";
        }

        this.uiVisible = true;
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        if (DateTime.UtcNow < this.nextStatusRefresh)
            return;

        this.nextStatusRefresh = DateTime.UtcNow + StatusRefreshInterval;
        this.RefreshRuntimeStatus();
    }

    private void RefreshInstalledMods()
    {
        try
        {
            var modList = this.getModList.Invoke();
            var effectsByDirectory = new Dictionary<string, List<ChangedEffect>>(StringComparer.OrdinalIgnoreCase);
            var effectDataAvailable = true;
            try
            {
                foreach (var entry in this.getChangedItems.Invoke())
                {
                    effectsByDirectory[entry.ModDirectory] = entry.ChangedItems
                        .Select(changedItem => new ChangedEffect(
                            changedItem.Key,
                            CategorizeEffect(changedItem.Key, changedItem.Value)))
                        .ToList();
                }
            }
            catch (Exception ex)
            {
                effectDataAvailable = false;
                this.log.Warning(ex, "Penumbra returned installed mods but did not provide changed-item data.");
            }

            this.installedMods = modList
                .Select(entry => new InstalledMod(
                    entry.Key,
                    entry.Value,
                    effectsByDirectory.TryGetValue(entry.Key, out var effects) ? effects : []))
                .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(mod => mod.Directory, StringComparer.OrdinalIgnoreCase)
                .ToList();
            this.availableEffects = this.installedMods
                .SelectMany(mod => mod.Effects.Select(effect => (mod.Directory, Effect: effect)))
                .GroupBy(entry => entry.Effect.Key, StringComparer.OrdinalIgnoreCase)
                .Select(entries =>
                {
                    var first = entries.First().Effect;
                    var category = entries
                        .GroupBy(entry => entry.Effect.Category, StringComparer.OrdinalIgnoreCase)
                        .Select(categoryEntries => new
                        {
                            Name = categoryEntries.Key,
                            ModCount = categoryEntries.Select(entry => entry.Directory).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                        })
                        .OrderByDescending(entry => entry.ModCount)
                        .ThenBy(entry => Array.IndexOf(EffectCategories, entry.Name))
                        .First().Name;
                    return new EffectOption(
                        category,
                        first.Key,
                        entries.Select(entry => entry.Directory).Distinct(StringComparer.OrdinalIgnoreCase).Count());
                })
                .OrderBy(effect => Array.IndexOf(EffectCategories, effect.Category))
                .ThenBy(effect => effect.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            this.apiStatus = effectDataAvailable
                ? $"Connected; {this.installedMods.Count.ToString(CultureInfo.InvariantCulture)} installed mods; {this.availableEffects.Count.ToString(CultureInfo.InvariantCulture)} affected items"
                : $"Connected; {this.installedMods.Count.ToString(CultureInfo.InvariantCulture)} installed mods; changed-item data unavailable";
        }
        catch (Exception ex)
        {
            this.apiStatus = "Penumbra API unavailable";
            this.log.Warning(ex, "Could not read the installed mod list from Penumbra.");
        }
    }

    private static string CategorizeEffect(string key, object? value)
    {
        if (key.StartsWith("Emote:", StringComparison.OrdinalIgnoreCase))
            return "Emotes";

        if (key.StartsWith("Action:", StringComparison.OrdinalIgnoreCase))
            return "Actions";

        if (key.Contains("(Mount)", StringComparison.OrdinalIgnoreCase)
            || key.Contains("(Accessory)", StringComparison.OrdinalIgnoreCase))
            return "Mounts";

        if (key.Contains("(Companion)", StringComparison.OrdinalIgnoreCase))
            return "Companions";

        if (key.StartsWith("Equipment Decal", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("All Hats for", StringComparison.OrdinalIgnoreCase)
            || IsEquipmentEffect(value))
            return "Gear";

        if (key.StartsWith("Customization:", StringComparison.OrdinalIgnoreCase)
            || key.Contains("All Eyes", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Au Ra Horns", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Viera Ears", StringComparison.OrdinalIgnoreCase))
            return "Character";

        if (key.Contains("Battle NPC", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Event NPC", StringComparison.OrdinalIgnoreCase)
            || value?.GetType().Name == "ModelChara")
            return "Models & NPCs";

        if (key.Equals("Housing", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Map", StringComparison.OrdinalIgnoreCase)
            || key.Equals("World", StringComparison.OrdinalIgnoreCase))
            return "World & Housing";

        if (key.Equals("Animation", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Sound", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Shader", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Interface", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Font", StringComparison.OrdinalIgnoreCase)
            || key.Equals("LoadingScreen", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Icon:", StringComparison.OrdinalIgnoreCase))
            return "Effects & UI";

        return "Other";
    }

    private static bool IsEquipmentEffect(object? value)
    {
        if (value is null)
            return false;

        var type = value.GetType();
        if (type.Name.Contains("EquipItem", StringComparison.OrdinalIgnoreCase) || type.Name == "Item")
            return true;

        return type.IsGenericType
            && type.GetGenericArguments().Any(argument => argument.Name is "Item" or "EquipItem");
    }

    private void RefreshRuntimeStatus()
    {
        if (!this.clientState.IsLoggedIn || this.objectTable.LocalPlayer is not { } player)
        {
            this.activeCollectionName = "Not logged in";
            return;
        }

        try
        {
            var collection = this.getCollectionForObject.Invoke(player.ObjectIndex);
            this.activeCollectionName = collection.ObjectValid
                ? collection.EffectiveCollection.Name
                : "Could not resolve character collection";
            if (collection.ObjectValid)
            {
                this.apiStatus = "Connected";
                this.RestoreGroupSelections(collection.EffectiveCollection.Id, player);
            }
        }
        catch (Exception ex)
        {
            this.apiStatus = "Penumbra API unavailable";
            this.activeCollectionName = "Could not resolve character collection";
            this.log.Warning(ex, "Could not resolve the local player's Penumbra collection.");
        }
    }

    private void RebuildCommandHandlers()
    {
        foreach (var command in this.registeredCommands.Keys.ToArray())
            this.commandManager.RemoveHandler(command);

        this.registeredCommands.Clear();
        this.commandIssues.Clear();

        var candidates = this.configuration.Groups
            .SelectMany(group => group.Members)
            .Select(member => (Member: member, Command: NormalizeCommand(member.Command)))
            .Where(candidate => candidate.Command.Length > 0)
            .ToArray();

        foreach (var duplicate in candidates.GroupBy(candidate => candidate.Command, StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Count() > 1))
        {
            foreach (var entry in duplicate)
                this.commandIssues[entry.Member] = $"{duplicate.Key} is assigned to more than one mod.";
        }

        foreach (var (member, command) in candidates)
        {
            if (this.commandIssues.ContainsKey(member))
                continue;

            if (!IsValidCommand(command))
            {
                this.commandIssues[member] = "Use one slash command, such as /pose2.";
                continue;
            }

            if (this.commandManager.Commands.Keys.Any(existing => string.Equals(existing, command, StringComparison.OrdinalIgnoreCase)))
            {
                this.commandIssues[member] = $"{command} is already registered by the game or another plugin.";
                continue;
            }

            try
            {
                var added = this.commandManager.AddHandler(command, new CommandInfo((_, _) => this.Activate(member))
                {
                    HelpMessage = $"Switch to {member.ModName} in its configured group.",
                    ShowInHelp = false,
                });
                if (added)
                {
                    this.registeredCommands.Add(command, member);
                    this.log.Information("Registered switch command {Command} for {ModName}.", command, member.ModName);
                }
                else
                {
                    this.commandIssues[member] = $"Could not register {command}.";
                    this.log.Warning("Could not register switch command {Command} for {ModName}.", command, member.ModName);
                }
            }
            catch (Exception ex)
            {
                this.commandIssues[member] = $"Could not register {command}: {ex.Message}";
                this.log.Warning(ex, "Could not register switch command {Command} for {ModName}.", command, member.ModName);
            }
        }
    }

    private void Activate(SwitchMember target)
    {
        this.log.Information("Switch command invoked: {Command} for {ModName}.", target.Command, target.ModName);

        if (!this.clientState.IsLoggedIn || this.objectTable.LocalPlayer is not { } player)
        {
            this.SetAction("Log in before running a switch command.", warning: true);
            return;
        }

        var group = this.configuration.Groups.FirstOrDefault(candidate => candidate.Members.Contains(target));
        if (group is null)
        {
            this.SetAction("This command is no longer assigned to a switch group.", warning: true);
            return;
        }

        try
        {
            var collection = this.getCollectionForObject.Invoke(player.ObjectIndex);
            if (!collection.ObjectValid)
            {
                this.SetAction("Penumbra could not resolve the active character collection.", warning: true);
                return;
            }

            this.touchedCollections.Add(collection.EffectiveCollection.Id);
            if (!this.ApplyGroupSelection(group, target, collection.EffectiveCollection.Id, out var changed, out var error))
            {
                this.SetAction(error, warning: true);
                return;
            }

            group.LastSelectedCollectionId = collection.EffectiveCollection.Id;
            group.LastSelectedModDirectory = target.ModDirectory;
            this.restoredSelectionsForCollections.Add(collection.EffectiveCollection.Id);
            this.SaveConfiguration();
            this.activeCollectionName = collection.EffectiveCollection.Name;
            this.SetAction($"Switched to {target.ModName} in {group.Name}.");
            this.RunGameCommandAfterSwitch(group.GameCommand, player, changed);
        }
        catch (Exception ex)
        {
            this.SetAction($"Switch failed: {ex.Message}", warning: true);
            this.log.Warning(ex, "Mod Command Switcher could not apply a switch command.");
        }
    }

    private bool ApplyGroupSelection(SwitchGroup group, SwitchMember target, Guid collectionId, out bool changed, out string error)
    {
        changed = false;
        error = string.Empty;

        var members = group.Members
            .GroupBy(member => member.ModDirectory, StringComparer.OrdinalIgnoreCase)
            .Select(entries => entries.First())
            .ToArray();
        var states = new List<SwitchState>(members.Length);
        foreach (var member in members)
        {
            if (!this.TryReadSwitchState(collectionId, member, member == target, out var state, out error))
                return false;

            states.Add(state);
        }

        changed = states.Any(WillChangeAppearance);
        var applied = new List<SwitchState>();
        foreach (var state in states)
        {
            if (!ApplySwitchState(this, collectionId, state, out error))
            {
                RollBackAppliedStates(this, collectionId, applied);
                return false;
            }

            if (NeedsApplication(state))
                applied.Add(state);
        }

        return true;
    }

    private void RestoreGroupSelections(Guid collectionId, Dalamud.Game.ClientState.Objects.Types.IGameObject player)
    {
        if (!this.restoredSelectionsForCollections.Add(collectionId))
            return;

        var redrawNeeded = false;
        foreach (var group in this.configuration.Groups)
        {
            if (group.LastSelectedCollectionId != collectionId || string.IsNullOrWhiteSpace(group.LastSelectedModDirectory))
                continue;

            var selected = group.Members.FirstOrDefault(member =>
                string.Equals(member.ModDirectory, group.LastSelectedModDirectory, StringComparison.OrdinalIgnoreCase));
            if (selected is null)
                continue;

            this.touchedCollections.Add(collectionId);
            try
            {
                if (!this.ApplyGroupSelection(group, selected, collectionId, out var changed, out var error))
                {
                    this.log.Warning("Could not restore the selected mod for group {GroupName}: {Error}", group.Name, error);
                    continue;
                }

                redrawNeeded |= changed;
                this.log.Information("Restored {ModName} as the selected mod in group {GroupName}.", selected.ModName, group.Name);
            }
            catch (Exception ex)
            {
                this.log.Warning(ex, "Could not restore the selected mod in group {GroupName}.", group.Name);
            }
        }

        if (redrawNeeded)
            this.RequestRedraw(player);
    }

    private void SetAction(string message, bool warning = false)
    {
        this.lastAction = message;
        if (warning)
            this.log.Warning("{Status}", message);
        else
            this.log.Information("{Status}", message);
    }

    private bool TryReadSwitchState(Guid collectionId, SwitchMember member, bool desiredEnabled, out SwitchState state, out string error)
    {
        state = default!;
        error = string.Empty;

        var temporaryError = this.queryTemporarySettings.Invoke(
            collectionId,
            member.ModDirectory,
            out var existingTemporary,
            out var temporarySource,
            TemporaryKey,
            member.ModName);
        if (temporaryError == PenumbraApiEc.TemporarySettingDisallowed)
        {
            error = $"{member.ModName} has temporary settings owned by another plugin. Remove those first, then retry.";
            return false;
        }

        if (temporaryError != PenumbraApiEc.Success)
        {
            error = $"Could not inspect temporary settings for {member.ModName}: {temporaryError}.";
            return false;
        }

        if (existingTemporary is not null && !string.Equals(temporarySource, TemporarySource, StringComparison.Ordinal))
        {
            error = $"{member.ModName} has temporary settings from {temporarySource}; this group was left unchanged.";
            return false;
        }

        var (baseError, baseValue) = this.getModSettings.Invoke(
            collectionId,
            member.ModDirectory,
            member.ModName,
            ignoreInheritance: false,
            ignoreTemporary: true,
            key: TemporaryKey);
        if (baseError != PenumbraApiEc.Success)
        {
            error = $"Could not read saved settings for {member.ModName}: {baseError}.";
            return false;
        }

        var (currentError, currentValue) = this.getModSettings.Invoke(
            collectionId,
            member.ModDirectory,
            member.ModName,
            ignoreInheritance: false,
            ignoreTemporary: false,
            key: TemporaryKey);
        if (currentError != PenumbraApiEc.Success)
        {
            error = $"Could not read current settings for {member.ModName}: {currentError}.";
            return false;
        }

        // Penumbra returns Success with null settings when a mod has never had
        // settings assigned in this collection or its inherited collections.
        // Such a mod is effectively disabled with default options until it is
        // configured. Treat that as a valid baseline so one untouched mod does
        // not abort every switch in its group.
        var baseSettings = baseValue ?? (false, 0, new Dictionary<string, List<string>>(), false, false);
        var currentSettings = currentValue ??
            (baseSettings.Item1, baseSettings.Item2, CloneSettings(baseSettings.Item3), baseSettings.Item4, baseSettings.Item5);
        state = new SwitchState(
            member,
            desiredEnabled,
            baseSettings.Item1,
            baseSettings.Item2,
            CloneSettings(baseSettings.Item3),
            currentSettings.Item1,
            currentSettings.Item2,
            CloneSettings(currentSettings.Item3),
            existingTemporary,
            temporarySource);
        return true;
    }

    private static bool WillChangeAppearance(SwitchState state)
        => state.CurrentEnabled != state.DesiredEnabled
        || state.CurrentPriority != state.BasePriority
        || !SettingsEqual(state.CurrentSettings, state.BaseSettings);

    private static bool NeedsApplication(SwitchState state)
    {
        if (state.BaseEnabled == state.DesiredEnabled)
            return state.ExistingTemporary is not null;

        if (state.ExistingTemporary is not { } temporary)
            return true;

        return temporary.ForceInherit
            || temporary.Enabled != state.DesiredEnabled
            || temporary.Priority != state.BasePriority
            || !SettingsEqual(temporary.Settings, state.BaseSettings);
    }

    private static bool ApplySwitchState(Plugin plugin, Guid collectionId, SwitchState state, out string error)
    {
        error = string.Empty;
        if (!NeedsApplication(state))
            return true;

        if (state.BaseEnabled == state.DesiredEnabled)
        {
            var result = plugin.removeTemporarySettings.Invoke(
            collectionId,
            state.Member.ModDirectory,
                TemporaryKey,
                state.Member.ModName);
            if (result is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged)
                return true;

            error = $"Could not restore saved settings for {state.Member.ModName}: {result}.";
            return false;
        }

        var options = ToReadOnlySettings(state.BaseSettings);
        var setResult = plugin.setTemporarySettings.Invoke(
            collectionId,
            state.Member.ModDirectory,
            inherit: false,
            enabled: state.DesiredEnabled,
            priority: state.BasePriority,
            settings: options,
            source: TemporarySource,
            key: TemporaryKey,
            modName: state.Member.ModName);
        if (setResult == PenumbraApiEc.Success)
            return true;

        error = $"Could not switch {state.Member.ModName}: {setResult}.";
        return false;
    }

    private static void RollBackAppliedStates(Plugin plugin, Guid collectionId, IEnumerable<SwitchState> applied)
    {
        foreach (var state in applied.Reverse())
        {
            try
            {
                if (state.ExistingTemporary is { } temporary)
                {
                    plugin.setTemporarySettings.Invoke(
                        collectionId,
                        state.Member.ModDirectory,
                        temporary.ForceInherit,
                        temporary.Enabled,
                        temporary.Priority,
                        ToReadOnlySettings(temporary.Settings),
                        state.ExistingTemporarySource,
                        TemporaryKey,
                        state.Member.ModName);
                }
                else
                {
                    plugin.removeTemporarySettings.Invoke(
                        collectionId,
                        state.Member.ModDirectory,
                        TemporaryKey,
                        state.Member.ModName);
                }
            }
            catch (Exception ex)
            {
                plugin.log.Warning(ex, "Could not roll back temporary settings for {ModName}.", state.Member.ModName);
            }
        }
    }

    private void RunGameCommandAfterSwitch(string command, Dalamud.Game.ClientState.Objects.Types.IGameObject player, bool redrawNeeded)
    {
        command = NormalizeCommand(command);
        if (command.Length == 0)
        {
            if (redrawNeeded)
                this.RequestRedraw(player);
            return;
        }

        if (!IsValidCommand(command))
        {
            this.lastAction += " The optional game command is invalid; use one slash command.";
            if (redrawNeeded)
                this.RequestRedraw(player);
            return;
        }

        if (!redrawNeeded)
        {
            this.ExecuteGameCommand(command);
            return;
        }

        this.pendingGameCommand = command;
        this.pendingRedrawActor = player.Address;
        if (!this.RequestRedraw(player))
        {
            this.pendingGameCommand = string.Empty;
            this.pendingRedrawActor = 0;
        }
    }

    private bool RequestRedraw(Dalamud.Game.ClientState.Objects.Types.IGameObject player)
    {
        try
        {
            this.redrawObject.Invoke(player.ObjectIndex, RedrawType.Redraw);
            return true;
        }
        catch (Exception ex)
        {
            this.lastAction += " The mod state changed, but Penumbra could not redraw the character.";
            this.log.Warning(ex, "Could not redraw the local player after a mod switch.");
            return false;
        }
    }

    private void OnGameObjectRedrawn(nint actor, int _)
    {
        if (actor != this.pendingRedrawActor || this.pendingGameCommand.Length == 0)
            return;

        var command = this.pendingGameCommand;
        this.pendingGameCommand = string.Empty;
        this.pendingRedrawActor = 0;
        this.framework.RunOnFrameworkThread(() => this.ExecuteGameCommand(command));
    }

    private void ExecuteGameCommand(string command)
    {
        try
        {
            var shell = RaptureShellModule.Instance();
            var ui = UIModule.Instance();
            if (shell is null || ui is null)
            {
                this.lastAction = "The mod switch applied, but the game command could not run.";
                return;
            }

            using var gameCommand = new Utf8String(command);
            shell->ExecuteCommandInner(&gameCommand, ui);
        }
        catch (Exception ex)
        {
            this.lastAction = $"The mod switch applied, but the game command failed: {ex.Message}";
            this.log.Warning(ex, "Could not execute optional game command {Command}.", command);
        }
    }

    private void ClearOwnedTemporarySettings()
    {
        var collectionIds = this.touchedCollections.ToHashSet();
        try
        {
            collectionIds.UnionWith(this.getCollections.Invoke().Keys);
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "Could not list Penumbra collections while clearing temporary settings.");
        }

        if (this.clientState.IsLoggedIn && this.objectTable.LocalPlayer is { } player)
        {
            try
            {
                var current = this.getCollectionForObject.Invoke(player.ObjectIndex);
                if (current.ObjectValid)
                    collectionIds.Add(current.EffectiveCollection.Id);
            }
            catch (Exception ex)
            {
                this.log.Warning(ex, "Could not resolve the active collection while clearing temporary settings.");
            }
        }

        foreach (var collectionId in collectionIds)
        {
            try
            {
                this.removeAllTemporarySettings.Invoke(collectionId, TemporaryKey);
            }
            catch (Exception ex)
            {
                this.log.Warning(ex, "Could not clear temporary settings in Penumbra collection {CollectionId}.", collectionId);
            }
        }

        this.touchedCollections.Clear();
    }

    private bool RemoveTemporarySettingsForMembers(IEnumerable<SwitchMember> members, IEnumerable<SwitchGroup> groups,
        string actionDescription)
    {
        var collectionIds = this.touchedCollections.ToHashSet();
        foreach (var group in groups)
        {
            if (group.LastSelectedCollectionId is { } collectionId)
                collectionIds.Add(collectionId);
        }

        Dalamud.Game.ClientState.Objects.Types.IGameObject? player = null;
        Guid? activeCollectionId = null;
        if (this.clientState.IsLoggedIn && this.objectTable.LocalPlayer is { } localPlayer)
        {
            player = localPlayer;
            try
            {
                var current = this.getCollectionForObject.Invoke(localPlayer.ObjectIndex);
                if (current.ObjectValid)
                {
                    activeCollectionId = current.EffectiveCollection.Id;
                    collectionIds.Add(current.EffectiveCollection.Id);
                }
            }
            catch (Exception ex)
            {
                this.log.Warning(ex, "Could not resolve the active collection while removing temporary mod settings.");
            }
        }

        var succeeded = true;
        var redrawCurrentCharacter = false;
        foreach (var member in members
                     .GroupBy(member => member.ModDirectory, StringComparer.OrdinalIgnoreCase)
                     .Select(entries => entries.First()))
        {
            foreach (var collectionId in collectionIds)
            {
                try
                {
                    var result = this.removeTemporarySettings.Invoke(
                        collectionId,
                        member.ModDirectory,
                        key: TemporaryKey,
                        modName: member.ModName);
                    if (result == PenumbraApiEc.Success)
                        redrawCurrentCharacter |= activeCollectionId == collectionId;
                    else if (result != PenumbraApiEc.NothingChanged)
                    {
                        succeeded = false;
                        this.log.Warning("Could not clear temporary settings for {ModName} while {ActionDescription}: {ErrorCode}.",
                            member.ModName, actionDescription, result);
                    }
                }
                catch (Exception ex)
                {
                    succeeded = false;
                    this.log.Warning(ex, "Could not clear temporary settings for {ModName} while {ActionDescription}.",
                        member.ModName, actionDescription);
                }
            }
        }

        if (redrawCurrentCharacter && player is not null)
            this.RequestRedraw(player);

        return succeeded;
    }

    private void DrawUi()
    {
        if (!this.uiVisible)
            return;

        ImGui.SetNextWindowSize(new System.Numerics.Vector2(1120, 760), ImGuiCond.FirstUseEver);
        var open = this.uiVisible;
        if (ImGui.Begin("Mod Command Switcher", ref open))
        {
            ImGui.TextDisabled($"Penumbra: {this.apiStatus}    Character collection: {this.activeCollectionName}");
            if (ImGui.SmallButton("Re-register commands"))
            {
                this.RebuildCommandHandlers();
                this.SetAction($"Re-registered {this.registeredCommands.Count} switch commands.");
            }

            ImGui.SameLine();
            ImGui.TextDisabled($"{this.registeredCommands.Count} commands registered · {this.lastAction}");
            ImGui.Separator();

            var available = ImGui.GetContentRegionAvail();
            var leftWidth = Math.Clamp(available.X * 0.28f, 250f, 340f);
            ImGui.BeginChild("GroupTree", new System.Numerics.Vector2(leftWidth, 0), true, ImGuiWindowFlags.None);
            this.DrawGroupList();
            ImGui.EndChild();

            ImGui.SameLine();
            ImGui.BeginChild("GroupEditor", new System.Numerics.Vector2(0, 0), true, ImGuiWindowFlags.None);
            this.DrawSelectedContent();
            ImGui.EndChild();
        }

        ImGui.End();
        this.uiVisible = open;
    }

    private void DrawGroupList()
    {
        ImGui.TextUnformatted("Groups");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##group-filter", "Filter folders, groups, or mods...", ref this.groupFilter, 128);

        ImGui.TextDisabled("Drag groups onto folders to move them. Drag folders onto folders to merge them.");
        ImGui.Separator();

        var toolbarHeight = ImGui.GetFrameHeightWithSpacing() + 6f;
        ImGui.BeginChild("GroupTreeEntries", new System.Numerics.Vector2(0, -toolbarHeight), false, ImGuiWindowFlags.None);
        if (this.configuration.Folders.Count == 0)
        {
            ImGui.TextDisabled("Create a folder or group to get started.");
        }
        else
        {
            foreach (var folder in this.configuration.Folders
                         .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(name => name, StringComparer.Ordinal))
            {
                this.DrawFolderSection(folder);
            }
        }

        ImGui.EndChild();
        if (this.renamePopupRequested)
        {
            this.renamePopupRequested = false;
            ImGui.OpenPopup("RenameNavigationItemPopup");
        }
        this.DrawRenamePopup();

        ImGui.Separator();

        var selectedGroup = this.selectedGroupIndex >= 0 && this.selectedGroupIndex < this.configuration.Groups.Count;
        var selectedFolder = !selectedGroup && this.selectedFolderName is not null
            && this.configuration.Folders.Contains(this.selectedFolderName, StringComparer.OrdinalIgnoreCase);
        var cannotDeleteOnlyUnfiled = selectedFolder
            && this.configuration.Folders.Count == 1
            && string.Equals(this.selectedFolderName, "Unfiled", StringComparison.OrdinalIgnoreCase);

        if (DrawNavigationIconButton(FontAwesomeIcon.FolderPlus, "Create folder"))
        {
            this.newFolderName = string.Empty;
            this.newFolderError = string.Empty;
            ImGui.OpenPopup("CreateFolderPopup");
        }

        ImGui.SameLine();
        if (DrawNavigationIconButton(FontAwesomeIcon.Plus, "Create a group in the selected folder"))
        {
            this.newGroupName = string.Empty;
            this.newGroupError = string.Empty;
            ImGui.OpenPopup("CreateGroupPopup");
        }

        ImGui.SameLine();
        var canDelete = selectedGroup || (selectedFolder && !cannotDeleteOnlyUnfiled);
        var deleteTooltip = selectedGroup
            ? "Delete the selected group. Hold Ctrl+Shift while clicking to confirm."
            : selectedFolder
                ? cannotDeleteOnlyUnfiled
                    ? "Create or rename another folder before deleting Unfiled."
                    : "Delete the selected folder and move its groups to another folder. Hold Ctrl+Shift while clicking to confirm."
                : "Select a group or folder to delete it.";
        if (DrawNavigationIconButton(FontAwesomeIcon.Trash, deleteTooltip, !canDelete))
        {
            if (ImGui.GetIO().KeyCtrl && ImGui.GetIO().KeyShift)
            {
                if (selectedGroup)
                    this.DeleteGroup(this.selectedGroupIndex);
                else if (this.selectedFolderName is not null)
                    this.DeleteFolder(this.selectedFolderName);
            }
            else
            {
                this.lastAction = "Hold Ctrl+Shift while clicking Delete to confirm.";
            }
        }

        this.DrawCreateFolderPopup();
        this.DrawCreateGroupPopup();
    }

    private void DrawCreateFolderPopup()
    {
        if (!ImGui.BeginPopup("CreateFolderPopup"))
            return;

        ImGui.SetNextItemWidth(230);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var submit = ImGui.InputTextWithHint("##new-folder-name", "Folder name", ref this.newFolderName, 128,
            ImGuiInputTextFlags.EnterReturnsTrue);
        var hasName = !string.IsNullOrWhiteSpace(this.newFolderName);
        if (submit && hasName && this.CreateFolder(this.newFolderName))
            ImGui.CloseCurrentPopup();

        ImGui.BeginDisabled(!hasName);
        if (ImGui.Button("Create"))
        {
            if (this.CreateFolder(this.newFolderName))
                ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
        if (this.newFolderError.Length > 0)
            ImGui.TextWrapped(this.newFolderError);
        ImGui.EndPopup();
    }

    private void DrawCreateGroupPopup()
    {
        if (!ImGui.BeginPopup("CreateGroupPopup"))
            return;

        ImGui.SetNextItemWidth(230);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var submit = ImGui.InputTextWithHint("##new-group-name", "Group name", ref this.newGroupName, 128,
            ImGuiInputTextFlags.EnterReturnsTrue);
        var hasName = !string.IsNullOrWhiteSpace(this.newGroupName);
        if (submit && hasName && this.CreateGroup(this.newGroupName))
            ImGui.CloseCurrentPopup();

        ImGui.BeginDisabled(!hasName);
        if (ImGui.Button("Create"))
        {
            if (this.CreateGroup(this.newGroupName))
                ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
        if (this.newGroupError.Length > 0)
            ImGui.TextWrapped(this.newGroupError);
        ImGui.EndPopup();
    }

    private void DrawRenamePopup()
    {
        if (!ImGui.BeginPopup("RenameNavigationItemPopup"))
            return;

        ImGui.SetNextItemWidth(230);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var submit = ImGui.InputTextWithHint("##rename-navigation-item", "Enter a new name", ref this.renameDraft, 128,
            ImGuiInputTextFlags.EnterReturnsTrue);
        var hasName = !string.IsNullOrWhiteSpace(this.renameDraft);
        if (submit && hasName && this.CommitNavigationRename())
            ImGui.CloseCurrentPopup();

        ImGui.BeginDisabled(!hasName);
        if (ImGui.Button("Rename"))
        {
            if (this.CommitNavigationRename())
                ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
        if (this.renameError.Length > 0)
            ImGui.TextWrapped(this.renameError);
        ImGui.EndPopup();
    }

    private static bool DrawNavigationIconButton(FontAwesomeIcon icon, string tooltip, bool disabled = false)
    {
        var size = ImGui.GetFrameHeight();
        var framePadding = ImGui.GetStyle().FramePadding;

        ImGui.BeginDisabled(disabled);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new System.Numerics.Vector2(framePadding.Y));
        ImGui.PushFont(UiBuilder.IconFont);
        var clicked = ImGui.Button(((char)icon).ToString(), new System.Numerics.Vector2(size));
        ImGui.PopFont();
        ImGui.PopStyleVar();
        ImGui.EndDisabled();

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tooltip);

        return clicked;
    }

    private void DrawFolderSection(string folderName)
    {
        var allGroups = this.configuration.Groups
            .Select((group, index) => (Group: group, Index: index))
            .Where(entry => string.Equals(entry.Group.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.Group.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Group.Name, StringComparer.Ordinal)
            .ThenBy(entry => entry.Index)
            .ToArray();
        var folderMatches = this.groupFilter.Length == 0
            || folderName.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase);
        var groups = folderMatches || this.groupFilter.Length == 0
            ? allGroups
            : allGroups.Where(entry => GroupMatchesFilter(entry.Group)).ToArray();
        if (!folderMatches && groups.Length == 0)
            return;

        ImGui.PushID($"folder:{folderName}");
        if (this.folderToExpand is not null && string.Equals(this.folderToExpand, folderName, StringComparison.OrdinalIgnoreCase))
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);
            this.folderToExpand = null;
        }
        else if (this.groupFilter.Length > 0 && groups.Length > 0)
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        }

        var flags = ImGuiTreeNodeFlags.SpanAvailWidth;
        if (string.Equals(this.selectedFolderName, folderName, StringComparison.OrdinalIgnoreCase))
            flags |= ImGuiTreeNodeFlags.Selected;
        var isOpen = ImGui.TreeNodeEx($"folder:{folderName}", flags, $"{folderName} ({allGroups.Length})");
        var folderLeftClicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
        var folderRightClicked = ImGui.IsItemClicked(ImGuiMouseButton.Right);
        if (folderLeftClicked || folderRightClicked)
            this.SelectFolder(folderName);

        var folderContextOpen = ImGui.BeginPopupContextItem("FolderContextMenu");
        if (folderContextOpen)
        {
            if (ImGui.MenuItem("Rename"))
                this.StartFolderRename(folderName);
            ImGui.EndPopup();
        }

        if (!folderContextOpen)
        {
            this.AcceptNavigationDrop(folderName);

            if (ImGui.BeginDragDropSource())
            {
                var folderIndex = this.configuration.Folders.FindIndex(folder =>
                    string.Equals(folder, folderName, StringComparison.OrdinalIgnoreCase));
                ImGui.SetDragDropPayload("ModCommandSwitcherFolder"u8, BitConverter.GetBytes(folderIndex), ImGuiCond.Once);
                ImGui.TextUnformatted($"Merge {folderName} into another folder");
                ImGui.EndDragDropSource();
            }
        }

        if (isOpen)
        {
            foreach (var entry in groups)
            {
                ImGui.PushID(entry.Index);
                var label = $"{entry.Group.Name} ({entry.Group.Members.Count})";
                var clicked = ImGui.Selectable(label, this.selectedGroupIndex == entry.Index, ImGuiSelectableFlags.None,
                    new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X, 0));
                var groupRightClicked = ImGui.IsItemClicked(ImGuiMouseButton.Right);
                if (clicked)
                {
                    this.selectedGroupIndex = this.selectedGroupIndex == entry.Index ? -1 : entry.Index;
                    this.selectedFolderName = null;
                }
                else if (groupRightClicked)
                {
                    this.selectedGroupIndex = entry.Index;
                    this.selectedFolderName = null;
                }

                var groupContextOpen = ImGui.BeginPopupContextItem("GroupContextMenu");
                if (groupContextOpen)
                {
                    if (ImGui.MenuItem("Rename"))
                        this.StartGroupRename(entry.Index);
                    ImGui.EndPopup();
                }

                if (!groupContextOpen)
                {
                    this.AcceptNavigationDrop(entry.Group.FolderName);

                    if (ImGui.BeginDragDropSource())
                    {
                        ImGui.SetDragDropPayload("ModCommandSwitcherGroup"u8, BitConverter.GetBytes(entry.Index), ImGuiCond.Once);
                        ImGui.TextUnformatted($"Move {entry.Group.Name} to another folder");
                        ImGui.EndDragDropSource();
                    }
                }

                ImGui.PopID();
            }

            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private bool GroupMatchesFilter(SwitchGroup group)
    {
        if (group.Name.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase))
            return true;

        return group.Members.Any(member =>
            member.ModName.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase)
            || member.ModDirectory.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase)
            || member.Command.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase))
            || group.GameCommand.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase);
    }

    private void AcceptNavigationDrop(string destinationFolder)
    {
        if (!ImGui.BeginDragDropTarget())
            return;

        var groupPayload = ImGui.AcceptDragDropPayload("ModCommandSwitcherGroup"u8, ImGuiDragDropFlags.None);
        if (!groupPayload.IsNull && groupPayload.IsDelivery() && groupPayload.DataSize >= sizeof(int))
            this.MoveGroupToFolder(*(int*)groupPayload.Data, destinationFolder);

        var folderPayload = ImGui.AcceptDragDropPayload("ModCommandSwitcherFolder"u8, ImGuiDragDropFlags.None);
        if (!folderPayload.IsNull && folderPayload.IsDelivery() && folderPayload.DataSize >= sizeof(int))
            this.MergeFolderIntoFolder(*(int*)folderPayload.Data, destinationFolder);

        ImGui.EndDragDropTarget();
    }

    private bool CreateFolder(string requestedName)
    {
        var name = requestedName.Trim();
        if (name.Length == 0)
        {
            this.newFolderError = "Enter a folder name.";
            return false;
        }

        if (this.configuration.Folders.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            this.newFolderError = $"A folder named {name} already exists.";
            return false;
        }

        this.configuration.Folders.Add(name);
        this.folderToExpand = name;
        this.SelectFolder(name);
        this.SaveConfiguration();
        this.lastAction = $"Created folder {name}.";
        return true;
    }

    private bool CreateGroup(string requestedName)
    {
        var name = requestedName.Trim();
        if (name.Length == 0)
        {
            this.newGroupError = "Enter a group name.";
            return false;
        }

        if (this.configuration.Groups.Any(group => string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            this.newGroupError = $"A group named {name} already exists.";
            return false;
        }

        var folder = this.selectedFolderName;
        if (folder is null && this.selectedGroupIndex >= 0 && this.selectedGroupIndex < this.configuration.Groups.Count)
            folder = this.configuration.Groups[this.selectedGroupIndex].FolderName;
        if (folder is null || !this.configuration.Folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            if (this.configuration.Folders.Count == 0)
                this.configuration.Folders.Add("Unfiled");
            folder = this.configuration.Folders.FirstOrDefault(name => string.Equals(name, "Unfiled", StringComparison.OrdinalIgnoreCase))
                ?? this.configuration.Folders.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).First();
        }

        var group = new SwitchGroup
        {
            Name = name,
            FolderName = folder,
        };
        this.configuration.Groups.Add(group);
        this.selectedGroupIndex = this.configuration.Groups.Count - 1;
        this.selectedFolderName = null;
        this.folderToExpand = folder;
        this.SaveConfiguration();
        this.RebuildCommandHandlers();
        this.lastAction = $"Created group {name}.";
        return true;
    }

    private void SelectFolder(string folderName)
    {
        this.selectedFolderName = folderName;
        this.selectedGroupIndex = -1;
    }

    private void StartFolderRename(string folderName)
    {
        this.SelectFolder(folderName);
        this.renameGroupIndex = -1;
        this.renameOriginalName = folderName;
        this.renameDraft = folderName;
        this.renameError = string.Empty;
        this.renamePopupRequested = true;
    }

    private void StartGroupRename(int groupIndex)
    {
        if (groupIndex < 0 || groupIndex >= this.configuration.Groups.Count)
            return;

        this.selectedGroupIndex = groupIndex;
        this.selectedFolderName = null;
        this.renameGroupIndex = groupIndex;
        this.renameOriginalName = this.configuration.Groups[groupIndex].Name;
        this.renameDraft = this.renameOriginalName;
        this.renameError = string.Empty;
        this.renamePopupRequested = true;
    }

    private bool CommitNavigationRename()
        => this.renameGroupIndex >= 0
            ? this.RenameGroup(this.renameGroupIndex, this.renameDraft)
            : this.RenameFolder(this.renameOriginalName, this.renameDraft);

    private void DeleteFolder(string folderName)
    {
        var fallback = this.configuration.Folders
            .Where(folder => !string.Equals(folder, folderName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (fallback is null)
        {
            if (string.Equals(folderName, "Unfiled", StringComparison.OrdinalIgnoreCase))
            {
                this.lastAction = "Rename Unfiled or create another folder before removing it.";
                return;
            }

            fallback = "Unfiled";
            this.configuration.Folders.Add(fallback);
        }

        this.configuration.Folders.RemoveAll(folder => string.Equals(folder, folderName, StringComparison.OrdinalIgnoreCase));
        foreach (var group in this.configuration.Groups.Where(group =>
                     string.Equals(group.FolderName, folderName, StringComparison.OrdinalIgnoreCase)))
            group.FolderName = fallback;

        this.SaveConfiguration();
        this.SelectFolder(fallback);
        this.lastAction = $"Removed folder {folderName}; its groups were moved to {fallback}.";
    }

    private bool RenameFolder(string oldName, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0)
        {
            this.renameError = "Folder names cannot be empty.";
            return false;
        }

        if (this.configuration.Folders.Any(folder =>
                !string.Equals(folder, oldName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(folder, newName, StringComparison.OrdinalIgnoreCase)))
        {
            this.renameError = $"A folder named {newName} already exists.";
            return false;
        }

        var folderIndex = this.configuration.Folders.FindIndex(folder =>
            string.Equals(folder, oldName, StringComparison.OrdinalIgnoreCase));
        if (folderIndex < 0)
            return false;

        if (string.Equals(oldName, newName, StringComparison.Ordinal))
            return true;

        this.configuration.Folders[folderIndex] = newName;
        foreach (var group in this.configuration.Groups.Where(group =>
                     string.Equals(group.FolderName, oldName, StringComparison.OrdinalIgnoreCase)))
            group.FolderName = newName;

        this.SelectFolder(newName);
        this.SaveConfiguration();
        this.lastAction = $"Renamed folder to {newName}.";
        return true;
    }

    private bool RenameGroup(int groupIndex, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0)
        {
            this.renameError = "Group names cannot be empty.";
            return false;
        }

        if (groupIndex < 0 || groupIndex >= this.configuration.Groups.Count)
            return false;

        if (this.configuration.Groups.Where((_, index) => index != groupIndex)
            .Any(group => string.Equals(group.Name, newName, StringComparison.OrdinalIgnoreCase)))
        {
            this.renameError = $"A group named {newName} already exists.";
            return false;
        }

        var group = this.configuration.Groups[groupIndex];
        if (string.Equals(group.Name, newName, StringComparison.Ordinal))
            return true;

        group.Name = newName;
        this.SaveConfiguration();
        this.lastAction = $"Renamed group to {newName}.";
        return true;
    }

    private void MoveGroupToFolder(int groupIndex, string folderName)
    {
        if (groupIndex < 0 || groupIndex >= this.configuration.Groups.Count)
            return;

        var group = this.configuration.Groups[groupIndex];
        if (string.Equals(group.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
            return;

        group.FolderName = folderName;
        this.SaveConfiguration();
        this.lastAction = $"Moved {group.Name} to {folderName}.";
    }

    private void MergeFolderIntoFolder(int sourceFolderIndex, string destinationFolder)
    {
        if (sourceFolderIndex < 0 || sourceFolderIndex >= this.configuration.Folders.Count
            || !this.configuration.Folders.Contains(destinationFolder, StringComparer.OrdinalIgnoreCase))
            return;

        var sourceFolder = this.configuration.Folders[sourceFolderIndex];
        if (string.Equals(sourceFolder, destinationFolder, StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var group in this.configuration.Groups.Where(group =>
                     string.Equals(group.FolderName, sourceFolder, StringComparison.OrdinalIgnoreCase)))
            group.FolderName = destinationFolder;

        this.configuration.Folders.RemoveAt(sourceFolderIndex);
        if (string.Equals(this.selectedFolderName, sourceFolder, StringComparison.OrdinalIgnoreCase))
            this.SelectFolder(destinationFolder);

        this.folderToExpand = destinationFolder;
        this.SaveConfiguration();
        this.lastAction = $"Merged folder {sourceFolder} into {destinationFolder}.";
    }

    private void DeleteGroup(int groupIndex)
    {
        if (groupIndex < 0 || groupIndex >= this.configuration.Groups.Count)
            return;

        var group = this.configuration.Groups[groupIndex];
        var otherGroups = this.configuration.Groups.Where((_, index) => index != groupIndex).ToArray();
        var modsToRestore = group.Members
            .GroupBy(member => member.ModDirectory, StringComparer.OrdinalIgnoreCase)
            .Select(entries => entries.First())
            .Where(member => !otherGroups.Any(other => other.Members.Any(candidate =>
                string.Equals(candidate.ModDirectory, member.ModDirectory, StringComparison.OrdinalIgnoreCase))))
            .ToArray();
        var cleanupSucceeded = this.RemoveTemporarySettingsForMembers(modsToRestore, [group], $"deleting group {group.Name}");

        this.activeEffectTabByGroup.Remove(group);
        this.configuration.Groups.RemoveAt(groupIndex);
        if (this.configuration.Groups.Count == 0)
            this.selectedGroupIndex = -1;
        else if (this.selectedGroupIndex == groupIndex)
            this.selectedGroupIndex = Math.Min(groupIndex, this.configuration.Groups.Count - 1);
        else if (this.selectedGroupIndex > groupIndex)
            --this.selectedGroupIndex;

        this.SaveConfiguration();
        this.RebuildCommandHandlers();
        this.lastAction = cleanupSucceeded
            ? $"Deleted switch group {group.Name}."
            : $"Deleted switch group {group.Name}, but Penumbra could not clear some temporary settings. Check the plugin log.";
    }

    private void DrawSelectedContent()
    {
        if (this.selectedGroupIndex >= 0 && this.selectedGroupIndex < this.configuration.Groups.Count)
        {
            this.DrawSelectedGroup();
            return;
        }

        if (this.selectedFolderName is not null && this.configuration.Folders.Contains(this.selectedFolderName, StringComparer.OrdinalIgnoreCase))
        {
            this.DrawSelectedFolder();
            return;
        }

        ImGui.TextDisabled("SELECT A GROUP");
        ImGui.Separator();
        ImGui.TextWrapped("Choose a group from the folder tree to add mods and edit its commands. Right-click a folder or group in the tree to rename it.");
    }

    private void DrawSelectedFolder()
    {
        var selectedFolder = this.selectedFolderName!;
        ImGui.TextDisabled("FOLDER");
        ImGui.Separator();
        ImGui.TextUnformatted(selectedFolder);

        var count = this.configuration.Groups.Count(group =>
            string.Equals(group.FolderName, selectedFolder, StringComparison.OrdinalIgnoreCase));
        ImGui.TextDisabled($"{count} groups. Removing a folder moves its groups to another folder.");
        ImGui.TextWrapped("Right-click this folder in the navigation pane to rename it. Drag groups onto folders to move them.");
    }

    private void DrawSelectedGroup()
    {
        if (this.selectedGroupIndex < 0 || this.selectedGroupIndex >= this.configuration.Groups.Count)
            return;

        var group = this.configuration.Groups[this.selectedGroupIndex];
        ImGui.TextDisabled("SWITCH GROUP");
        ImGui.Separator();
        ImGui.TextUnformatted(group.Name);
        ImGui.TextDisabled($"Folder: {group.FolderName} · drag this group in the left tree to move it.");
        ImGui.TextWrapped("Choose the affected item below, then add variants that affect it. Each member gets a switch command; the optional game command below runs after any switch in this group.");
        var gameCommand = group.GameCommand;
        ImGui.SetNextItemWidth(240);
        if (ImGui.InputText("Optional game command", ref gameCommand, 64))
        {
            group.GameCommand = gameCommand;
            this.SaveConfiguration();
        }

        ImGui.TextDisabled("For example, set /throw to run it after every mod switch in this group. Leave blank to only switch mods.");
        if (group.GameCommand.Length > 0 && !IsValidCommand(NormalizeCommand(group.GameCommand)))
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.35f, 0.35f, 1f), "Use a single slash command without arguments.");

        var activeEffectCategory = this.DrawEffectSelector(group);
        this.DrawInstalledModPicker(group, activeEffectCategory);
        ImGui.Separator();

        if (group.Members.Count == 0)
            ImGui.TextDisabled("No mods in this group yet. Select an affected item above, then add a matching mod.");

        foreach (var member in group.Members.ToArray())
        {
            ImGui.PushID(this.selectedGroupIndex);
            ImGui.PushID(member.ModDirectory);
            ImGui.Separator();
            ImGui.TextWrapped($"{member.ModName}  ({member.ModDirectory})");

            var command = member.Command;
            ImGui.SetNextItemWidth(240);
            if (ImGui.InputText("Switch command", ref command, 64))
            {
                member.Command = command;
                this.SaveConfiguration();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                member.Command = NormalizeCommand(member.Command);
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }

            if (this.commandIssues.TryGetValue(member, out var issue))
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.65f, 0.2f, 1f), issue);

            if (ImGui.Button("Test switch"))
                this.Activate(member);

            ImGui.SameLine();
            if (ImGui.Button("Remove mod"))
            {
                var stillManagedByAnotherMember = this.configuration.Groups
                    .SelectMany(candidateGroup => candidateGroup.Members)
                    .Any(candidate => !ReferenceEquals(candidate, member)
                        && string.Equals(candidate.ModDirectory, member.ModDirectory, StringComparison.OrdinalIgnoreCase));
                var cleanupSucceeded = stillManagedByAnotherMember
                    || this.RemoveTemporarySettingsForMembers([member], [group], $"removing it from {group.Name}");

                var remainsInGroup = group.Members.Any(candidate => !ReferenceEquals(candidate, member)
                    && string.Equals(candidate.ModDirectory, member.ModDirectory, StringComparison.OrdinalIgnoreCase));
                if (!remainsInGroup
                    && string.Equals(group.LastSelectedModDirectory, member.ModDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    group.LastSelectedModDirectory = string.Empty;
                    group.LastSelectedCollectionId = null;
                }

                group.Members.Remove(member);
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
                this.lastAction = cleanupSucceeded
                    ? $"Removed {member.ModName} from {group.Name}."
                    : $"Removed {member.ModName} from {group.Name}, but Penumbra could not clear its temporary settings. Check the plugin log.";
            }

            ImGui.PopID();
            ImGui.PopID();
        }

        ImGui.Separator();
    }

    private string DrawEffectSelector(SwitchGroup group)
    {
        ImGui.TextDisabled("Choose an affected item to narrow the mod list, or leave it set to All to search every installed mod.");

        ImGui.PushID($"effect-tabs-{this.selectedGroupIndex}");
        var categories = EffectCategories
            .Where(category => category == "All"
                ? this.availableEffects.Count > 0
                : this.availableEffects.Any(effect => string.Equals(effect.Category, category, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var activeCategory = "All";
        if (categories.Length == 0)
        {
            ImGui.TextDisabled("No affected items are available for filtering. The mod list below includes all installed mods.");
        }
        else if (ImGui.BeginTabBar("EffectCategories", ImGuiTabBarFlags.FittingPolicyScroll))
        {
            foreach (var category in categories)
            {
                var effectCount = category == "All"
                    ? this.availableEffects.Count
                    : this.availableEffects.Count(effect => string.Equals(effect.Category, category, StringComparison.OrdinalIgnoreCase));
                if (!ImGui.BeginTabItem($"{category} ({effectCount})"))
                    continue;

                activeCategory = category;
                this.OnEffectTabChanged(group, category);
                ImGui.PushID(category);
                this.DrawAffectedItemCombo(group, category);
                ImGui.PopID();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
        ImGui.PopID();

        if (group.EffectKey.Length > 0)
            ImGui.TextWrapped($"Current group filter: {group.EffectCategory} · {group.EffectKey}");
        else
            ImGui.TextDisabled(activeCategory == "All"
                ? "Current group filter: All installed mods"
                : $"Current group filter: All mods affecting {activeCategory} items");

        return activeCategory;
    }

    private void OnEffectTabChanged(SwitchGroup group, string category)
    {
        if (!this.activeEffectTabByGroup.TryGetValue(group, out var previousCategory))
        {
            this.activeEffectTabByGroup[group] = category;
            return;
        }

        if (string.Equals(previousCategory, category, StringComparison.OrdinalIgnoreCase))
            return;

        this.activeEffectTabByGroup[group] = category;
        this.selectedModDirectory = string.Empty;
        this.modSearch = string.Empty;

        if (category == "All" || group.EffectKey.Length == 0)
            return;

        var selectedEffect = this.availableEffects.FirstOrDefault(effect =>
            string.Equals(effect.Key, group.EffectKey, StringComparison.OrdinalIgnoreCase));
        if (selectedEffect is not null
            && string.Equals(selectedEffect.Category, category, StringComparison.OrdinalIgnoreCase))
            return;

        group.EffectCategory = category;
        group.EffectKey = string.Empty;
        this.SaveConfiguration();
    }

    private void DrawAffectedItemCombo(SwitchGroup group, string category)
    {
        var effects = this.availableEffects
            .Where(effect => category == "All" || string.Equals(effect.Category, category, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var selectedEffect = effects.FirstOrDefault(effect =>
            string.Equals(effect.Key, group.EffectKey, StringComparison.OrdinalIgnoreCase));
        var preview = selectedEffect is null
            ? group.EffectKey.Length == 0 && category == "All"
                ? "All items"
                : "Select an affected item..."
            : $"{selectedEffect.Key} ({selectedEffect.ModCount} mods)";

        ImGui.SetNextItemWidth(460);
        if (ImGui.BeginCombo("Affected item", preview))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##effect-search", "Search affected items...", ref this.effectSearch, 128);
            if (category == "All" && ImGui.Selectable("All items", group.EffectKey.Length == 0))
            {
                group.EffectCategory = "All";
                group.EffectKey = string.Empty;
                this.selectedModDirectory = string.Empty;
                this.modSearch = string.Empty;
                this.SaveConfiguration();
            }

            foreach (var effect in effects)
            {
                if (this.effectSearch.Length > 0
                    && !effect.Key.Contains(this.effectSearch, StringComparison.OrdinalIgnoreCase))
                    continue;

                var label = $"{effect.Key}  ({effect.ModCount} mods)##{effect.Category}:{effect.Key}";
                var isSelected = string.Equals(effect.Key, group.EffectKey, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(label, isSelected, ImGuiSelectableFlags.None,
                        new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X, 0)))
                {
                    group.EffectCategory = effect.Category;
                    group.EffectKey = effect.Key;
                    this.selectedModDirectory = string.Empty;
                    this.modSearch = string.Empty;
                    this.SaveConfiguration();
                }
            }

            ImGui.EndCombo();
        }

        if (group.EffectKey.Length > 0 && selectedEffect is null && category != "All")
            ImGui.TextDisabled($"The current group filter is {group.EffectCategory}. Select an item here to change it.");
        else if (group.EffectKey.Length > 0 && selectedEffect is null)
            ImGui.TextDisabled("The current affected item is no longer reported by installed mods. Refresh the mod list or choose another item.");

        if (group.EffectKey.Length > 0 && selectedEffect is not null)
        {
            var mismatchedMembers = group.Members.Count(member =>
            {
                var mod = this.installedMods.FirstOrDefault(candidate =>
                    string.Equals(candidate.Directory, member.ModDirectory, StringComparison.OrdinalIgnoreCase));
                return mod is not null && !ModAffects(mod, group.EffectKey);
            });
            if (mismatchedMembers > 0)
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.65f, 0.2f, 1f),
                    $"{mismatchedMembers} existing group member(s) do not report this affected item; they remain in the group until removed.");
        }
    }

    private void DrawInstalledModPicker(SwitchGroup group, string category)
    {
        var matchingMods = this.installedMods
            .Where(mod => group.EffectKey.Length > 0
                ? ModAffects(mod, group.EffectKey)
                : category == "All" || mod.Effects.Any(effect =>
                    string.Equals(effect.Category, category, StringComparison.OrdinalIgnoreCase)))
            .Where(mod => !group.Members.Any(member => string.Equals(member.ModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var selected = matchingMods.FirstOrDefault(mod =>
            string.Equals(mod.Directory, this.selectedModDirectory, StringComparison.OrdinalIgnoreCase));
        var preview = selected is null ? "Select a mod..." : selected.Name;

        ImGui.TextDisabled(group.EffectKey.Length == 0
            ? category == "All"
                ? $"{matchingMods.Length} installed mod(s) available."
                : $"{matchingMods.Length} installed mod(s) affecting {category} items."
            : $"{matchingMods.Length} other installed mod(s) affect this item.");
        ImGui.SetNextItemWidth(420);
        ImGui.SetNextWindowSizeConstraints(
            new System.Numerics.Vector2(360, 0),
            new System.Numerics.Vector2(520, float.MaxValue));
        if (ImGui.BeginCombo("Matching mod", preview))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##mod-search", "Filter matching mods...", ref this.modSearch, 128);
            foreach (var mod in matchingMods)
            {
                if (this.modSearch.Length > 0
                    && !mod.Name.Contains(this.modSearch, StringComparison.OrdinalIgnoreCase)
                    && !mod.Directory.Contains(this.modSearch, StringComparison.OrdinalIgnoreCase))
                    continue;

                var label = $"{mod.Name}##{mod.Directory}";
                var itemWidth = new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X, 0);
                if (ImGui.Selectable(label, string.Equals(this.selectedModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase),
                        ImGuiSelectableFlags.None, itemWidth))
                    this.selectedModDirectory = mod.Directory;
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(selected is null);
        var addMod = ImGui.Button("Add mod");
        ImGui.EndDisabled();
        if (addMod && selected is not null)
        {
            group.Members.Add(new SwitchMember
            {
                ModDirectory = selected.Directory,
                ModName = selected.Name,
                Command = string.Empty,
            });
            this.SaveConfiguration();
            this.RebuildCommandHandlers();
        }

        if (matchingMods.Length == 0)
            ImGui.TextDisabled(group.EffectKey.Length == 0
                ? category == "All"
                    ? "No installed mods are available."
                    : $"No installed mods affect {category} items."
                : "No other installed mods report this affected item.");
    }

    private static bool ModAffects(InstalledMod mod, string effectKey)
        => mod.Effects.Any(effect => string.Equals(effect.Key, effectKey, StringComparison.OrdinalIgnoreCase));

    private void SaveConfiguration()
        => this.pluginInterface.SavePluginConfig(this.configuration);

    private static string NormalizeCommand(string command)
    {
        command = command.Trim();
        if (command.Length == 0)
            return string.Empty;

        return command[0] == '/' ? command : $"/{command}";
    }

    private static bool IsValidCommand(string command)
    {
        if (command.Length < 2 || command[0] != '/' || !char.IsAsciiLetter(command[1]))
            return false;

        for (var index = 2; index < command.Length; ++index)
        {
            var character = command[index];
            if (!char.IsAsciiLetterOrDigit(character) && character is not '_' and not '-')
                return false;
        }

        return true;
    }

    private static Dictionary<string, List<string>> CloneSettings(Dictionary<string, List<string>> settings)
        => settings.ToDictionary(entry => entry.Key, entry => entry.Value.ToList(), StringComparer.Ordinal);

    private static Dictionary<string, IReadOnlyList<string>> ToReadOnlySettings(Dictionary<string, List<string>> settings)
        => settings.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<string>)entry.Value.ToArray(), StringComparer.Ordinal);

    private static bool SettingsEqual(Dictionary<string, List<string>> left, Dictionary<string, List<string>> right)
    {
        if (left.Count != right.Count)
            return false;

        foreach (var (group, options) in left)
        {
            if (!right.TryGetValue(group, out var otherOptions)
                || !options.SequenceEqual(otherOptions, StringComparer.Ordinal))
                return false;
        }

        return true;
    }

    private sealed record InstalledMod(string Directory, string Name, List<ChangedEffect> Effects);

    private sealed record ChangedEffect(string Key, string Category);

    private sealed record EffectOption(string Category, string Key, int ModCount);

    private sealed record SwitchState(
        SwitchMember Member,
        bool DesiredEnabled,
        bool BaseEnabled,
        int BasePriority,
        Dictionary<string, List<string>> BaseSettings,
        bool CurrentEnabled,
        int CurrentPriority,
        Dictionary<string, List<string>> CurrentSettings,
        (bool ForceInherit, bool Enabled, int Priority, Dictionary<string, List<string>> Settings)? ExistingTemporary,
        string ExistingTemporarySource);
}
