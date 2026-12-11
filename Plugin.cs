using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Dalamud.Hooking;
using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using FFXIVClientStructs.FFXIV.Component.Shell;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace ModCommandSwitcher;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string WindowCommand = "/modswitch";
    private const int TemporaryKey = unchecked((int)0xD4C533A1);
    private static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromSeconds(2);
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IGameInteropProvider gameInteropProvider;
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
    private readonly RemoveAllTemporaryModSettings removeAllTemporarySettings;
    private readonly TrySetMod setMod;
    private readonly TryInheritMod inheritMod;
    private readonly TrySetModPriority setModPriority;
    private readonly TrySetModSettings setModSettings;
    private readonly RedrawObject redrawObject;
    private readonly IDisposable redrawnSubscriber;
    private Hook<ShellCommandModule.Delegates.ExecuteCommandInner>? nativeCommandHook;

    private readonly Dictionary<SwitchMember, string> commandIssues = new();
    private readonly Dictionary<string, SwitchMember> registeredCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SwitchGroup> nativeGroupOffCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SwitchGroup, string> groupCommandIssues = new();
    private readonly HashSet<Guid> restoredSelectionsForCollections = [];
    private List<InstalledMod> installedMods = [];
    private string groupFilter = string.Empty;
    private string modSearch = string.Empty;
    private string selectedModDirectory = string.Empty;
    private string activeCollectionName = "Not logged in";
    private string apiStatus = "Checking Penumbra...";
    private string lastAction = "No command has run yet.";
    private string? selectedFolderName;
    private readonly HashSet<string> foldersToExpand = new(StringComparer.OrdinalIgnoreCase);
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
    private bool bypassNativeCommandHook;
    private bool windowCommandRegistered;
    private bool disposed;
    private bool renamePopupRequested;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IGameInteropProvider gameInteropProvider,
        IFramework framework,
        IClientState clientState,
        IObjectTable objectTable,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.gameInteropProvider = gameInteropProvider;
        this.framework = framework;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.log = log;
        this.uiBuilder = pluginInterface.UiBuilder;
        this.configuration = pluginInterface.GetPluginConfig() as PluginConfiguration ?? new PluginConfiguration();
        this.configuration.Folders ??= [];
        this.configuration.FolderParents ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        this.configuration.Groups ??= [];
        var folders = this.configuration.Folders
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => folder.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var configurationVersion = this.configuration.Version;
        var migratedConfiguration = configurationVersion < 12;
        foreach (var group in this.configuration.Groups)
        {
            group.Members ??= [];
            group.GameCommand ??= string.Empty;
            if (configurationVersion < 11)
            {
                group.UsePerModCommands = string.Equals(group.CommandType, "Gear", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(group.CommandType, "Mount", StringComparison.OrdinalIgnoreCase);
                group.CommandType = null;
            }

            // Version 11 intercepted every configured group command. Preserve that behavior for existing users.
            if (configurationVersion == 11 && !group.UsePerModCommands && NormalizeCommand(group.GameCommand).Length > 0)
                group.EnableVanillaFallbackCommand = true;

            if (configurationVersion < 4)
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

            foreach (var member in group.Members)
                member.AfterSwitchCommand ??= string.Empty;

            group.FolderName = group.FolderName?.Trim() ?? string.Empty;
            if (group.FolderName.Length == 0 && configurationVersion < 9)
            {
                group.FolderName = "Unfiled";
                migratedConfiguration = true;
            }

            if (group.FolderName.Length == 0)
                continue;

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
        var folderParents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, parent) in this.configuration.FolderParents)
        {
            var canonicalFolder = folders.FirstOrDefault(candidate => string.Equals(candidate, folder, StringComparison.OrdinalIgnoreCase));
            var canonicalParent = folders.FirstOrDefault(candidate => string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase));
            if (canonicalFolder is null || canonicalParent is null || string.Equals(canonicalFolder, canonicalParent, StringComparison.OrdinalIgnoreCase))
            {
                migratedConfiguration = true;
                continue;
            }

            folderParents[canonicalFolder] = canonicalParent;
            migratedConfiguration |= !string.Equals(folder, canonicalFolder, StringComparison.Ordinal)
                || !string.Equals(parent, canonicalParent, StringComparison.Ordinal);
        }

        foreach (var folder in folderParents.Keys.ToArray())
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { folder };
            var current = folder;
            while (folderParents.TryGetValue(current, out var parent))
            {
                if (!visited.Add(parent))
                {
                    folderParents.Remove(folder);
                    migratedConfiguration = true;
                    break;
                }

                current = parent;
            }
        }

        migratedConfiguration |= folderParents.Count != this.configuration.FolderParents.Count;
        this.configuration.FolderParents = folderParents;
        this.configuration.Version = 12;
        if (migratedConfiguration)
            this.pluginInterface.SavePluginConfig(this.configuration);

        this.getModList = new GetModList(pluginInterface);
        this.getChangedItems = new GetChangedItemAdapterList(pluginInterface);
        this.getCollections = new GetCollections(pluginInterface);
        this.getCollectionForObject = new GetCollectionForObject(pluginInterface);
        this.getModSettings = new GetCurrentModSettingsWithTemp(pluginInterface);
        this.queryTemporarySettings = new QueryTemporaryModSettings(pluginInterface);
        this.removeAllTemporarySettings = new RemoveAllTemporaryModSettings(pluginInterface);
        this.setMod = new TrySetMod(pluginInterface);
        this.inheritMod = new TryInheritMod(pluginInterface);
        this.setModPriority = new TrySetModPriority(pluginInterface);
        this.setModSettings = new TrySetModSettings(pluginInterface);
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
        this.nativeCommandHook?.Dispose();
        this.nativeCommandHook = null;
        this.nativeGroupOffCommands.Clear();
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
                        .Select(changedItem => new ChangedEffect(changedItem.Key))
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
            var affectedItemCount = this.installedMods
                .SelectMany(mod => mod.Effects.Select(effect => effect.Key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            this.apiStatus = effectDataAvailable
                ? $"Connected; {this.installedMods.Count.ToString(CultureInfo.InvariantCulture)} installed mods; {affectedItemCount.ToString(CultureInfo.InvariantCulture)} affected items"
                : $"Connected; {this.installedMods.Count.ToString(CultureInfo.InvariantCulture)} installed mods; changed-item data unavailable";
        }
        catch (Exception ex)
        {
            this.apiStatus = "Penumbra API unavailable";
            this.log.Warning(ex, "Could not read the installed mod list from Penumbra.");
        }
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
        this.nativeGroupOffCommands.Clear();
        this.commandIssues.Clear();
        this.groupCommandIssues.Clear();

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

        var fallbackCandidates = this.configuration.Groups
            .Where(group => !group.UsePerModCommands && group.EnableVanillaFallbackCommand)
            .Select(group => (Group: group, GameCommand: NormalizeCommand(group.GameCommand)))
            .Where(candidate => candidate.GameCommand.Length > 0)
            .ToArray();

        var duplicateFallbackCommands = fallbackCandidates
            .Where(candidate => IsValidCommand(candidate.GameCommand))
            .GroupBy(candidate => candidate.GameCommand, StringComparer.OrdinalIgnoreCase)
            .Where(commandGroup => commandGroup.Count() > 1)
            .SelectMany(commandGroup => commandGroup)
            .Select(candidate => candidate.Group)
            .ToHashSet();

        foreach (var (group, gameCommand) in fallbackCandidates)
        {
            if (!IsValidCommand(gameCommand))
            {
                this.groupCommandIssues[group] = "Use one valid slash command, such as /hum.";
                continue;
            }

            if (duplicateFallbackCommands.Contains(group))
            {
                this.groupCommandIssues[group] = $"{gameCommand} is configured for more than one group; only one group can handle it.";
                continue;
            }

            if (this.registeredCommands.Keys.Any(existing => string.Equals(existing, gameCommand, StringComparison.OrdinalIgnoreCase))
                || this.commandManager.Commands.Keys.Any(existing => string.Equals(existing, gameCommand, StringComparison.OrdinalIgnoreCase)))
            {
                this.groupCommandIssues[group] = $"{gameCommand} is already registered by ModSwitcher or another plugin.";
                continue;
            }

            this.nativeGroupOffCommands.Add(gameCommand, group);
        }

        this.UpdateNativeCommandHook();
    }

    private void UpdateNativeCommandHook()
    {
        if (this.nativeGroupOffCommands.Count == 0)
        {
            this.nativeCommandHook?.Dispose();
            this.nativeCommandHook = null;
            return;
        }

        if (this.nativeCommandHook is not null)
            return;

        try
        {
            this.nativeCommandHook = this.gameInteropProvider.HookFromAddress<ShellCommandModule.Delegates.ExecuteCommandInner>(
                (nint)ShellCommandModule.MemberFunctionPointers.ExecuteCommandInner,
                this.OnExecuteCommandInner);
            this.nativeCommandHook.Enable();
            this.log.Information("Native command interception is active for {CommandCount} configured group command(s).", this.nativeGroupOffCommands.Count);
        }
        catch (Exception ex)
        {
            this.nativeCommandHook?.Dispose();
            this.nativeCommandHook = null;
            foreach (var group in this.nativeGroupOffCommands.Values)
                this.groupCommandIssues[group] = $"Could not intercept its command: {ex.Message}";
            this.nativeGroupOffCommands.Clear();
            this.log.Warning(ex, "Could not hook the game's command dispatcher for group-off commands.");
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
            this.RunGameCommandAfterSwitch(GetPostSwitchCommand(group, target), player, changed);
        }
        catch (Exception ex)
        {
            this.SetAction($"Switch failed: {ex.Message}", warning: true);
            this.log.Warning(ex, "Mod Command Switcher could not apply a switch command.");
        }
    }

    private void OnExecuteCommandInner(ShellCommandModule* shell, Utf8String* command, UIModule* uiModule)
    {
        var hook = this.nativeCommandHook;
        if (hook is null)
            return;

        if (this.bypassNativeCommandHook || command == null)
        {
            hook.Original(shell, command, uiModule);
            return;
        }

        var invokedCommand = NormalizeCommand(command->ToString());
        if (!this.nativeGroupOffCommands.TryGetValue(invokedCommand, out var group)
            || !this.TryActivateNativeGroupOffCommand(group, invokedCommand))
        {
            hook.Original(shell, command, uiModule);
        }
    }

    private bool TryActivateNativeGroupOffCommand(SwitchGroup group, string gameCommand)
    {
        this.log.Information("Native group-off command invoked for {GroupName}: {Command}.", group.Name, gameCommand);

        if (!this.clientState.IsLoggedIn || this.objectTable.LocalPlayer is not { } player)
        {
            this.SetAction("Log in before changing this group's mods.", warning: true);
            return false;
        }

        try
        {
            var collection = this.getCollectionForObject.Invoke(player.ObjectIndex);
            if (!collection.ObjectValid)
            {
                this.SetAction("Penumbra could not resolve the active character collection.", warning: true);
                return false;
            }

            if (!this.ApplyGroupDisabled(group, collection.EffectiveCollection.Id, out var changed, out var error))
            {
                this.SetAction(error, warning: true);
                return false;
            }

            group.LastSelectedCollectionId = collection.EffectiveCollection.Id;
            group.LastSelectedModDirectory = string.Empty;
            this.restoredSelectionsForCollections.Add(collection.EffectiveCollection.Id);
            this.SaveConfiguration();
            this.activeCollectionName = collection.EffectiveCollection.Name;
            this.SetAction($"Disabled mods in {group.Name}; running {gameCommand}.");
            if (!changed)
            {
                this.ExecuteGameCommand(gameCommand);
                return true;
            }

            this.pendingGameCommand = gameCommand;
            this.pendingRedrawActor = player.Address;
            if (!this.RequestRedraw(player))
            {
                this.pendingGameCommand = string.Empty;
                this.pendingRedrawActor = 0;
                this.lastAction += " Redraw failed; running the command anyway.";
                this.ExecuteGameCommand(gameCommand);
            }

            return true;
        }
        catch (Exception ex)
        {
            this.SetAction($"Could not disable mods in {group.Name}: {ex.Message}", warning: true);
            this.log.Warning(ex, "Mod Command Switcher could not disable group {GroupName}.", group.Name);
            return false;
        }
    }

    private bool ApplyGroupSelection(SwitchGroup group, SwitchMember target, Guid collectionId, out bool changed, out string error)
        => this.ApplyGroupStates(group, member => member == target, collectionId, out changed, out error);

    private bool ApplyGroupDisabled(SwitchGroup group, Guid collectionId, out bool changed, out string error)
        => this.ApplyGroupStates(group, static _ => false, collectionId, out changed, out error);

    private bool ApplyGroupStates(
        SwitchGroup group,
        Func<SwitchMember, bool> desiredEnabled,
        Guid collectionId,
        out bool changed,
        out string error)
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
            if (!this.TryReadSwitchState(collectionId, member, desiredEnabled(member), out var state, out error))
                return false;

            states.Add(state);
        }

        changed = states.Any(WillChangeAppearance);
        var applied = new List<SwitchState>();
        foreach (var state in states)
        {
            if (NeedsApplication(state))
                applied.Add(state);

            if (!ApplySwitchState(this, collectionId, state, out error))
            {
                RollBackAppliedStates(this, collectionId, applied);
                return false;
            }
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

        if (existingTemporary is not null)
        {
            error = $"{member.ModName} has temporary settings from {temporarySource}; remove that override before switching its saved enabled state.";
            return false;
        }

        var (currentError, currentValue) = this.getModSettings.Invoke(
            collectionId,
            member.ModDirectory,
            member.ModName,
            ignoreInheritance: false,
            ignoreTemporary: true,
            key: TemporaryKey);
        if (currentError != PenumbraApiEc.Success)
        {
            error = $"Could not read saved settings for {member.ModName}: {currentError}.";
            return false;
        }

        // Penumbra returns Success with null settings when a mod has never had
        // settings assigned in this collection or its inherited collections.
        // Such a mod is effectively disabled with default options until it is
        // configured. Treat that as a valid baseline so one untouched mod does
        // not abort every switch in its group.
        var currentSettings = currentValue ?? (false, 0, new Dictionary<string, List<string>>(), false, false);
        state = new SwitchState(
            member,
            desiredEnabled,
            currentSettings.Item1,
            currentSettings.Item2,
            CloneSettings(currentSettings.Item3),
            currentSettings.Item4);
        return true;
    }

    private static bool WillChangeAppearance(SwitchState state)
        => state.CurrentEnabled != state.DesiredEnabled;

    private static bool NeedsApplication(SwitchState state)
        => state.CurrentEnabled != state.DesiredEnabled;

    private static bool ApplySwitchState(Plugin plugin, Guid collectionId, SwitchState state, out string error)
    {
        error = string.Empty;
        if (!NeedsApplication(state))
            return true;

        return SetEnabledState(plugin, collectionId, state, state.DesiredEnabled, out error);
    }

    private static void RollBackAppliedStates(Plugin plugin, Guid collectionId, IEnumerable<SwitchState> applied)
    {
        foreach (var state in applied.Reverse())
        {
            try
            {
                if (!SetEnabledState(plugin, collectionId, state, state.CurrentEnabled, out var error))
                    plugin.log.Warning("Could not roll back the enabled state for {ModName}: {Error}.", state.Member.ModName, error);
            }
            catch (Exception ex)
            {
                plugin.log.Warning(ex, "Could not roll back the enabled state for {ModName}.", state.Member.ModName);
            }
        }
    }

    private static bool SetEnabledState(Plugin plugin, Guid collectionId, SwitchState state, bool enabled, out string error)
    {
        error = string.Empty;
        var result = plugin.setMod.Invoke(collectionId, state.Member.ModDirectory, enabled, state.Member.ModName);
        if (result == PenumbraApiEc.Success)
            return true;

        if (result != PenumbraApiEc.NothingChanged)
        {
            error = $"Could not switch {state.Member.ModName}: {result}.";
            return false;
        }

        // Penumbra's enabled-state API reports NothingChanged when the requested
        // state matches the inherited value, even if this collection overrides
        // it. Inherit that one flag, then put this mod's own priority/options
        // back so switching never resets the user's selections.
        var inheritResult = plugin.inheritMod.Invoke(collectionId, state.Member.ModDirectory, true, state.Member.ModName);
        if (inheritResult is not PenumbraApiEc.Success and not PenumbraApiEc.NothingChanged)
        {
            error = $"Could not apply the inherited enabled state for {state.Member.ModName}: {inheritResult}.";
            return false;
        }

        if (state.CurrentInherited)
            return true;

        var priorityResult = plugin.setModPriority.Invoke(
            collectionId,
            state.Member.ModDirectory,
            state.CurrentPriority,
            state.Member.ModName);
        if (priorityResult is not PenumbraApiEc.Success and not PenumbraApiEc.NothingChanged)
        {
            error = $"Could not preserve {state.Member.ModName}'s priority: {priorityResult}.";
            return false;
        }

        foreach (var (groupName, optionNames) in state.CurrentSettings)
        {
            var optionResult = plugin.setModSettings.Invoke(
                collectionId,
                state.Member.ModDirectory,
                groupName,
                optionNames,
                state.Member.ModName);
            if (optionResult is not PenumbraApiEc.Success and not PenumbraApiEc.NothingChanged)
            {
                error = $"Could not preserve the {groupName} option for {state.Member.ModName}: {optionResult}.";
                return false;
            }
        }

        return true;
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

        if (!IsValidGameCommand(command))
        {
            this.lastAction += " The optional game command is invalid; use a slash command with optional arguments.";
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
            var previousBypassState = this.bypassNativeCommandHook;
            this.bypassNativeCommandHook = true;
            try
            {
                shell->ExecuteCommandInner(&gameCommand, ui);
            }
            finally
            {
                this.bypassNativeCommandHook = previousBypassState;
            }
        }
        catch (Exception ex)
        {
            this.lastAction = $"The mod switch applied, but the game command failed: {ex.Message}";
            this.log.Warning(ex, "Could not execute optional game command {Command}.", command);
        }
    }

    private void ClearOwnedTemporarySettings()
    {
        var collectionIds = new HashSet<Guid>();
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

            const string description = "Switch mod variants with commands; optionally run an in-game command after each switch.";
            var descriptionWidth = ImGui.CalcTextSize(description).X;
            const string supportButtonLabel = "Support on Ko-fi";
            var style = ImGui.GetStyle();
            var supportButtonWidth = ImGui.CalcTextSize(supportButtonLabel).X + style.FramePadding.X * 2f;
            var rightHeaderWidth = descriptionWidth + style.ItemSpacing.X + supportButtonWidth;
            if (ImGui.GetContentRegionAvail().X >= rightHeaderWidth + style.ItemSpacing.X)
                ImGui.SameLine();
            else
                ImGui.NewLine();

            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - rightHeaderWidth);
            ImGui.TextDisabled(description);
            ImGui.SameLine();
            if (ImGui.Button(supportButtonLabel))
                Dalamud.Utility.Util.OpenLink("https://ko-fi.com/ruthless2kxx");

            ImGui.TextDisabled($"{this.registeredCommands.Count} switch commands registered · {this.lastAction}");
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

        ImGui.TextDisabled("Drop groups onto folders to file them, or into blank space to unfile. Drop folders onto folders to nest them.");
        ImGui.Separator();

        var toolbarHeight = ImGui.GetFrameHeightWithSpacing() + 6f;
        ImGui.BeginChild("GroupTreeEntries", new System.Numerics.Vector2(0, -toolbarHeight), false, ImGuiWindowFlags.None);
        if (this.configuration.Folders.Count == 0 && !this.configuration.Groups.Any(group => group.FolderName.Length == 0))
        {
            ImGui.TextDisabled("Create a folder or group to get started.");
        }
        else
        {
            foreach (var folder in this.GetChildFolders(string.Empty))
            {
                this.DrawFolderSection(folder);
            }

            var rootGroups = this.configuration.Groups
                .Select((group, index) => (Group: group, Index: index))
                .Where(entry => entry.Group.FolderName.Length == 0)
                .Where(entry => this.groupFilter.Length == 0 || this.GroupMatchesFilter(entry.Group))
                .OrderBy(entry => entry.Group.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Group.Name, StringComparer.Ordinal)
                .ThenBy(entry => entry.Index);
            foreach (var entry in rootGroups)
                this.DrawGroupEntry(entry);
        }

        var emptySpace = ImGui.GetContentRegionAvail();
        if (emptySpace.Y > 0)
        {
            ImGui.InvisibleButton("##root-drop-target", new System.Numerics.Vector2(emptySpace.X, emptySpace.Y));
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                this.selectedGroupIndex = -1;
                this.selectedFolderName = null;
            }
            this.AcceptRootNavigationDrop();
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

        var selectedGroupFolder = selectedGroup
            ? this.configuration.Groups[this.selectedGroupIndex].FolderName
            : string.Empty;
        var createFolderTooltip = selectedFolder
            ? $"Create a subfolder inside {this.selectedFolderName}"
            : selectedGroup && selectedGroupFolder.Length > 0
                ? $"Create a subfolder inside {selectedGroupFolder}"
                : "Create a top-level folder";
        if (DrawNavigationIconButton(FontAwesomeIcon.FolderPlus, createFolderTooltip))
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
                    : "Delete the selected folder and move its groups and child folders to its parent. Hold Ctrl+Shift while clicking to confirm."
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

    private void DrawFolderSection(string folderName, bool showAllDescendants = false)
    {
        var allGroups = this.configuration.Groups
            .Select((group, index) => (Group: group, Index: index))
            .Where(entry => string.Equals(entry.Group.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.Group.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Group.Name, StringComparer.Ordinal)
            .ThenBy(entry => entry.Index)
            .ToArray();
        var folderMatches = showAllDescendants || this.groupFilter.Length == 0
            || folderName.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase);
        var childFolders = this.GetChildFolders(folderName);
        var groups = folderMatches || this.groupFilter.Length == 0
            ? allGroups
            : allGroups.Where(entry => GroupMatchesFilter(entry.Group)).ToArray();
        var visibleChildFolders = folderMatches
            ? childFolders
            : childFolders.Where(this.FolderTreeMatchesFilter).ToArray();
        if (!folderMatches && groups.Length == 0 && visibleChildFolders.Length == 0)
            return;

        ImGui.PushID($"folder:{folderName}");
        if (this.foldersToExpand.Remove(folderName)
            || (this.groupFilter.Length > 0 && (folderMatches || groups.Length > 0 || visibleChildFolders.Length > 0)))
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);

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
                ImGui.TextUnformatted($"Move {folderName} inside another folder");
                ImGui.EndDragDropSource();
            }
        }

        if (isOpen)
        {
            foreach (var childFolder in visibleChildFolders)
                this.DrawFolderSection(childFolder, folderMatches);

            foreach (var entry in groups)
                this.DrawGroupEntry(entry);

            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private void DrawGroupEntry((SwitchGroup Group, int Index) entry)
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

    private bool GroupMatchesFilter(SwitchGroup group)
    {
        if (group.Name.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase))
            return true;

        return group.Members.Any(member =>
            member.ModName.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase)
            || member.ModDirectory.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase)
            || member.Command.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase)
            || member.AfterSwitchCommand.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase))
            || group.GameCommand.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase);
    }

    private string[] GetChildFolders(string parentFolder)
        => this.configuration.Folders
            .Where(folder => string.Equals(this.GetFolderParent(folder), parentFolder, StringComparison.OrdinalIgnoreCase))
            .OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase)
            .ThenBy(folder => folder, StringComparer.Ordinal)
            .ToArray();

    private string GetFolderParent(string folderName)
        => this.configuration.FolderParents.TryGetValue(folderName, out var parentFolder)
            ? parentFolder
            : string.Empty;

    private void SetFolderParent(string folderName, string parentFolder)
    {
        if (parentFolder.Length == 0)
            this.configuration.FolderParents.Remove(folderName);
        else
            this.configuration.FolderParents[folderName] = parentFolder;
    }

    private string GetOrCreateUnfiledFolder()
    {
        var folder = this.configuration.Folders.FirstOrDefault(name =>
            string.Equals(name, "Unfiled", StringComparison.OrdinalIgnoreCase));
        if (folder is not null)
        {
            if (this.GetFolderParent(folder).Length > 0)
            {
                this.SetFolderParent(folder, string.Empty);
                this.SaveConfiguration();
                this.lastAction = "Moved Unfiled to the top level.";
            }

            this.ExpandFolderPath(folder);
            return folder;
        }

        this.configuration.Folders.Add("Unfiled");
        this.ExpandFolderPath("Unfiled");
        return "Unfiled";
    }

    private void ExpandFolderPath(string folderName)
    {
        var current = folderName;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (current.Length > 0 && visited.Add(current))
        {
            this.foldersToExpand.Add(current);
            current = this.GetFolderParent(current);
        }
    }

    private bool FolderTreeMatchesFilter(string folderName)
        => folderName.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase)
            || this.configuration.Groups.Any(group =>
                string.Equals(group.FolderName, folderName, StringComparison.OrdinalIgnoreCase)
                && this.GroupMatchesFilter(group))
            || this.GetChildFolders(folderName).Any(this.FolderTreeMatchesFilter);

    private void AcceptRootNavigationDrop()
    {
        if (!ImGui.BeginDragDropTarget())
            return;

        var groupPayload = ImGui.AcceptDragDropPayload("ModCommandSwitcherGroup"u8, ImGuiDragDropFlags.None);
        if (!groupPayload.IsNull && groupPayload.IsDelivery() && groupPayload.DataSize >= sizeof(int))
            this.MoveGroupToFolder(*(int*)groupPayload.Data, string.Empty);

        var folderPayload = ImGui.AcceptDragDropPayload("ModCommandSwitcherFolder"u8, ImGuiDragDropFlags.None);
        if (!folderPayload.IsNull && folderPayload.IsDelivery() && folderPayload.DataSize >= sizeof(int))
            this.MoveFolderToParent(*(int*)folderPayload.Data, string.Empty);

        ImGui.EndDragDropTarget();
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
            this.MoveFolderToParent(*(int*)folderPayload.Data, destinationFolder);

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

        var parentFolder = this.selectedFolderName;
        if (parentFolder is null && this.selectedGroupIndex >= 0 && this.selectedGroupIndex < this.configuration.Groups.Count)
            parentFolder = this.configuration.Groups[this.selectedGroupIndex].FolderName;
        if (parentFolder is not null && !this.configuration.Folders.Contains(parentFolder, StringComparer.OrdinalIgnoreCase))
            parentFolder = null;

        this.configuration.Folders.Add(name);
        this.SetFolderParent(name, parentFolder ?? string.Empty);
        this.ExpandFolderPath(name);
        this.SelectFolder(name);
        this.SaveConfiguration();
        this.lastAction = parentFolder is null
            ? $"Created top-level folder {name}."
            : $"Created folder {name} inside {parentFolder}.";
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
        if (folder is null || (folder.Length > 0 && !this.configuration.Folders.Contains(folder, StringComparer.OrdinalIgnoreCase)))
        {
            folder = this.GetOrCreateUnfiledFolder();
        }

        var group = new SwitchGroup
        {
            Name = name,
            FolderName = folder,
        };
        this.configuration.Groups.Add(group);
        this.selectedGroupIndex = this.configuration.Groups.Count - 1;
        this.selectedFolderName = null;
        this.ExpandFolderPath(folder);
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
        var parentFolder = this.GetFolderParent(folderName);
        var childFolders = this.GetChildFolders(folderName);
        var fallback = parentFolder;
        if (fallback.Length == 0)
        {
            fallback = this.GetChildFolders(string.Empty)
                .FirstOrDefault(folder => !string.Equals(folder, folderName, StringComparison.OrdinalIgnoreCase))
                ?? childFolders.FirstOrDefault()
                ?? string.Empty;
        }

        if (fallback.Length == 0)
        {
            if (string.Equals(folderName, "Unfiled", StringComparison.OrdinalIgnoreCase))
            {
                this.lastAction = "Rename Unfiled or create another folder before removing it.";
                return;
            }

            fallback = this.GetOrCreateUnfiledFolder();
        }

        foreach (var childFolder in childFolders)
            this.SetFolderParent(childFolder, parentFolder);

        foreach (var group in this.configuration.Groups.Where(group =>
                     string.Equals(group.FolderName, folderName, StringComparison.OrdinalIgnoreCase)))
            group.FolderName = fallback;

        this.configuration.FolderParents.Remove(folderName);
        this.configuration.Folders.RemoveAll(folder => string.Equals(folder, folderName, StringComparison.OrdinalIgnoreCase));

        this.SaveConfiguration();
        this.SelectFolder(fallback);
        this.ExpandFolderPath(fallback);
        this.lastAction = $"Removed folder {folderName}; its groups and child folders were moved to {fallback}.";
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

        var parentFolder = this.GetFolderParent(oldName);
        var childFolders = this.GetChildFolders(oldName);
        this.configuration.Folders[folderIndex] = newName;
        this.configuration.FolderParents.Remove(oldName);
        this.SetFolderParent(newName, parentFolder);
        foreach (var childFolder in childFolders)
            this.SetFolderParent(childFolder, newName);
        foreach (var group in this.configuration.Groups.Where(group =>
                     string.Equals(group.FolderName, oldName, StringComparison.OrdinalIgnoreCase)))
            group.FolderName = newName;

        this.SelectFolder(newName);
        this.ExpandFolderPath(newName);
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

        if (folderName.Length > 0 && !this.configuration.Folders.Contains(folderName, StringComparer.OrdinalIgnoreCase))
            return;

        var group = this.configuration.Groups[groupIndex];
        if (string.Equals(group.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
            return;

        group.FolderName = folderName;
        this.SaveConfiguration();
        if (folderName.Length > 0)
            this.ExpandFolderPath(folderName);
        this.lastAction = folderName.Length == 0
            ? $"Moved {group.Name} out of its folder."
            : $"Moved {group.Name} to {folderName}.";
    }

    private void MoveFolderToParent(int sourceFolderIndex, string destinationFolder)
    {
        if (sourceFolderIndex < 0 || sourceFolderIndex >= this.configuration.Folders.Count)
            return;

        var sourceFolder = this.configuration.Folders[sourceFolderIndex];
        if (destinationFolder.Length > 0
            && !this.configuration.Folders.Contains(destinationFolder, StringComparer.OrdinalIgnoreCase))
            return;

        if (string.Equals(sourceFolder, destinationFolder, StringComparison.OrdinalIgnoreCase))
            return;

        if (string.Equals(this.GetFolderParent(sourceFolder), destinationFolder, StringComparison.OrdinalIgnoreCase))
            return;

        var ancestor = destinationFolder;
        while (ancestor.Length > 0)
        {
            if (string.Equals(ancestor, sourceFolder, StringComparison.OrdinalIgnoreCase))
            {
                this.lastAction = "A folder cannot be moved inside itself or one of its subfolders.";
                return;
            }

            ancestor = this.GetFolderParent(ancestor);
        }

        this.SetFolderParent(sourceFolder, destinationFolder);
        this.SaveConfiguration();
        this.ExpandFolderPath(sourceFolder);
        this.lastAction = destinationFolder.Length == 0
            ? $"Moved {sourceFolder} to the top level."
            : $"Moved {sourceFolder} inside {destinationFolder}.";
    }

    private void DeleteGroup(int groupIndex)
    {
        if (groupIndex < 0 || groupIndex >= this.configuration.Groups.Count)
            return;

        var group = this.configuration.Groups[groupIndex];
        this.configuration.Groups.RemoveAt(groupIndex);
        if (this.configuration.Groups.Count == 0)
            this.selectedGroupIndex = -1;
        else if (this.selectedGroupIndex == groupIndex)
            this.selectedGroupIndex = Math.Min(groupIndex, this.configuration.Groups.Count - 1);
        else if (this.selectedGroupIndex > groupIndex)
            --this.selectedGroupIndex;

        this.SaveConfiguration();
        this.RebuildCommandHandlers();
        this.lastAction = $"Deleted switch group {group.Name}.";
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
        var childFolderCount = this.GetChildFolders(selectedFolder).Length;
        ImGui.TextDisabled($"{count} groups · {childFolderCount} subfolders. Deleting this folder moves its groups to its parent and lifts its subfolders up.");
        ImGui.TextWrapped("Right-click to rename. Drag groups onto folders to file them, or drop a group in the empty navigation area to make it top-level. Drag folders onto folders to nest them.");
    }

    private void DrawSelectedGroup()
    {
        if (this.selectedGroupIndex < 0 || this.selectedGroupIndex >= this.configuration.Groups.Count)
            return;

        var group = this.configuration.Groups[this.selectedGroupIndex];
        ImGui.TextDisabled("SWITCH GROUP");
        ImGui.SameLine();
        ImGui.TextUnformatted(group.Name);
        ImGui.Separator();
        this.DrawGroupGameCommand(group);

        this.DrawInstalledModPicker(group);
        ImGui.Separator();

        if (group.Members.Count == 0)
            ImGui.TextDisabled("No mods in this group yet.");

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

            if (group.UsePerModCommands)
            {
                var afterSwitchCommand = member.AfterSwitchCommand;
                ImGui.SetNextItemWidth(420);
                if (ImGui.InputTextWithHint("In-game command after switch", "Enter command...", ref afterSwitchCommand, 256))
                {
                    member.AfterSwitchCommand = afterSwitchCommand;
                    this.SaveConfiguration();
                }

                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    member.AfterSwitchCommand = NormalizeCommand(member.AfterSwitchCommand);
                    this.SaveConfiguration();
                }

                if (member.AfterSwitchCommand.Length > 0 && !IsValidGameCommand(NormalizeCommand(member.AfterSwitchCommand)))
                    ImGui.TextColored(new System.Numerics.Vector4(1f, 0.65f, 0.2f, 1f), "Use a slash command, with optional arguments.");
            }

            if (ImGui.Button("Test switch"))
                this.Activate(member);

            ImGui.SameLine();
            if (ImGui.Button("Remove mod"))
            {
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
                this.lastAction = $"Removed {member.ModName} from {group.Name}.";
            }

            ImGui.PopID();
            ImGui.PopID();
        }

        ImGui.Separator();
    }

    private void DrawGroupGameCommand(SwitchGroup group)
    {
        ImGui.BeginChild("##group-game-command-panel", new System.Numerics.Vector2(-1, 176f), true, ImGuiWindowFlags.None);
        ImGui.TextUnformatted(group.UsePerModCommands ? "Per-mod in-game commands" : "Global in-game command");

        if (!group.UsePerModCommands)
        {
            var command = group.GameCommand;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##group-game-command", "e.g. /hum", ref command, 64))
            {
                group.GameCommand = command;
                this.SaveConfiguration();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                group.GameCommand = NormalizeCommand(group.GameCommand);
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }

            if (group.GameCommand.Length > 0 && !IsValidCommand(NormalizeCommand(group.GameCommand)))
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.35f, 0.35f, 1f), "Use one slash command without arguments, e.g. /hum.");
            else
                ImGui.TextDisabled("Runs after each switch command in this group.");

            if (this.groupCommandIssues.TryGetValue(group, out var issue))
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.65f, 0.2f, 1f), issue);

            var enableVanillaFallback = group.EnableVanillaFallbackCommand;
            if (ImGui.Checkbox("Use vanilla emote upon typing this command", ref enableVanillaFallback))
            {
                group.EnableVanillaFallbackCommand = enableVanillaFallback;
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Typing this command disables every mod in the group, redraws if needed, then runs the vanilla emote.");
        }
        else
        {
            ImGui.TextWrapped("Each mod can run a different command after its switch command.");
            ImGui.TextDisabled("Examples:");
            ImGui.TextWrapped("Gear: /glamour apply Design Name | <me>");
            ImGui.TextWrapped("Mount: /mount \"mount name\"");
            ImGui.TextDisabled("Enter the command below that mod's switch command.");
        }

        ImGui.SetCursorPosY(ImGui.GetWindowHeight() - 34f);
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - 205f));
        var usePerModCommands = group.UsePerModCommands;
        if (ImGui.Checkbox("Use per-mod commands", ref usePerModCommands))
        {
            group.UsePerModCommands = usePerModCommands;
            this.SaveConfiguration();
            this.RebuildCommandHandlers();
        }

        ImGui.EndChild();
    }

    private void DrawInstalledModPicker(SwitchGroup group)
    {
        var availableMods = this.installedMods
            .Where(mod => !group.Members.Any(member => string.Equals(member.ModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var selectedBeforeSearch = availableMods.FirstOrDefault(mod =>
            string.Equals(mod.Directory, this.selectedModDirectory, StringComparison.OrdinalIgnoreCase));
        var preview = selectedBeforeSearch is null
            ? "Search mod by mod name or effected item"
            : selectedBeforeSearch.Name;

        ImGui.SetNextItemWidth(500);
        ImGui.SetNextWindowSizeConstraints(
            new System.Numerics.Vector2(420, 0),
            new System.Numerics.Vector2(600, float.MaxValue));
        if (ImGui.BeginCombo("##mod-picker", preview))
        {
            ImGui.SetNextItemWidth(-1);
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            if (ImGui.InputTextWithHint("##mod-search", "Type a mod name or effected item...", ref this.modSearch, 128))
                this.selectedModDirectory = string.Empty;

            var search = this.modSearch.Trim();
            var matchingMods = availableMods
                .Where(mod => search.Length == 0
                    || mod.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || mod.Directory.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || mod.Effects.Any(effect => effect.Key.Contains(search, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

            if (matchingMods.Length == 0)
                ImGui.TextDisabled("No installed mods match that mod name or effected item.");

            foreach (var mod in matchingMods)
            {
                var matchedEffects = search.Length == 0
                    ? Array.Empty<string>()
                    : mod.Effects
                        .Select(effect => effect.Key)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Where(effect => effect.Contains(search, StringComparison.OrdinalIgnoreCase))
                        .Take(2)
                        .ToArray();
                var matchDescription = matchedEffects.Length == 0
                    ? string.Empty
                    : $"  — {string.Join(", ", matchedEffects)}";
                var label = $"{mod.Name}{matchDescription}##{mod.Directory}";
                var itemWidth = new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X, 0);
                if (ImGui.Selectable(label, string.Equals(this.selectedModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase),
                        ImGuiSelectableFlags.None, itemWidth))
                    this.selectedModDirectory = mod.Directory;
            }

            ImGui.EndCombo();
        }

        var selected = availableMods.FirstOrDefault(mod =>
            string.Equals(mod.Directory, this.selectedModDirectory, StringComparison.OrdinalIgnoreCase));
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
            this.selectedModDirectory = string.Empty;
            this.SaveConfiguration();
            this.RebuildCommandHandlers();
        }

        if (availableMods.Length == 0)
            ImGui.TextDisabled("All installed mods are already in this group.");
    }

    private void SaveConfiguration()
        => this.pluginInterface.SavePluginConfig(this.configuration);

    private static string NormalizeCommand(string command)
    {
        command = command.Trim();
        if (command.Length == 0)
            return string.Empty;

        return command[0] == '/' ? command : $"/{command}";
    }

    private static string GetPostSwitchCommand(SwitchGroup group, SwitchMember member)
        => group.UsePerModCommands ? member.AfterSwitchCommand : group.GameCommand;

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

    private static bool IsValidGameCommand(string command)
    {
        if (command.Length < 2 || command[0] != '/' || command.Any(character => character is '\r' or '\n'))
            return false;

        var commandEnd = command.IndexOfAny([' ', '\t']);
        var commandName = commandEnd < 0 ? command : command[..commandEnd];
        return IsValidCommand(commandName);
    }

    private static Dictionary<string, List<string>> CloneSettings(Dictionary<string, List<string>> settings)
        => settings.ToDictionary(entry => entry.Key, entry => entry.Value.ToList(), StringComparer.Ordinal);

    private sealed record InstalledMod(string Directory, string Name, List<ChangedEffect> Effects);

    private sealed record ChangedEffect(string Key);

    private sealed record SwitchState(
        SwitchMember Member,
        bool DesiredEnabled,
        bool CurrentEnabled,
        int CurrentPriority,
        Dictionary<string, List<string>> CurrentSettings,
        bool CurrentInherited);
}
