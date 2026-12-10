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

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    private readonly IUiBuilder uiBuilder;
    private readonly PluginConfiguration configuration;

    private readonly GetModList getModList;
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
    private readonly HashSet<Guid> touchedCollections = [];
    private readonly HashSet<Guid> restoredSelectionsForCollections = [];
    private List<InstalledMod> installedMods = [];
    private string groupFilter = string.Empty;
    private string modSearch = string.Empty;
    private string selectedModDirectory = string.Empty;
    private string activeCollectionName = "Not logged in";
    private string apiStatus = "Checking Penumbra...";
    private string lastAction = "No command has run yet.";
    private string? selectedFolderName;
    private string? folderToExpand;
    private string folderNameDraft = string.Empty;
    private string folderNameDraftTarget = string.Empty;
    private string pendingGameCommand = string.Empty;
    private nint pendingRedrawActor;
    private DateTime nextStatusRefresh;
    private int selectedGroupIndex = -1;
    private bool uiVisible;
    private bool windowCommandRegistered;
    private bool disposed;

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
        var migratedConfiguration = this.configuration.Version < 4;
        foreach (var group in this.configuration.Groups)
        {
            group.Members ??= [];
            group.GameCommand ??= string.Empty;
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
        this.configuration.Version = 4;
        if (migratedConfiguration)
            this.pluginInterface.SavePluginConfig(this.configuration);

        this.getModList = new GetModList(pluginInterface);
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
        this.RefreshInstalledMods();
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
        => this.uiVisible = true;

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
            this.installedMods = this.getModList.Invoke()
                .Select(entry => new InstalledMod(entry.Key, entry.Value))
                .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(mod => mod.Directory, StringComparer.OrdinalIgnoreCase)
                .ToList();
            this.apiStatus = $"Connected; {this.installedMods.Count.ToString(CultureInfo.InvariantCulture)} installed mods";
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

    private void DrawUi()
    {
        if (!this.uiVisible)
            return;

        ImGui.SetNextWindowSize(new System.Numerics.Vector2(1120, 760), ImGuiCond.FirstUseEver);
        var open = this.uiVisible;
        if (ImGui.Begin("Mod Command Switcher", ref open))
        {
            ImGui.TextDisabled($"Penumbra: {this.apiStatus}    Character collection: {this.activeCollectionName}");
            if (ImGui.SmallButton("Refresh mods"))
            {
                this.RefreshInstalledMods();
                this.lastAction = "Installed mod list refreshed.";
            }

            ImGui.SameLine();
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

        if (ImGui.SmallButton("+ Folder"))
            this.CreateFolder();

        ImGui.SameLine();
        if (ImGui.SmallButton("+ Group"))
            this.CreateGroup();

        ImGui.TextDisabled("Drag groups onto folders to move them.");
        ImGui.Separator();

        if (this.configuration.Folders.Count == 0)
        {
            ImGui.TextDisabled("Create a folder or group to get started.");
            return;
        }

        foreach (var folder in this.configuration.Folders
                     .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(name => name, StringComparer.Ordinal))
        {
            this.DrawFolderSection(folder);
        }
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
        if (ImGui.IsItemClicked())
            this.SelectFolder(folderName);
        this.AcceptGroupDrop(folderName);

        if (isOpen)
        {
            foreach (var entry in groups)
            {
                ImGui.PushID(entry.Index);
                var label = $"{entry.Group.Name} ({entry.Group.Members.Count})";
                if (ImGui.Selectable(label, this.selectedGroupIndex == entry.Index, ImGuiSelectableFlags.None,
                        new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X, 0)))
                {
                    this.selectedGroupIndex = this.selectedGroupIndex == entry.Index ? -1 : entry.Index;
                    this.selectedFolderName = null;
                }

                if (ImGui.BeginDragDropSource())
                {
                    ImGui.SetDragDropPayload("ModCommandSwitcherGroup"u8, BitConverter.GetBytes(entry.Index), ImGuiCond.Once);
                    ImGui.TextUnformatted($"Move {entry.Group.Name}");
                    ImGui.EndDragDropSource();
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

    private void AcceptGroupDrop(string destinationFolder)
    {
        if (!ImGui.BeginDragDropTarget())
            return;

        var payload = ImGui.AcceptDragDropPayload("ModCommandSwitcherGroup"u8, ImGuiDragDropFlags.None);
        if (!payload.IsNull && payload.IsDelivery() && payload.DataSize >= sizeof(int))
            this.MoveGroupToFolder(*(int*)payload.Data, destinationFolder);

        ImGui.EndDragDropTarget();
    }

    private void CreateFolder()
    {
        var name = GetUniqueName("New Folder", this.configuration.Folders);
        this.configuration.Folders.Add(name);
        this.folderToExpand = name;
        this.SelectFolder(name);
        this.SaveConfiguration();
        this.lastAction = $"Created folder {name}.";
    }

    private void CreateGroup()
    {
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
            Name = GetUniqueName("New Group", this.configuration.Groups.Select(entry => entry.Name)),
            FolderName = folder,
        };
        this.configuration.Groups.Add(group);
        this.selectedGroupIndex = this.configuration.Groups.Count - 1;
        this.selectedFolderName = null;
        this.folderToExpand = folder;
        this.SaveConfiguration();
        this.RebuildCommandHandlers();
    }

    private static string GetUniqueName(string baseName, IEnumerable<string> existingNames)
    {
        var names = existingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(baseName))
            return baseName;

        for (var suffix = 2; ; ++suffix)
        {
            var candidate = $"{baseName} {suffix}";
            if (!names.Contains(candidate))
                return candidate;
        }
    }

    private void SelectFolder(string folderName)
    {
        this.selectedFolderName = folderName;
        this.selectedGroupIndex = -1;
        this.folderNameDraft = folderName;
        this.folderNameDraftTarget = folderName;
    }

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

    private void RenameFolder(string oldName, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0)
        {
            this.lastAction = "Folder names cannot be empty.";
            return;
        }

        if (this.configuration.Folders.Any(folder =>
                !string.Equals(folder, oldName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(folder, newName, StringComparison.OrdinalIgnoreCase)))
        {
            this.lastAction = $"A folder named {newName} already exists.";
            return;
        }

        var folderIndex = this.configuration.Folders.FindIndex(folder =>
            string.Equals(folder, oldName, StringComparison.OrdinalIgnoreCase));
        if (folderIndex < 0)
            return;

        this.configuration.Folders[folderIndex] = newName;
        foreach (var group in this.configuration.Groups.Where(group =>
                     string.Equals(group.FolderName, oldName, StringComparison.OrdinalIgnoreCase)))
            group.FolderName = newName;

        this.SelectFolder(newName);
        this.SaveConfiguration();
        this.lastAction = $"Renamed folder to {newName}.";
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

        var collections = this.touchedCollections.ToHashSet();
        if (this.clientState.IsLoggedIn && this.objectTable.LocalPlayer is { } player)
        {
            try
            {
                var current = this.getCollectionForObject.Invoke(player.ObjectIndex);
                if (current.ObjectValid)
                    collections.Add(current.EffectiveCollection.Id);
            }
            catch (Exception ex)
            {
                this.log.Warning(ex, "Could not resolve the active collection while deleting a switch group.");
            }
        }

        foreach (var member in modsToRestore)
        {
            foreach (var collectionId in collections)
            {
                try
                {
                    this.removeTemporarySettings.Invoke(collectionId, member.ModDirectory, TemporaryKey, member.ModName);
                }
                catch (Exception ex)
                {
                    this.log.Warning(ex, "Could not restore {ModName} while deleting switch group {GroupName}.", member.ModName, group.Name);
                }
            }
        }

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
        ImGui.TextWrapped("Choose a group from the folder tree to add mods and edit its commands. Select a folder to rename it or manage its contents.");
    }

    private void DrawSelectedFolder()
    {
        var selectedFolder = this.selectedFolderName!;
        if (!string.Equals(this.folderNameDraftTarget, selectedFolder, StringComparison.Ordinal))
        {
            this.folderNameDraft = selectedFolder;
            this.folderNameDraftTarget = selectedFolder;
        }

        ImGui.TextDisabled("FOLDER");
        ImGui.Separator();
        ImGui.SetNextItemWidth(360);
        ImGui.InputText("Folder name", ref this.folderNameDraft, 128);
        if (ImGui.Button("Rename folder"))
            this.RenameFolder(selectedFolder, this.folderNameDraft);

        ImGui.SameLine();
        if (ImGui.Button("Remove folder"))
            this.DeleteFolder(selectedFolder);

        var count = this.configuration.Groups.Count(group =>
            string.Equals(group.FolderName, selectedFolder, StringComparison.OrdinalIgnoreCase));
        ImGui.TextDisabled($"{count} groups. Removing a folder moves its groups to another folder.");
        ImGui.TextWrapped("Drag groups in the left tree to move them between folders.");
    }

    private void DrawSelectedGroup()
    {
        if (this.selectedGroupIndex < 0 || this.selectedGroupIndex >= this.configuration.Groups.Count)
            return;

        var group = this.configuration.Groups[this.selectedGroupIndex];
        ImGui.TextDisabled("SWITCH GROUP");
        ImGui.Separator();
        var name = group.Name;
        ImGui.SetNextItemWidth(420);
        if (ImGui.InputText("Group name", ref name, 128))
        {
            group.Name = name;
            this.SaveConfiguration();
        }

        ImGui.TextDisabled($"Folder: {group.FolderName} · drag this group in the left tree to move it.");
        ImGui.TextWrapped("Add every variant that should switch each other off. Each member gets a switch command; the optional game command below runs after any switch in this group.");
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

        this.DrawInstalledModPicker(group);
        ImGui.Separator();

        if (group.Members.Count == 0)
            ImGui.TextDisabled("No mods in this group yet. Select an installed mod above and add it.");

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
            else if (NormalizeCommand(member.Command) is { Length: > 0 } registered)
                ImGui.TextDisabled($"Registered: {registered}");

            if (ImGui.Button("Test switch"))
                this.Activate(member);

            ImGui.SameLine();
            if (ImGui.Button("Remove mod"))
            {
                group.Members.Remove(member);
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }

            ImGui.PopID();
            ImGui.PopID();
        }

        ImGui.Separator();
        if (ImGui.Button("Delete group"))
        {
            if (ImGui.GetIO().KeyCtrl && ImGui.GetIO().KeyShift)
                this.DeleteGroup(this.selectedGroupIndex);
            else
                this.lastAction = "Hold Ctrl+Shift while clicking Delete group to confirm.";
        }
        ImGui.SameLine();
        ImGui.TextDisabled("Hold Ctrl+Shift while clicking to confirm.");
    }

    private void DrawInstalledModPicker(SwitchGroup group)
    {
        var selected = this.installedMods.FirstOrDefault(mod => string.Equals(mod.Directory, this.selectedModDirectory, StringComparison.OrdinalIgnoreCase));
        var preview = selected is null ? "Select an installed mod..." : selected.Name;
        ImGui.SetNextItemWidth(420);
        ImGui.SetNextWindowSizeConstraints(
            new System.Numerics.Vector2(360, 0),
            new System.Numerics.Vector2(520, float.MaxValue));
        if (ImGui.BeginCombo("Installed mod", preview))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputText("Filter mods", ref this.modSearch, 128);
            foreach (var mod in this.installedMods)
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
        if (ImGui.Button("Add mod") && selected is not null)
        {
            if (group.Members.Any(member => string.Equals(member.ModDirectory, selected.Directory, StringComparison.OrdinalIgnoreCase)))
            {
                this.lastAction = "That mod is already in this group.";
            }
            else
            {
                group.Members.Add(new SwitchMember
                {
                    ModDirectory = selected.Directory,
                    ModName = selected.Name,
                    Command = string.Empty,
                });
                this.SaveConfiguration();
            }
        }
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

    private sealed record InstalledMod(string Directory, string Name);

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
