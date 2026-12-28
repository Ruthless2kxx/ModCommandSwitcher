using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Dalamud.Hooking;
using Dalamud.Game;
using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Dalamud.Bindings.ImGui;
using Glamourer.Api.Enums;
using Glamourer.Api.IpcSubscribers;
using LuminaEmote = Lumina.Excel.Sheets.Emote;
using LuminaItem = Lumina.Excel.Sheets.Item;
using LuminaTextCommand = Lumina.Excel.Sheets.TextCommand;
using Newtonsoft.Json.Linq;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using FFXIVClientStructs.FFXIV.Component.Shell;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace ModCommandSwitcher;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private enum GroupBehavior
    {
        SwitchOnly,
        SharedCommand,
        PerModCommand,
    }

    private enum GroupMode
    {
        Emote,
        Advanced,
    }

    private const string WindowCommand = "/modswitch";
    private const int TemporaryKey = unchecked((int)0xD4C533A1);
    private const double MinimumGlamourerDesignMatch = 0.75;
    private static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromSeconds(2);
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IGameInteropProvider gameInteropProvider;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IDataManager dataManager;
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
    private readonly GetDesignList getGlamourerDesignList;
    private readonly GetDesignJObject getGlamourerDesign;
    private readonly GetState getGlamourerState;
    private readonly ApplyDesign applyGlamourerDesign;
    private IDisposable? glamourerFinalizedSubscriber;
    private Hook<ShellCommandModule.Delegates.ExecuteCommandInner>? nativeCommandHook;

    private readonly Dictionary<SwitchMember, string> commandIssues = new();
    private readonly Dictionary<StandaloneCommand, string> standaloneCommandIssues = new();
    private readonly Dictionary<string, SwitchMember> registeredCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StandaloneCommand> registeredStandaloneCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SwitchGroup> nativeGroupOffCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SwitchGroup, string> groupCommandIssues = new();
    private readonly Dictionary<(string Id, ClientLanguage Language), string> localizedEffectNames = new();
    private string? localizedMountCommand;
    private readonly HashSet<Guid> restoredSelectionsForCollections = [];
    private List<InstalledMod> installedMods = [];
    private List<KeyValuePair<Guid, string>> glamourerDesigns = [];
    private string glamourerStatus = "Not connected";
    private string glamourerDesignSearch = string.Empty;
    private string groupFilter = string.Empty;
    private string modSearch = string.Empty;
    private string selectedModDirectory = string.Empty;
    private string effectSearch = string.Empty;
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
    private Guid? pendingGlamourerDesignId;
    private nint pendingRedrawActor;
    private DateTime nextStatusRefresh;
    private DateTime nextCommandHandlerRefresh;
    private bool commandHandlerRefreshPending;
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
        IDataManager dataManager,
        IObjectTable objectTable,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.gameInteropProvider = gameInteropProvider;
        this.framework = framework;
        this.clientState = clientState;
        this.dataManager = dataManager;
        Localization.SetLanguage(clientState.ClientLanguage.ToString());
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
        var migratedConfiguration = configurationVersion < 20;
        foreach (var group in this.configuration.Groups)
        {
            group.Members ??= [];
            group.StandaloneCommands ??= [];
            group.GameCommand ??= string.Empty;
            group.Mode ??= string.Empty;
            group.SelectedEffectKey ??= string.Empty;
            group.SelectedEffectId ??= string.Empty;
            if (IsBroadTargetEffect(group.SelectedEffectKey))
            {
                group.SelectedEffectKey = string.Empty;
                group.SelectedEffectId = string.Empty;
                migratedConfiguration = true;
            }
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

            if (configurationVersion < 14)
            {
                group.SwitchBehavior = group.UsePerModCommands
                    ? nameof(GroupBehavior.PerModCommand)
                    : NormalizeCommand(group.GameCommand).Length > 0
                        ? nameof(GroupBehavior.SharedCommand)
                        : nameof(GroupBehavior.SwitchOnly);
                migratedConfiguration = true;
            }

            if (configurationVersion < 15)
            {
                switch (group.SwitchBehavior)
                {
                    case nameof(GroupBehavior.SharedCommand):
                        group.UsePerModCommands = false;
                        break;
                    case nameof(GroupBehavior.PerModCommand):
                        group.UsePerModCommands = true;
                        break;
                    default:
                        group.UsePerModCommands = false;
                        group.GameCommand = string.Empty;
                        group.EnableVanillaFallbackCommand = false;
                        break;
                }

                group.SwitchBehavior = string.Empty;
                migratedConfiguration = true;
            }

            if (configurationVersion < 16)
            {
                group.Mode = group.UsePerModCommands
                    ? nameof(GroupMode.Advanced)
                    : nameof(GroupMode.Emote);
                migratedConfiguration = true;
            }
            else if (configurationVersion < 17 && string.Equals(group.Mode, "Basic", StringComparison.OrdinalIgnoreCase))
            {
                // Basic mode ignored these fields. Clear them when migrating so
                // the new Emote default does not unexpectedly run an old command.
                group.Mode = nameof(GroupMode.Emote);
                group.GameCommand = string.Empty;
                group.EnableVanillaFallbackCommand = false;
                migratedConfiguration = true;
            }
            else if (!Enum.TryParse<GroupMode>(group.Mode, true, out _))
            {
                group.Mode = nameof(GroupMode.Emote);
                migratedConfiguration = true;
            }

            var targetMode = GetGroupModeForTargetKey(group.SelectedEffectKey);
            if (GetGroupMode(group) != targetMode)
            {
                group.Mode = targetMode.ToString();
                migratedConfiguration = true;
            }

            group.UsePerModCommands = GetGroupMode(group) == GroupMode.Advanced;

            foreach (var member in group.Members)
                member.AfterSwitchCommand ??= string.Empty;

            group.FolderName = group.FolderName?.Trim() ?? string.Empty;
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

        // Older versions automatically placed groups in an "Unfiled" folder.
        // Folders are optional now, so migrate that generated folder to the root.
        var unfiledFolder = folders.FirstOrDefault(folder =>
            string.Equals(folder, "Unfiled", StringComparison.OrdinalIgnoreCase));
        if (configurationVersion < 18 && unfiledFolder is not null)
        {
            foreach (var group in this.configuration.Groups.Where(group =>
                         string.Equals(group.FolderName, unfiledFolder, StringComparison.OrdinalIgnoreCase)))
                group.FolderName = string.Empty;

            foreach (var childFolder in folderParents.Where(entry =>
                         string.Equals(entry.Value, unfiledFolder, StringComparison.OrdinalIgnoreCase))
                     .Select(entry => entry.Key)
                     .ToArray())
                folderParents.Remove(childFolder);

            folderParents.Remove(unfiledFolder);
            folders.RemoveAll(folder => string.Equals(folder, unfiledFolder, StringComparison.OrdinalIgnoreCase));
            migratedConfiguration = true;
        }

        this.configuration.Folders = folders;
        migratedConfiguration |= folderParents.Count != this.configuration.FolderParents.Count;
        this.configuration.FolderParents = folderParents;
        this.configuration.Version = 20;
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
        this.getGlamourerDesignList = new GetDesignList(pluginInterface);
        this.getGlamourerDesign = new GetDesignJObject(pluginInterface);
        this.getGlamourerState = new GetState(pluginInterface);
        this.applyGlamourerDesign = new ApplyDesign(pluginInterface);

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
        this.glamourerFinalizedSubscriber?.Dispose();

        this.pendingGameCommand = string.Empty;
        this.pendingGlamourerDesignId = null;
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
        this.SyncTargetGroupModes();
        this.RebuildCommandHandlers();
        this.RefreshRuntimeStatus();
        this.RefreshGlamourerIntegration();
    }

    private void CleanupOnFrameworkThread()
    {
        foreach (var command in this.registeredCommands.Keys.Concat(this.registeredStandaloneCommands.Keys).ToArray())
            this.commandManager.RemoveHandler(command);
        this.registeredCommands.Clear();
        this.registeredStandaloneCommands.Clear();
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
            this.SyncTargetGroupModes();
            this.RebuildCommandHandlers();
            this.RefreshGlamourerIntegration();
            this.lastAction = "Installed mods and effects refreshed.";
        }

        this.uiVisible = true;
    }

    private void RefreshGlamourerIntegration()
    {
        try
        {
            this.glamourerDesigns = this.getGlamourerDesignList.Invoke()
                .OrderBy(entry => entry.Value, StringComparer.OrdinalIgnoreCase)
                .ToList();
            this.glamourerStatus = "Connected";
        }
        catch (Exception ex)
        {
            this.glamourerDesigns = [];
            this.glamourerStatus = "Unavailable";
            this.log.Debug(ex, "Glamourer design links are unavailable until Glamourer is loaded.");
        }

        if (this.glamourerFinalizedSubscriber is not null)
            return;

        try
        {
            this.glamourerFinalizedSubscriber = StateFinalized.Subscriber(
                this.pluginInterface,
                this.OnGlamourerStateFinalized);
        }
        catch (Exception ex)
        {
            this.glamourerStatus = "Unavailable";
            this.log.Debug(ex, "Could not subscribe to Glamourer design events.");
        }
    }

    private void OnGlamourerStateFinalized(nint actor, StateFinalizationType type)
    {
        if (this.disposed
            || !this.configuration.EnableGlamourerToModSwitching
            || (type != StateFinalizationType.DesignApplied
                && type != StateFinalizationType.ReapplyAutomation
                && type != StateFinalizationType.Gearset))
            return;

        this.lastAction = $"Glamourer updated appearance ({type}); checking linked mods...";
        this.log.Information("Received Glamourer {FinalizationType} event for actor {ActorAddress}.", type, actor);
        // Glamourer raises this event while finalizing its state. RunOnFrameworkThread
        // executes immediately when already on that thread, so defer the read until
        // the next tick to avoid comparing against the previous character state.
        _ = this.framework.RunOnTick(() => this.OnGlamourerDesignApplied(actor, type), delayTicks: 2);
    }

    private void OnGlamourerDesignApplied(nint actor, StateFinalizationType type)
    {
        if (this.disposed)
            return;

        if (!this.clientState.IsLoggedIn || this.objectTable.LocalPlayer is not { } player)
        {
            this.lastAction = $"Glamourer updated appearance ({type}), but no logged-in local character was available.";
            this.log.Information("Ignored Glamourer {FinalizationType} because no local player was available.", type);
            return;
        }

        // Glamourer documents the actor pointer as optional. If it is unavailable,
        // the applied design can still be checked against the local player's state.
        if (actor != 0 && player.Address != actor)
        {
            this.lastAction = $"Glamourer updated another actor ({type}); Mod Switcher only changes your local character.";
            this.log.Information("Ignored Glamourer {FinalizationType} for a non-local actor.", type);
            return;
        }

        var linkedMembers = this.configuration.Groups
            .SelectMany(group => group.Members.Select(member => (Group: group, Member: member)))
            .Where(link => link.Member.GlamourerDesignId is not null)
            .ToArray();
        if (linkedMembers.Length == 0)
        {
            this.lastAction = $"Glamourer updated appearance ({type}); no Mod Switcher design links are configured.";
            this.log.Information("Glamourer {FinalizationType} occurred, but Mod Switcher has no linked designs.", type);
            return;
        }

        try
        {
            var (stateResult, currentState) = this.getGlamourerState.Invoke(player.ObjectIndex, 0);
            if (stateResult != GlamourerApiEc.Success || currentState is null)
            {
                this.SetAction($"Glamourer design applied, but its current character state could not be read ({stateResult}).", warning: true);
                return;
            }

            // Refresh the per-mod changed-item metadata so the match is based on
            // the gear slots and game item IDs each linked mod actually affects.
            this.RefreshInstalledMods();
            var candidates = new List<(Guid Id, JObject Design, List<(SwitchGroup Group, SwitchMember Member, string Evidence)> Matches, int Matched, int Total, string Mismatch)>();
            var linkDiagnostics = new List<string>();
            foreach (var designLinks in linkedMembers.GroupBy(link => link.Member.GlamourerDesignId!.Value))
            {
                var designId = designLinks.Key;
                try
                {
                    var design = this.getGlamourerDesign.Invoke(designId);
                    if (design is null)
                    {
                        linkDiagnostics.Add($"{this.GetGlamourerDesignName(designId)}: design data unavailable");
                        continue;
                    }

                    var matchingMembers = new List<(SwitchGroup Group, SwitchMember Member, string Evidence)>();
                    foreach (var link in designLinks)
                    {
                        if (this.TryMatchLinkedModToDesign(link.Member, design, currentState, out var evidence, out var reason))
                            matchingMembers.Add((link.Group, link.Member, evidence));
                        else
                            linkDiagnostics.Add($"{link.Member.ModName}: {reason}");
                    }

                    if (matchingMembers.Count == 0)
                        continue;

                    var (matched, total, mismatch) = ScoreDesignState(design, currentState);
                    candidates.Add((designId, design, matchingMembers, matched, total, mismatch));
                }
                catch (Exception ex)
                {
                    this.log.Debug(ex, "Could not compare linked Glamourer design {DesignId}.", designId);
                }
            }

            if (candidates.Count == 0)
            {
                this.lastAction = linkDiagnostics.Count == 0
                    ? $"Glamourer updated appearance ({type}); no linked mod matched the applied design state."
                    : $"Glamourer updated appearance ({type}); no linked mod matched its affected item or appearance state. {string.Join("; ", linkDiagnostics.Distinct().Take(3))}";
                this.log.Information("{Status}", this.lastAction);
                return;
            }

            var rankedCandidates = candidates
                .OrderByDescending(candidate => GetDesignScore(candidate.Matched, candidate.Total))
                .ToArray();
            if (rankedCandidates.Length > 1
                && Math.Abs(GetDesignScore(rankedCandidates[0].Matched, rankedCandidates[0].Total)
                    - GetDesignScore(rankedCandidates[1].Matched, rankedCandidates[1].Total)) < 0.001)
            {
                var ambiguousDesigns = rankedCandidates
                    .TakeWhile(candidate => Math.Abs(GetDesignScore(candidate.Matched, candidate.Total)
                        - GetDesignScore(rankedCandidates[0].Matched, rankedCandidates[0].Total)) < 0.001)
                    .Select(candidate => this.GetGlamourerDesignName(candidate.Id));
                this.lastAction = $"Glamourer updated appearance ({type}); linked designs share the same affected item and cannot be distinguished safely: {string.Join(", ", ambiguousDesigns)}.";
                this.log.Information("{Status}", this.lastAction);
                return;
            }

            var matchedCandidate = rankedCandidates[0];
            var matchedCandidateScore = GetDesignScore(matchedCandidate.Matched, matchedCandidate.Total);
            if (matchedCandidateScore < MinimumGlamourerDesignMatch)
            {
                this.lastAction = $"The linked item slot matched ({matchedCandidate.Matches[0].Evidence}), but only {matchedCandidateScore:P0} of the design state matched. No mods changed; first difference: {matchedCandidate.Mismatch}.";
                this.log.Information("{Status}", this.lastAction);
                return;
            }

            var collection = this.getCollectionForObject.Invoke(player.ObjectIndex);
            if (!collection.ObjectValid)
            {
                this.lastAction = "Glamourer design matched, but Penumbra could not resolve the active character collection.";
                this.log.Warning("Glamourer applied a linked design, but Penumbra could not resolve the active character collection.");
                return;
            }

            var changed = false;
            var switchedGroups = new List<string>();
            var skippedGroups = new List<string>();
            foreach (var groupMatches in matchedCandidate.Matches.GroupBy(match => match.Group))
            {
                var group = groupMatches.Key;
                var selectedMembers = groupMatches.Select(match => match.Member).Distinct().ToArray();
                if (selectedMembers.Length != 1)
                {
                    skippedGroups.Add(group.Name);
                    this.log.Warning("Multiple linked mods in group {GroupName} match the same Glamourer design; leaving that group unchanged.", group.Name);
                    continue;
                }

                var selectedMember = selectedMembers[0];
                if (!this.ApplyGroupStates(group, member => ReferenceEquals(member, selectedMember), collection.EffectiveCollection.Id, out var groupChanged, out var error))
                {
                    this.lastAction = $"Glamourer design matched, but switching {group.Name} failed: {error}";
                    this.log.Warning("Could not activate the linked mod for Glamourer design in group {GroupName}: {Error}", group.Name, error);
                    continue;
                }

                changed |= groupChanged;
                switchedGroups.Add(group.Name);
            }

            if (switchedGroups.Count == 0)
            {
                this.lastAction = skippedGroups.Count > 0
                    ? $"Glamourer design matched, but multiple linked mods in {string.Join(", ", skippedGroups)} matched the same affected item; those groups were left unchanged."
                    : "Glamourer design matched an affected item, but no linked group could be switched.";
                return;
            }

            this.activeCollectionName = collection.EffectiveCollection.Name;
            var selectedModNames = matchedCandidate.Matches
                .Where(match => switchedGroups.Contains(match.Group.Name, StringComparer.Ordinal))
                .Select(match => match.Member.ModName)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            this.lastAction = $"Applied {string.Join(", ", selectedModNames)} from the linked Glamourer design in {string.Join(", ", switchedGroups)}.";
            if (skippedGroups.Count > 0)
                this.lastAction += $" Left {string.Join(", ", skippedGroups)} unchanged because multiple linked mods matched.";
            if (changed)
                this.RequestRedraw(player);
            this.log.Information("{Status}", this.lastAction);
        }
        catch (Exception ex)
        {
            this.lastAction = $"Glamourer design switch failed: {ex.Message}";
            this.log.Warning(ex, "Could not switch linked mods after a Glamourer design was applied.");
        }
    }

    private bool TryMatchLinkedModToDesign(
        SwitchMember member,
        JObject design,
        JObject state,
        out string evidence,
        out string reason)
    {
        evidence = string.Empty;
        var mod = this.installedMods.FirstOrDefault(installed =>
            string.Equals(installed.Directory, member.ModDirectory, StringComparison.OrdinalIgnoreCase));
        var targets = mod?.Effects
            .Where(effect => effect.GlamourerSlots.Length > 0 && effect.GlamourerItemId is > 0)
            .ToArray();
        if (targets is null or { Length: 0 })
        {
            var (matched, total, _) = ScoreDesignState(design, state);
            if (total > 0 && matched == total)
            {
                evidence = $"exact Glamourer state ({matched}/{total} fields)";
                reason = string.Empty;
                return true;
            }

            reason = total == 0
                ? "the design has no applied appearance fields that can be matched"
                : $"the mod has no detectable gear item and the design state is not an exact match ({matched}/{total} fields)";
            return false;
        }

        var firstMismatch = string.Empty;
        foreach (var target in targets)
        {
            foreach (var slot in target.GlamourerSlots)
            {
                var designItemId = GetDesignItemId(design, slot);
                var stateItemId = GetStateItemId(state, slot);
                if (designItemId == target.GlamourerItemId && stateItemId == designItemId)
                {
                    evidence = $"{slot} item {designItemId}";
                    reason = string.Empty;
                    return true;
                }

                if (firstMismatch.Length == 0)
                {
                    var designValue = designItemId?.ToString(CultureInfo.InvariantCulture) ?? "<not applied>";
                    var stateValue = stateItemId?.ToString(CultureInfo.InvariantCulture) ?? "<unavailable>";
                    firstMismatch = $"{slot}: design {designValue}, current {stateValue}, mod target {target.GlamourerItemId}";
                }
            }
        }

        reason = firstMismatch.Length == 0 ? "no applied changed-item slot was present in the design" : firstMismatch;
        return false;
    }

    private static (int Matched, int Total, string FirstMismatch) ScoreDesignState(JObject design, JObject state)
    {
        var matched = 0;
        var total = 0;
        var firstMismatch = string.Empty;
        if (design["Equipment"] is JObject designEquipment && state["Equipment"] is JObject stateEquipment)
        {
            string[] equipmentSlots = ["MainHand", "OffHand", "Head", "Body", "Hands", "Legs", "Feet", "Ears", "Neck", "Wrists", "RFinger", "LFinger"];
            foreach (var slotName in equipmentSlots)
            {
                if (designEquipment[slotName] is not JObject designSlot || designSlot["Apply"]?.Value<bool>() != true)
                    continue;

                var stateSlot = stateEquipment[slotName] as JObject;
                CompareAppliedValue(designSlot["ItemId"], stateSlot?["ItemId"], $"Equipment.{slotName}.ItemId", ref matched, ref total, ref firstMismatch);
                if (designSlot["ApplyStain"]?.Value<bool>() != true)
                    continue;
                foreach (var stainName in new[] { "Stain", "Stain2" })
                    if (designSlot[stainName] is { } designStain)
                        CompareAppliedValue(designStain, stateSlot?[stainName], $"Equipment.{slotName}.{stainName}", ref matched, ref total, ref firstMismatch);
            }
        }

        if (design["Bonus"] is JObject designBonus && state["Bonus"] is JObject stateBonus)
        {
            foreach (var (slotName, designSlotToken) in designBonus)
            {
                if (designSlotToken is not JObject designSlot || designSlot["Apply"]?.Value<bool>() != true)
                    continue;

                var stateSlot = stateBonus[slotName] as JObject;
                CompareAppliedValue(designSlot["BonusId"], stateSlot?["BonusId"], $"Bonus.{slotName}.BonusId", ref matched, ref total, ref firstMismatch);
            }
        }

        if (design["Customize"] is JObject designCustomize && state["Customize"] is JObject stateCustomize)
        {
            foreach (var (customizeName, designValueToken) in designCustomize)
            {
                if (designValueToken is not JObject designValue || designValue["Apply"]?.Value<bool>() != true)
                    continue;

                var stateValue = stateCustomize[customizeName] as JObject;
                CompareAppliedValue(designValue["Value"], stateValue?["Value"], $"Customize.{customizeName}.Value", ref matched, ref total, ref firstMismatch);
            }
        }

        return (matched, total, firstMismatch.Length == 0 ? "all applied values matched" : firstMismatch);
    }

    private static double GetDesignScore(int matched, int total)
        => total > 0 ? (double)matched / total : 0;

    private static void CompareAppliedValue(
        JToken? expected,
        JToken? actual,
        string label,
        ref int matched,
        ref int total,
        ref string firstMismatch)
    {
        total++;
        if (expected is not null && actual is not null && JToken.DeepEquals(expected, actual))
        {
            matched++;
            return;
        }

        if (firstMismatch.Length == 0)
        {
            var expectedValue = expected?.ToString(Newtonsoft.Json.Formatting.None) ?? "<missing>";
            var actualValue = actual?.ToString(Newtonsoft.Json.Formatting.None) ?? "<missing>";
            firstMismatch = $"{label} (design {expectedValue}, current {actualValue})";
        }
    }

    private string GetGlamourerDesignName(Guid designId)
        => this.glamourerDesigns.FirstOrDefault(entry => entry.Key == designId).Value ?? designId.ToString()[..8];

    private static ulong? GetDesignItemId(JObject design, string slot)
    {
        var (section, slotName) = SplitGlamourerSlot(slot);
        if (section is null || design[section] is not JObject slots || slots[slotName] is not JObject slotData
            || slotData["Apply"]?.Value<bool>() != true)
            return null;

        return ReadTokenUInt64(slotData[section == "Bonus" ? "BonusId" : "ItemId"]);
    }

    private static ulong? GetStateItemId(JObject state, string slot)
    {
        var (section, slotName) = SplitGlamourerSlot(slot);
        if (section is null || state[section] is not JObject slots || slots[slotName] is not JObject slotData)
            return null;

        return ReadTokenUInt64(slotData[section == "Bonus" ? "BonusId" : "ItemId"]);
    }

    private static (string? Section, string Slot) SplitGlamourerSlot(string slot)
    {
        var separator = slot.IndexOf('.');
        return separator <= 0
            ? (null, string.Empty)
            : (slot[..separator], slot[(separator + 1)..]);
    }

    private ChangedEffect CreateChangedEffect(string key, object? data)
    {
        var runtimeTypeName = data?.GetType().Name;
        var typeName = ReadRuntimeMember(data, "Type")?.ToString();
        if (typeName is null && data is JObject json)
            typeName = json["Type"]?.ToString();

        if (data is LuminaEmote)
            typeName = "Emote";
        else
            typeName ??= runtimeTypeName;

        var slots = GetGlamourerSlots(typeName);
        var idWrapper = ReadRuntimeMember(data, "Id");
        var itemIdWrapper = ReadRuntimeMember(data, "ItemId");
        var itemIdValue = slots.Contains("Bonus.Glasses", StringComparer.Ordinal)
            ? ReadRuntimeMember(idWrapper, "Id")
            : ReadRuntimeMember(itemIdWrapper, "Id");
        var itemId = TryConvertUInt64(itemIdValue);
        var gameId = data is LuminaEmote emote
            ? $"emote:{emote.RowId}"
            : data is not null && runtimeTypeName == "EquipItem" && !slots.Contains("Bonus.Glasses", StringComparer.Ordinal)
                && itemId is > 0 && itemId <= uint.MaxValue
                ? $"item:{itemId}"
                : string.Empty;
        var nativeEmoteCommands = data is LuminaEmote nativeEmote ? this.GetClientEmoteCommands(nativeEmote) : [];
        return new ChangedEffect(key, typeName ?? string.Empty, nativeEmoteCommands, slots, itemId,
            gameId, this.GetLocalizedEffectName(gameId, key, this.clientState.ClientLanguage));
    }

    private string[] GetClientEmoteCommands(LuminaEmote emote)
    {
        try
        {
            if (this.dataManager.GetExcelSheet<LuminaEmote>(this.clientState.ClientLanguage).TryGetRow(emote.RowId, out var clientEmote))
                return GetNativeEmoteCommands(clientEmote);
        }
        catch (Exception ex)
        {
            this.log.Debug(ex, "Could not read the client language's emote command.");
        }
        return GetNativeEmoteCommands(emote);
    }

    private string GetLocalizedEffectName(string gameId, string fallback, ClientLanguage language)
    {
        var parts = gameId.Split(':');
        if (parts.Length != 2 || !uint.TryParse(parts[1], out var id))
            return fallback;
        if (this.localizedEffectNames.TryGetValue((gameId, language), out var cached))
            return cached;
        try
        {
            if (parts[0] == "emote" && this.dataManager.GetExcelSheet<LuminaEmote>(language).TryGetRow(id, out var emote))
            {
                var name = emote.Name.ExtractText();
                if (name.Length > 0)
                    return this.localizedEffectNames[(gameId, language)] = $"Emote: {name}";
            }
            if (parts[0] == "item" && this.dataManager.GetExcelSheet<LuminaItem>(language).TryGetRow(id, out var item))
            {
                var name = item.Name.ExtractText();
                if (name.Length > 0)
                    return this.localizedEffectNames[(gameId, language)] = name;
            }
        }
        catch (Exception ex)
        {
            this.log.Debug(ex, "Could not read a localized game name.");
        }
        return fallback;
    }

    private void MigrateEffectTargets()
    {
        var effects = this.installedMods.SelectMany(mod => mod.Effects)
            .Where(effect => effect.GameId.Length > 0)
            .DistinctBy(effect => effect.GameId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var changed = false;
        foreach (var group in this.configuration.Groups)
        {
            if (group.SelectedEffectKey.Length == 0 && group.SelectedEffectId.Length == 0)
                continue;

            ChangedEffect[] matches;
            if (group.SelectedEffectId.Length > 0)
            {
                matches = effects.Where(effect => string.Equals(effect.GameId, group.SelectedEffectId, StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            else
            {
                matches = effects.Where(effect => string.Equals(effect.Key, group.SelectedEffectKey, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 0)
                {
                    // Only migrate a name when it uniquely identifies a game row.
                    var languages = new[] { ClientLanguage.English, ClientLanguage.French, ClientLanguage.German, ClientLanguage.Japanese };
                    matches = effects.Where(effect => languages.Any(language =>
                        string.Equals(this.GetLocalizedEffectName(effect.GameId, string.Empty, language),
                            group.SelectedEffectKey, StringComparison.OrdinalIgnoreCase))).ToArray();
                }
            }

            if (matches.Length != 1)
                continue;

            var match = matches[0];
            if (group.SelectedEffectId != match.GameId || group.SelectedEffectKey != match.Key)
            {
                group.SelectedEffectId = match.GameId;
                group.SelectedEffectKey = match.Key;
                changed = true;
            }
        }
        if (changed)
            this.SaveConfiguration();
    }

    private static string[] GetNativeEmoteCommands(LuminaEmote emote)
    {
        if (emote.TextCommand.ValueNullable is not { } textCommand)
            return [];

        return new[]
            {
                textCommand.Command.ExtractText(),
                textCommand.Alias.ExtractText(),
                textCommand.ShortCommand.ExtractText(),
                textCommand.ShortAlias.ExtractText(),
            }
            .Select(NormalizeNativeEmoteCommand)
            .Where(command => command is not null)
            .Select(command => command!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? NormalizeNativeEmoteCommand(string command)
    {
        command = command.Trim();
        var commandEnd = command.IndexOfAny([' ', '\t', '\r', '\n']);
        if (commandEnd >= 0)
            command = command[..commandEnd];

        command = NormalizeCommand(command);
        return IsValidNativeCommand(command) ? command : null;
    }

    private static string[] GetGlamourerSlots(string? typeName)
    {
        if (typeName is null)
            return [];

        var type = typeName.Split('.').Last();
        return type switch
        {
            "Head" => ["Equipment.Head"],
            "Body" => ["Equipment.Body"],
            "Hands" => ["Equipment.Hands"],
            "Legs" => ["Equipment.Legs"],
            "Feet" => ["Equipment.Feet"],
            "Ears" => ["Equipment.Ears"],
            "Neck" => ["Equipment.Neck"],
            "Wrists" => ["Equipment.Wrists"],
            "Finger" => ["Equipment.RFinger", "Equipment.LFinger"],
            "Glasses" => ["Bonus.Glasses"],
            "Fists" or "Sword" or "Axe" or "Bow" or "Lance" or "StaffBlm" or "StaffWhm" or "Wand" or "Book"
                or "Daggers" or "Broadsword" or "Gun" or "Orrery" or "Katana" or "Rapier" or "Cane" or "Scepter"
                or "Gunblade" or "Glaives" or "Scythe" or "Nouliths" or "Saw" or "CrossPeinHammer" or "RaisingHammer"
                or "LapidaryHammer" or "Knife" or "Needle" or "Alembic" or "Frypan" or "Pickaxe" or "Hatchet"
                or "FishingRod" or "Brush" or "Twinfangs" or "Handaxe" or "UnknownMainhand" => ["Equipment.MainHand"],
            "FistsOff" or "BowOff" or "DaggersOff" or "GunOff" or "OrreryOff" or "KatanaOff" or "RapierOff"
                or "Shield" or "ClawHammer" or "File" or "Pliers" or "GrindingWheel" or "Awl" or "SpinningWheel"
                or "Mortar" or "CulinaryKnife" or "Sledgehammer" or "GardenScythe" or "Gig" or "GlaivesOff"
                or "Palette" or "TwinfangsOff" or "UnknownOffhand" => ["Equipment.OffHand"],
            _ => [],
        };
    }

    private static object? ReadRuntimeMember(object? instance, string name)
    {
        if (instance is JObject json)
            return json.GetValue(name, StringComparison.OrdinalIgnoreCase);

        if (instance is null)
            return null;

        var type = instance.GetType();
        return type.GetProperty(name)?.GetValue(instance) ?? type.GetField(name)?.GetValue(instance);
    }

    private static ulong? ReadTokenUInt64(JToken? token)
    {
        if (token is null)
            return null;

        try
        {
            return token.Value<ulong>();
        }
        catch
        {
            return null;
        }
    }

    private static ulong? TryConvertUInt64(object? value)
    {
        if (value is null)
            return null;
        if (value is JToken token)
            return ReadTokenUInt64(token);

        try
        {
            return Convert.ToUInt64(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        if (this.commandHandlerRefreshPending && DateTime.UtcNow >= this.nextCommandHandlerRefresh)
            this.RebuildCommandHandlers();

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
                        .Select(changedItem => this.CreateChangedEffect(changedItem.Key, changedItem.Value))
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
            this.MigrateEffectTargets();
            var affectedItemCount = this.installedMods
                .SelectMany(mod => mod.Effects.Select(effect => effect.Key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            this.apiStatus = effectDataAvailable
                ? Localization.Format("Connected; {0} installed mods; {1} affected items", this.installedMods.Count, affectedItemCount)
                : Localization.Format("Connected; {0} installed mods; changed-item data unavailable", this.installedMods.Count);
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

    private static string LocalizeStatus(string status) => Localization.Text(status);

    private void RebuildCommandHandlers()
    {
        this.commandHandlerRefreshPending = false;

        foreach (var command in this.registeredCommands.Keys.Concat(this.registeredStandaloneCommands.Keys).ToArray())
            this.commandManager.RemoveHandler(command);

        this.registeredCommands.Clear();
        this.registeredStandaloneCommands.Clear();
        this.nativeGroupOffCommands.Clear();
        this.commandIssues.Clear();
        this.standaloneCommandIssues.Clear();
        this.groupCommandIssues.Clear();

        var candidates = new List<(SwitchMember? Member, StandaloneCommand? Standalone, string Command)>();
        foreach (var group in this.configuration.Groups)
        {
            candidates.AddRange(group.Members.Select(member =>
                ((SwitchMember?)member, (StandaloneCommand?)null, NormalizeCommand(member.Command))));
            candidates.AddRange(group.StandaloneCommands.Select(command =>
                ((SwitchMember?)null, (StandaloneCommand?)command, NormalizeCommand(command.Command))));
        }

        candidates.RemoveAll(candidate => candidate.Command.Length == 0);

        void SetCandidateIssue((SwitchMember? Member, StandaloneCommand? Standalone, string Command) candidate, string issue)
        {
            if (candidate.Member is { } member)
                this.commandIssues[member] = issue;
            if (candidate.Standalone is { } standalone)
                this.standaloneCommandIssues[standalone] = issue;
        }

        foreach (var duplicate in candidates.GroupBy(candidate => candidate.Command, StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Count() > 1))
        {
            foreach (var entry in duplicate)
                SetCandidateIssue(entry, $"{duplicate.Key} is assigned more than once.");
        }

        foreach (var candidate in candidates)
        {
            if (candidate.Member is { } member && this.commandIssues.ContainsKey(member)
                || candidate.Standalone is { } standalone && this.standaloneCommandIssues.ContainsKey(standalone))
                continue;

            var command = candidate.Command;
            if (!IsValidCommand(command))
            {
                SetCandidateIssue(candidate, "Use one slash command, such as /pose2.");
                continue;
            }

            if (candidate.Standalone is { } commandOnly
                && !IsValidGameCommand(NormalizeCommand(commandOnly.GameCommand)))
                continue;

            if (this.commandManager.Commands.Keys.Any(existing => string.Equals(existing, command, StringComparison.OrdinalIgnoreCase)))
            {
                SetCandidateIssue(candidate, Localization.Format("{0} is already registered by the game or another plugin.", command));
                continue;
            }

            try
            {
                var handler = candidate.Member is { } switchMember
                    ? new CommandInfo((_, _) => this.Activate(switchMember))
                    {
                        HelpMessage = $"Switch to {switchMember.ModName} in its configured group.",
                        ShowInHelp = false,
                    }
                    : new CommandInfo((_, _) => this.ExecuteStandaloneCommand(candidate.Standalone!))
                    {
                        HelpMessage = $"Run {candidate.Standalone!.GameCommand} without changing a mod.",
                        ShowInHelp = false,
                    };
                var added = this.commandManager.AddHandler(command, handler);
                if (added)
                {
                    if (candidate.Member is { } registeredMember)
                    {
                        this.registeredCommands.Add(command, registeredMember);
                        this.log.Information("Registered switch command {Command} for {ModName}.", command, registeredMember.ModName);
                    }
                    else
                    {
                        this.registeredStandaloneCommands.Add(command, candidate.Standalone!);
                        this.log.Information("Registered command-only shortcut {Command} to run {GameCommand}.", command, candidate.Standalone!.GameCommand);
                    }
                }
                else
                {
                    SetCandidateIssue(candidate, Localization.Format("Could not register {0}.", command));
                    this.log.Warning("Could not register command {Command}.", command);
                }
            }
            catch (Exception ex)
            {
                SetCandidateIssue(candidate, $"Could not register {command}: {ex.Message}");
                this.log.Warning(ex, "Could not register command {Command}.", command);
            }
        }

        var fallbackCandidates = this.configuration.Groups
            .Where(group => !group.IndependentCommands && this.IsEmoteTarget(group) && group.EnableVanillaFallbackCommand)
            .SelectMany(group => this.GetNativeEmoteCommandsForGroup(group)
                .Select(command => (Group: group, GameCommand: command)))
            .DistinctBy(candidate => (candidate.Group, candidate.GameCommand))
            .ToArray();

        var duplicateFallbackCommands = fallbackCandidates
            .Where(candidate => IsValidNativeCommand(candidate.GameCommand))
            .GroupBy(candidate => candidate.GameCommand, StringComparer.OrdinalIgnoreCase)
            .Where(commandGroup => commandGroup.Count() > 1)
            .SelectMany(commandGroup => commandGroup)
            .Select(candidate => candidate.Group)
            .ToHashSet();

        foreach (var (group, gameCommand) in fallbackCandidates)
        {
            if (!IsValidNativeCommand(gameCommand))
            {
                this.groupCommandIssues[group] = "Use one valid slash command, such as /hum.";
                continue;
            }

            if (duplicateFallbackCommands.Contains(group))
            {
                this.groupCommandIssues[group] = Localization.Format("{0} is configured for more than one group; only one group can handle it.", gameCommand);
                continue;
            }

            if (this.registeredCommands.Keys.Concat(this.registeredStandaloneCommands.Keys)
                    .Any(existing => string.Equals(existing, gameCommand, StringComparison.OrdinalIgnoreCase))
                || this.commandManager.Commands.Keys.Any(existing => string.Equals(existing, gameCommand, StringComparison.OrdinalIgnoreCase)))
            {
                this.groupCommandIssues[group] = Localization.Format("{0} is already registered by ModSwitcher or another plugin.", gameCommand);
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

            var independentCommands = group.IndependentCommands;
            var toggleEnabledState = independentCommands
                && target.ToggleEnabledOnCommand
                && this.ModSupportsToggle(target);
            bool enabledAfter;
            bool changed;
            string error;
            if (independentCommands)
            {
                if (!this.ApplyIndependentMemberCommand(
                        target,
                        collection.EffectiveCollection.Id,
                        toggleEnabledState,
                        out enabledAfter,
                        out changed,
                        out error))
                {
                    this.SetAction(error, warning: true);
                    return;
                }
            }
            else
            {
                if (!this.ApplyGroupSelection(group, target, collection.EffectiveCollection.Id, out changed, out error))
                {
                    this.SetAction(error, warning: true);
                    return;
                }

                enabledAfter = true;
            }

            if (independentCommands)
            {
                // Independent commands use Penumbra's saved state directly;
                // restoring a remembered group selection would override it.
                group.LastSelectedCollectionId = null;
                group.LastSelectedModDirectory = string.Empty;
            }
            else
            {
                group.LastSelectedCollectionId = collection.EffectiveCollection.Id;
                group.LastSelectedModDirectory = target.ModDirectory;
            }

            this.restoredSelectionsForCollections.Add(collection.EffectiveCollection.Id);
            this.SaveConfiguration();
            this.activeCollectionName = collection.EffectiveCollection.Name;
            this.SetAction(independentCommands
                ? toggleEnabledState
                    ? enabledAfter ? Localization.Format("Enabled {0} in {1}.", target.ModName, group.Name) : Localization.Format("Disabled {0} in {1}.", target.ModName, group.Name)
                    : Localization.Format("Enabled {0} in {1}.", target.ModName, group.Name)
                : Localization.Format("Switched to {0} in {1}.", target.ModName, group.Name));
            this.RunGameCommandAfterSwitch(
                independentCommands && !enabledAfter ? string.Empty : GetPostSwitchCommand(group, target),
                player,
                changed,
                independentCommands && !enabledAfter ? null : target.GlamourerDesignId);
        }
        catch (Exception ex)
        {
            this.SetAction(Localization.Format("Switch failed: {0}", ex.Message), warning: true);
            this.log.Warning(ex, "Mod Command Switcher could not apply a switch command.");
        }
    }

    private void ExecuteStandaloneCommand(StandaloneCommand command)
    {
        if (!this.clientState.IsLoggedIn)
        {
            this.SetAction("Log in before running an in-game command.", warning: true);
            return;
        }

        if (!this.configuration.Groups.Any(group => group.StandaloneCommands.Contains(command)))
        {
            this.SetAction("This command-only entry is no longer in a group.", warning: true);
            return;
        }

        var gameCommand = NormalizeCommand(command.GameCommand);
        if (!IsValidGameCommand(gameCommand))
        {
            this.SetAction("This shortcut does not have a command assigned yet.", warning: true);
            return;
        }

        this.SetAction(Localization.Format("Running {0}.", gameCommand));
        this.ExecuteGameCommand(gameCommand);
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
            this.SetAction(Localization.Format("Disabled mods in {0}; running {1}.", group.Name, gameCommand));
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
                this.lastAction += Localization.Text(" Redraw failed; running the command anyway.");
                this.ExecuteGameCommand(gameCommand);
            }

            return true;
        }
        catch (Exception ex)
        {
            this.SetAction(Localization.Format("Could not disable mods in {0}: {1}", group.Name, ex.Message), warning: true);
            this.log.Warning(ex, "Mod Command Switcher could not disable group {GroupName}.", group.Name);
            return false;
        }
    }

    private bool ApplyGroupSelection(SwitchGroup group, SwitchMember target, Guid collectionId, out bool changed, out string error)
        => this.ApplyGroupStates(group, member => member == target, collectionId, out changed, out error);

    private bool ApplyIndependentMemberCommand(
        SwitchMember target,
        Guid collectionId,
        bool toggleEnabledState,
        out bool enabledAfter,
        out bool changed,
        out string error)
    {
        enabledAfter = false;
        changed = false;
        error = string.Empty;

        if (!this.TryReadSwitchState(collectionId, target, false, out var currentState, out error))
            return false;

        enabledAfter = toggleEnabledState ? !currentState.CurrentEnabled : true;
        var desiredState = currentState with { DesiredEnabled = enabledAfter };
        changed = WillChangeAppearance(desiredState);
        return ApplySwitchState(this, collectionId, desiredState, out error);
    }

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
            if (group.IndependentCommands
                || group.LastSelectedCollectionId != collectionId
                || string.IsNullOrWhiteSpace(group.LastSelectedModDirectory))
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
        this.lastAction = Localization.Text(message);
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

    private void RunGameCommandAfterSwitch(
        string command,
        Dalamud.Game.ClientState.Objects.Types.IGameObject player,
        bool redrawNeeded,
        Guid? glamourerDesignId)
    {
        command = NormalizeCommand(command);
        if (command.Length > 0 && !IsValidGameCommand(command))
        {
            this.lastAction += Localization.Text(" The optional game command is invalid; use a slash command with optional arguments.");
            command = string.Empty;
        }

        if (!redrawNeeded)
        {
            this.CompletePostSwitchActions(glamourerDesignId, command, player);
            return;
        }

        if (command.Length == 0 && glamourerDesignId is null)
        {
            this.RequestRedraw(player);
            return;
        }

        this.pendingGameCommand = command;
        this.pendingGlamourerDesignId = glamourerDesignId;
        this.pendingRedrawActor = player.Address;
        if (!this.RequestRedraw(player))
        {
            this.pendingGameCommand = string.Empty;
            this.pendingGlamourerDesignId = null;
            this.pendingRedrawActor = 0;
            this.CompletePostSwitchActions(glamourerDesignId, command, player);
        }
    }

    private void CompletePostSwitchActions(
        Guid? glamourerDesignId,
        string command,
        Dalamud.Game.ClientState.Objects.Types.IGameObject player)
    {
        if (glamourerDesignId is { } designId)
        {
            try
            {
                var result = this.applyGlamourerDesign.Invoke(designId, player.ObjectIndex, 0, ApplyFlagEx.DesignDefault);
                if (result == GlamourerApiEc.Success)
                {
                    this.lastAction += Localization.Format(" Applied linked Glamourer design {0}.", this.GetGlamourerDesignName(designId));
                    this.log.Information("Applied linked Glamourer design {DesignId}.", designId);
                }
                else
                {
                    this.lastAction += Localization.Format(" The linked Glamourer design could not be applied ({0}).", result);
                    this.log.Warning("Could not apply linked Glamourer design {DesignId}: {Result}.", designId, result);
                }
            }
            catch (Exception ex)
            {
                this.lastAction += Localization.Format(" The linked Glamourer design could not be applied: {0}", ex.Message);
                this.log.Warning(ex, "Could not apply linked Glamourer design {DesignId} after a mod switch.", designId);
            }
        }

        if (command.Length > 0)
            this.ExecuteGameCommand(command);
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
            this.lastAction += Localization.Text(" The mod state changed, but Penumbra could not redraw the character.");
            this.log.Warning(ex, "Could not redraw the local player after a mod switch.");
            return false;
        }
    }

    private void OnGameObjectRedrawn(nint actor, int _)
    {
        if (actor != this.pendingRedrawActor
            || (this.pendingGameCommand.Length == 0 && this.pendingGlamourerDesignId is null))
            return;

        var command = this.pendingGameCommand;
        var designId = this.pendingGlamourerDesignId;
        this.pendingGameCommand = string.Empty;
        this.pendingGlamourerDesignId = null;
        this.pendingRedrawActor = 0;
        this.framework.RunOnFrameworkThread(() =>
        {
            if (this.objectTable.LocalPlayer is { } player)
                this.CompletePostSwitchActions(designId, command, player);
        });
    }

    private void ExecuteGameCommand(string command)
    {
        try
        {
            var shell = RaptureShellModule.Instance();
            var ui = UIModule.Instance();
            if (shell is null || ui is null)
            {
                this.lastAction = "The in-game command could not run.";
                return;
            }

            using var gameCommand = new Utf8String(this.ResolveGlamourerDesignName(command));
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
            this.lastAction = Localization.Format("The in-game command failed: {0}", ex.Message);
            this.log.Warning(ex, "Could not execute optional game command {Command}.", command);
        }
    }

    private string ResolveGlamourerDesignName(string command)
    {
        var normalized = NormalizeCommand(command);
        var commandEnd = normalized.IndexOfAny([' ', '\t']);
        if (commandEnd < 0 || !string.Equals(normalized[..commandEnd], "/glamour", StringComparison.OrdinalIgnoreCase))
            return command;

        var argumentStart = commandEnd;
        while (argumentStart < normalized.Length && char.IsWhiteSpace(normalized[argumentStart]))
            ++argumentStart;
        var argumentEnd = argumentStart;
        while (argumentEnd < normalized.Length && !char.IsWhiteSpace(normalized[argumentEnd]))
            ++argumentEnd;
        if (!string.Equals(normalized[argumentStart..argumentEnd], "apply", StringComparison.OrdinalIgnoreCase))
            return command;

        var designStart = argumentEnd;
        while (designStart < normalized.Length && char.IsWhiteSpace(normalized[designStart]))
            ++designStart;
        var separator = normalized.IndexOf('|', designStart);
        if (separator < 0)
            return command;

        var designName = normalized[designStart..separator].Trim();
        if (designName.Length >= 2
            && designName[0] == designName[^1]
            && designName[0] is '\'' or '"')
            designName = designName[1..^1];

        // Glamourer reserves names beginning with "Random" for random-design filters.
        // Use the saved design's ID when a real design has that name, so the command
        // resolves to the intended design instead of treating its name as a filter.
        if (!designName.StartsWith("Random ", StringComparison.OrdinalIgnoreCase))
            return command;

        var match = this.glamourerDesigns.FirstOrDefault(design =>
            string.Equals(design.Value, designName, StringComparison.OrdinalIgnoreCase));
        if (match.Key == Guid.Empty)
            return command;

        return normalized[..designStart] + match.Key + normalized[separator..];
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
            ImGui.TextDisabled(Localization.Format("Penumbra: {0}    Character collection: {1}",
                LocalizeStatus(this.apiStatus),
                this.activeCollectionName is "Not logged in" or "Could not resolve character collection"
                    ? Localization.Text(this.activeCollectionName) : this.activeCollectionName));

            var description = Localization.Text("Switch mod variants with commands; optionally run an in-game command after each switch.");
            var descriptionWidth = ImGui.CalcTextSize(description).X;
            var supportButtonLabel = Localization.Text("Support on Ko-fi");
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

            ImGui.TextDisabled(Localization.Format("{0} commands registered · {1}",
                this.registeredCommands.Count + this.registeredStandaloneCommands.Count, LocalizeStatus(this.lastAction)));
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
        ImGui.TextUnformatted(Localization.Text("Groups"));
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##group-filter", Localization.Text("Filter folders, groups, or mods..."), ref this.groupFilter, 128);

        ImGui.Separator();

        var toolbarHeight = ImGui.GetFrameHeightWithSpacing() + 6f;
        ImGui.BeginChild("GroupTreeEntries", new System.Numerics.Vector2(0, -toolbarHeight), false, ImGuiWindowFlags.None);
        if (this.configuration.Folders.Count == 0 && !this.configuration.Groups.Any(group => group.FolderName.Length == 0))
        {
            ImGui.TextDisabled(Localization.Text("Create a group to get started. Folders are optional."));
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
                this.ResetInstalledModPickerState();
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

        var selectedGroupFolder = selectedGroup
            ? this.configuration.Groups[this.selectedGroupIndex].FolderName
            : string.Empty;
        var createFolderTooltip = selectedFolder
            ? Localization.Format("Create a subfolder inside {0}", this.selectedFolderName)
            : selectedGroup && selectedGroupFolder.Length > 0
                ? Localization.Format("Create a subfolder inside {0}", selectedGroupFolder)
                : Localization.Text("Create a top-level folder");
        if (DrawNavigationIconButton(FontAwesomeIcon.FolderPlus, createFolderTooltip))
        {
            this.newFolderName = string.Empty;
            this.newFolderError = string.Empty;
            ImGui.OpenPopup("CreateFolderPopup");
        }

        ImGui.SameLine();
        if (DrawNavigationIconButton(FontAwesomeIcon.Plus, Localization.Text("Create a group in the selected folder")))
        {
            this.newGroupName = string.Empty;
            this.newGroupError = string.Empty;
            ImGui.OpenPopup("CreateGroupPopup");
        }

        ImGui.SameLine();
        var canDelete = selectedGroup || selectedFolder;
        var deleteTooltip = selectedGroup
            ? Localization.Text("Delete the selected group. Hold Ctrl+Shift while clicking to confirm.")
            : selectedFolder
                ? Localization.Text("Delete this folder and all its subfolders and groups. Hold Ctrl+Shift while clicking to confirm.")
                : Localization.Text("Select a group or folder to delete it.");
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
        var submit = ImGui.InputTextWithHint("##new-folder-name", Localization.Text("Folder name"), ref this.newFolderName, 128,
            ImGuiInputTextFlags.EnterReturnsTrue);
        var hasName = !string.IsNullOrWhiteSpace(this.newFolderName);
        if (submit && hasName && this.CreateFolder(this.newFolderName))
            ImGui.CloseCurrentPopup();

        ImGui.BeginDisabled(!hasName);
        if (ImGui.Button(Localization.Text("Create")))
        {
            if (this.CreateFolder(this.newFolderName))
                ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Localization.Text("Cancel")))
            ImGui.CloseCurrentPopup();
        if (this.newFolderError.Length > 0)
            ImGui.TextWrapped(Localization.Text(this.newFolderError));
        ImGui.EndPopup();
    }

    private void DrawCreateGroupPopup()
    {
        if (!ImGui.BeginPopup("CreateGroupPopup"))
            return;

        ImGui.SetNextItemWidth(230);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var submit = ImGui.InputTextWithHint("##new-group-name", Localization.Text("Group name"), ref this.newGroupName, 128,
            ImGuiInputTextFlags.EnterReturnsTrue);
        var hasName = !string.IsNullOrWhiteSpace(this.newGroupName);
        if (submit && hasName && this.CreateGroup(this.newGroupName))
            ImGui.CloseCurrentPopup();

        ImGui.BeginDisabled(!hasName);
        if (ImGui.Button(Localization.Text("Create")))
        {
            if (this.CreateGroup(this.newGroupName))
                ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Localization.Text("Cancel")))
            ImGui.CloseCurrentPopup();
        if (this.newGroupError.Length > 0)
            ImGui.TextWrapped(Localization.Text(this.newGroupError));
        ImGui.EndPopup();
    }

    private void DrawRenamePopup()
    {
        if (!ImGui.BeginPopup("RenameNavigationItemPopup"))
            return;

        ImGui.SetNextItemWidth(230);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        var submit = ImGui.InputTextWithHint("##rename-navigation-item", Localization.Text("Enter a new name"), ref this.renameDraft, 128,
            ImGuiInputTextFlags.EnterReturnsTrue);
        var hasName = !string.IsNullOrWhiteSpace(this.renameDraft);
        if (submit && hasName && this.CommitNavigationRename())
            ImGui.CloseCurrentPopup();

        ImGui.BeginDisabled(!hasName);
        if (ImGui.Button(Localization.Text("Rename")))
        {
            if (this.CommitNavigationRename())
                ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Localization.Text("Cancel")))
            ImGui.CloseCurrentPopup();
        if (this.renameError.Length > 0)
            ImGui.TextWrapped(Localization.Text(this.renameError));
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
            if (ImGui.MenuItem(Localization.Text("Rename")))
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
                ImGui.TextUnformatted(Localization.Format("Move {0} inside another folder", folderName));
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
            var nextGroupIndex = this.selectedGroupIndex == entry.Index ? -1 : entry.Index;
            if (nextGroupIndex != this.selectedGroupIndex)
                this.ResetInstalledModPickerState();
            this.selectedGroupIndex = nextGroupIndex;
            this.selectedFolderName = null;
        }
        else if (groupRightClicked)
        {
            if (this.selectedGroupIndex != entry.Index)
                this.ResetInstalledModPickerState();
            this.selectedGroupIndex = entry.Index;
            this.selectedFolderName = null;
        }

        var groupContextOpen = ImGui.BeginPopupContextItem("GroupContextMenu");
        if (groupContextOpen)
        {
            if (ImGui.MenuItem(Localization.Text("Rename")))
                this.StartGroupRename(entry.Index);
            ImGui.EndPopup();
        }

        if (!groupContextOpen)
        {
            this.AcceptNavigationDrop(entry.Group.FolderName);

            if (ImGui.BeginDragDropSource())
            {
                ImGui.SetDragDropPayload("ModCommandSwitcherGroup"u8, BitConverter.GetBytes(entry.Index), ImGuiCond.Once);
                ImGui.TextUnformatted(Localization.Format("Move {0} to another folder", entry.Group.Name));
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
            || group.SelectedEffectKey.Contains(this.groupFilter, StringComparison.OrdinalIgnoreCase);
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
            this.newFolderError = Localization.Format("A folder named {0} already exists.", name);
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
            ? Localization.Format("Created top-level folder {0}.", name)
            : Localization.Format("Created folder {0} inside {1}.", name, parentFolder);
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
            this.newGroupError = Localization.Format("A group named {0} already exists.", name);
            return false;
        }

        var folder = this.selectedFolderName;
        if (folder is null && this.selectedGroupIndex >= 0 && this.selectedGroupIndex < this.configuration.Groups.Count)
            folder = this.configuration.Groups[this.selectedGroupIndex].FolderName;
        if (folder is null || (folder.Length > 0 && !this.configuration.Folders.Contains(folder, StringComparer.OrdinalIgnoreCase)))
            folder = string.Empty;

        var group = new SwitchGroup
        {
            Name = name,
            FolderName = folder,
            RunSelectedEmoteAfterSwitch = true,
        };
        this.configuration.Groups.Add(group);
        this.ResetInstalledModPickerState();
        this.selectedGroupIndex = this.configuration.Groups.Count - 1;
        this.selectedFolderName = null;
        if (folder.Length > 0)
            this.ExpandFolderPath(folder);
        this.SaveConfiguration();
        this.RebuildCommandHandlers();
        this.lastAction = Localization.Format("Created group {0}.", name);
        return true;
    }

    private void SelectFolder(string folderName)
    {
        this.ResetInstalledModPickerState();
        this.selectedFolderName = folderName;
        this.selectedGroupIndex = -1;
    }

    private void ResetInstalledModPickerState()
    {
        this.selectedModDirectory = string.Empty;
        this.modSearch = string.Empty;
        this.effectSearch = string.Empty;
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
        var foldersToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingFolders = new Stack<string>();
        pendingFolders.Push(folderName);
        while (pendingFolders.TryPop(out var currentFolder))
        {
            if (!foldersToDelete.Add(currentFolder))
                continue;

            foreach (var childFolder in this.GetChildFolders(currentFolder))
                pendingFolders.Push(childFolder);
        }

        var removedGroupCount = this.configuration.Groups.RemoveAll(group => foldersToDelete.Contains(group.FolderName));
        this.configuration.Folders.RemoveAll(foldersToDelete.Contains);
        foreach (var parentKey in this.configuration.FolderParents.Keys.Where(foldersToDelete.Contains).ToArray())
            this.configuration.FolderParents.Remove(parentKey);
        foreach (var removedFolder in foldersToDelete)
            this.foldersToExpand.Remove(removedFolder);

        this.SaveConfiguration();
        this.RebuildCommandHandlers();
        this.selectedGroupIndex = -1;
        this.selectedFolderName = parentFolder.Length > 0
            && !foldersToDelete.Contains(parentFolder)
            && this.configuration.Folders.Contains(parentFolder, StringComparer.OrdinalIgnoreCase)
                ? parentFolder
                : null;
        if (this.selectedFolderName is not null)
            this.ExpandFolderPath(this.selectedFolderName);

        this.lastAction = Localization.Format("Deleted folder {0} and all nested contents ({1} groups, {2} subfolders).", folderName, removedGroupCount, Math.Max(0, foldersToDelete.Count - 1));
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
            this.renameError = Localization.Format("A folder named {0} already exists.", newName);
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
        this.lastAction = Localization.Format("Renamed folder to {0}.", newName);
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
            this.renameError = Localization.Format("A group named {0} already exists.", newName);
            return false;
        }

        var group = this.configuration.Groups[groupIndex];
        if (string.Equals(group.Name, newName, StringComparison.Ordinal))
            return true;

        group.Name = newName;
        this.SaveConfiguration();
        this.lastAction = Localization.Format("Renamed group to {0}.", newName);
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
            ? Localization.Format("Moved {0} out of its folder.", group.Name)
            : Localization.Format("Moved {0} to {1}.", group.Name, folderName);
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
            ? Localization.Format("Moved {0} to the top level.", sourceFolder)
            : Localization.Format("Moved {0} inside {1}.", sourceFolder, destinationFolder);
    }

    private void DeleteGroup(int groupIndex)
    {
        if (groupIndex < 0 || groupIndex >= this.configuration.Groups.Count)
            return;

        var group = this.configuration.Groups[groupIndex];
        this.configuration.Groups.RemoveAt(groupIndex);
        this.ResetInstalledModPickerState();
        if (this.configuration.Groups.Count == 0)
            this.selectedGroupIndex = -1;
        else if (this.selectedGroupIndex == groupIndex)
            this.selectedGroupIndex = Math.Min(groupIndex, this.configuration.Groups.Count - 1);
        else if (this.selectedGroupIndex > groupIndex)
            --this.selectedGroupIndex;

        this.SaveConfiguration();
        this.RebuildCommandHandlers();
        this.lastAction = Localization.Format("Deleted switch group {0}.", group.Name);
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

        ImGui.TextDisabled(Localization.Text("SELECT A GROUP"));
        ImGui.Separator();
        ImGui.TextWrapped(Localization.Text("Choose a group from the folder tree to add mods and edit its commands. Right-click a folder or group in the tree to rename it."));
    }

    private void DrawSelectedFolder()
    {
        var selectedFolder = this.selectedFolderName!;
        ImGui.TextDisabled(Localization.Text("FOLDER"));
        ImGui.Separator();
        ImGui.TextUnformatted(selectedFolder);

        var count = this.configuration.Groups.Count(group =>
            string.Equals(group.FolderName, selectedFolder, StringComparison.OrdinalIgnoreCase));
        var childFolderCount = this.GetChildFolders(selectedFolder).Length;
        ImGui.TextDisabled(Localization.Format("{0} groups · {1} subfolders. Deleting this folder removes all nested folders and groups.", count, childFolderCount));
        ImGui.TextWrapped(Localization.Text("Right-click this folder in the navigation tree to rename it."));
    }

    private void DrawSelectedGroup()
    {
        if (this.selectedGroupIndex < 0 || this.selectedGroupIndex >= this.configuration.Groups.Count)
            return;

        var group = this.configuration.Groups[this.selectedGroupIndex];
        ImGui.TextDisabled(Localization.Text("SWITCH GROUP"));
        ImGui.SameLine();
        ImGui.TextUnformatted(group.Name);
        ImGui.Separator();
        if (!group.IndependentCommands)
            this.DrawEffectTargetPicker(group);
        this.DrawGroupGameCommand(group);

        this.DrawInstalledModPicker(group);
        ImGui.Separator();

        if (group.Members.Count == 0 && group.StandaloneCommands.Count == 0)
            ImGui.TextDisabled(Localization.Text("No mods in this group yet."));

        foreach (var member in group.Members.ToArray())
        {
            ImGui.PushID(this.selectedGroupIndex);
            ImGui.PushID(member.ModDirectory);
            ImGui.Separator();
            ImGui.TextWrapped($"{member.ModName}  ({member.ModDirectory})");

            var command = member.Command;
            ImGui.SetNextItemWidth(240);
            if (ImGui.InputText(Localization.Text("Switch command"), ref command, 64))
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
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.65f, 0.2f, 1f), Localization.Text(issue));

            if (this.GetEffectiveGroupMode(group) == GroupMode.Advanced)
            {
                var afterSwitchCommand = member.AfterSwitchCommand;
                var commandLabel = group.IndependentCommands ? Localization.Text("In-game command on enable") : Localization.Text("In-game command after switch");
                var commandHint = group.IndependentCommands ? Localization.Text("Optional, e.g. /hum") : Localization.Text("Enter command...");
                ImGui.SetNextItemWidth(420);
                if (ImGui.InputTextWithHint(commandLabel, commandHint, ref afterSwitchCommand, 256))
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
                    ImGui.TextColored(new System.Numerics.Vector4(1f, 0.65f, 0.2f, 1f), Localization.Text("Use a slash command, with optional arguments."));
            }

            if (ImGui.Button(Localization.Text("Test switch")))
                this.Activate(member);

            ImGui.SameLine();
            if (this.CanLinkGlamourerDesign(member))
            {
                this.DrawGlamourerDesignLink(member);
                ImGui.SameLine();
            }

            if (group.IndependentCommands && this.ModSupportsToggle(member))
            {
                var toggleEnabledState = member.ToggleEnabledOnCommand;
                if (ImGui.Checkbox(Localization.Text("Toggle on/off##toggle-mod-state"), ref toggleEnabledState))
                {
                    member.ToggleEnabledOnCommand = toggleEnabledState;
                    this.SaveConfiguration();
                }

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(Localization.Text("This command flips only this mod's enabled state. Other group members stay unchanged."));
            }

            ImGui.SetCursorPosX(Math.Max(0f, ImGui.GetWindowContentRegionMax().X - ImGui.GetFrameHeight()));
            if (DrawNavigationIconButton(FontAwesomeIcon.Trash, Localization.Text("Remove this mod from the group.")))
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
                this.lastAction = Localization.Format("Removed {0} from {1}.", member.ModName, group.Name);
            }

            ImGui.PopID();
            ImGui.PopID();
        }

        this.DrawStandaloneCommands(group);
        ImGui.Separator();
    }

    private void DrawStandaloneCommands(SwitchGroup group)
    {
        if (!group.IndependentCommands && group.StandaloneCommands.Count == 0)
            return;

        ImGui.Separator();
        ImGui.TextDisabled(Localization.Text("COMMAND SHORTCUTS"));

        ImGui.TextDisabled(Localization.Text("Runs a game or plugin command without changing a mod."));
        if (!group.IndependentCommands && group.StandaloneCommands.Count > 0)
            ImGui.TextDisabled(Localization.Text("Turn on Independent commands to add more command-only entries."));

        for (var index = 0; index < group.StandaloneCommands.Count; ++index)
        {
            var entry = group.StandaloneCommands[index];
            ImGui.PushID("command-only-entry");
            ImGui.PushID(index);

            var command = entry.Command;
            ImGui.SetNextItemWidth(260);
            if (ImGui.InputTextWithHint(Localization.Text("Command"), Localization.Text("e.g. /sing"), ref command, 64))
            {
                entry.Command = command;
                this.SaveConfiguration();
                this.ScheduleCommandHandlerRefresh();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                entry.Command = NormalizeCommand(entry.Command);
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }

            if (this.standaloneCommandIssues.TryGetValue(entry, out var issue))
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.65f, 0.2f, 1f), Localization.Text(issue));

            var gameCommand = entry.GameCommand;
            ImGui.SetNextItemWidth(520);
            if (ImGui.InputTextWithHint(Localization.Text("Command to run"), Localization.Text("e.g. /glamour apply Outfit | <me>"), ref gameCommand, 1024))
            {
                entry.GameCommand = gameCommand;
                this.SaveConfiguration();
                this.ScheduleCommandHandlerRefresh();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                entry.GameCommand = NormalizeCommand(entry.GameCommand);
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }

            ImGui.SetCursorPosX(Math.Max(0f, ImGui.GetWindowContentRegionMax().X - ImGui.GetFrameHeight()));
            if (DrawNavigationIconButton(FontAwesomeIcon.Trash, Localization.Text("Remove this command-only entry.")))
            {
                group.StandaloneCommands.Remove(entry);
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }

            ImGui.PopID();
            ImGui.PopID();
        }
    }

    private bool CanLinkGlamourerDesign(SwitchMember _) => this.glamourerStatus == "Connected";

    private void DrawGlamourerDesignLink(SwitchMember member)
    {
        if (ImGui.Button(Localization.Text("Apply a Glamourer design")))
        {
            this.glamourerDesignSearch = string.Empty;
            ImGui.OpenPopup("##glamourer-design-link");
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(member.GlamourerDesignId is null
                ? Localization.Text("Link a design to apply it when this mod's switch command runs.")
                : Localization.Format("Current link: {0}. Click to change or remove it.", this.GetGlamourerDesignName(member.GlamourerDesignId.Value)));

        if (member.GlamourerDesignId is { } linkedId)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(this.GetGlamourerDesignName(linkedId));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Localization.Text("This design is applied after the mod switch and redraw."));
        }

        if (!ImGui.BeginPopup("##glamourer-design-link"))
            return;

        ImGui.TextDisabled(Localization.Text("This design applies when this mod's switch command runs."));
        ImGui.Separator();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("##glamourer-design-search", Localization.Text("Search designs..."), ref this.glamourerDesignSearch, 128);

        var matchingDesigns = this.glamourerDesigns
            .Where(design => this.glamourerDesignSearch.Length == 0
                || design.Value.Contains(this.glamourerDesignSearch, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var listHeight = Math.Clamp(matchingDesigns.Length * 24f, 72f, 280f);
        if (ImGui.BeginChild("##glamourer-design-list", new System.Numerics.Vector2(360f, listHeight), true))
        {
            if (ImGui.Selectable(Localization.Text("No design linked"), member.GlamourerDesignId is null))
            {
                member.GlamourerDesignId = null;
                this.SaveConfiguration();
                ImGui.CloseCurrentPopup();
            }

            foreach (var design in matchingDesigns)
            {
                ImGui.PushID(design.Key.ToString());
                var isSelected = member.GlamourerDesignId == design.Key;
                if (ImGui.Selectable(FormatGlamourerDesignLabel(design), isSelected))
                {
                    member.GlamourerDesignId = design.Key;
                    this.SaveConfiguration();
                    ImGui.CloseCurrentPopup();
                }

                if (isSelected)
                    ImGui.SetItemDefaultFocus();
                ImGui.PopID();
            }

            if (matchingDesigns.Length == 0)
                ImGui.TextDisabled(Localization.Text("No matching designs."));
        }
        ImGui.EndChild();
        ImGui.EndPopup();
    }

    private static string FormatGlamourerDesignLabel(KeyValuePair<Guid, string> design)
        => $"{design.Value} ({design.Key.ToString()[..8]})";

    private void DrawGroupGameCommand(SwitchGroup group)
    {
        const float panelHeight = 170f;
        ImGui.BeginChild("##group-game-command-panel", new System.Numerics.Vector2(-1, panelHeight), true, ImGuiWindowFlags.None);
        var target = this.GetSelectedEffect(group);
        if (group.IndependentCommands)
        {
            ImGui.TextWrapped(Localization.Text("Commands only affect their assigned mod. Other group members stay as they are, so this mode does not handle conflicts."));
            ImGui.TextWrapped(Localization.Text("Set an optional in-game command per mod to run after enabling it. Customisation and sound/voice mods can use the per-mod toggle to flip only that mod on or off."));
            ImGui.TextWrapped(Localization.Text("Use Add command beside Add mod to create a shortcut that runs a game or plugin command without changing a mod."));
        }
        else if (this.IsEmoteTarget(group))
        {
            var nativeCommands = target?.NativeEmoteCommands ?? [];
            var nativeCommand = nativeCommands.FirstOrDefault();
            ImGui.TextWrapped(Localization.Text("Emote groups use the selected emote's native command. Each mod keeps its own switch command."));

            var runSelectedEmote = group.RunSelectedEmoteAfterSwitch && nativeCommand is not null;
            ImGui.BeginDisabled(nativeCommand is null);
            if (ImGui.Checkbox(
                    Localization.Format("Automatically play {0} after switching##run-selected-emote", nativeCommand ?? Localization.Text("this emote")),
                    ref runSelectedEmote))
            {
                group.RunSelectedEmoteAfterSwitch = runSelectedEmote;
                this.SaveConfiguration();
            }
            ImGui.EndDisabled();

            if (nativeCommand is null)
                ImGui.TextDisabled(Localization.Text("No native slash command was found for this emote."));
            else if (runSelectedEmote)
                ImGui.TextDisabled(Localization.Format("Runs {0} after the mod switch and redraw.", nativeCommand));

            if (nativeCommand is not null)
            {
                var enableVanillaFallback = group.EnableVanillaFallbackCommand;
                if (ImGui.Checkbox(Localization.Format("Typing {0} plays the vanilla emote##vanilla-emote", nativeCommand), ref enableVanillaFallback))
                {
                    group.EnableVanillaFallbackCommand = enableVanillaFallback;
                    this.SaveConfiguration();
                    this.RebuildCommandHandlers();
                }

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(Localization.Text("Disables this group's mods, redraws if needed, then runs the selected vanilla emote."));

                if (this.groupCommandIssues.TryGetValue(group, out var issue))
                    ImGui.TextColored(new System.Numerics.Vector4(1f, 0.65f, 0.2f, 1f), Localization.Text(issue));
            }
        }
        else if (this.IsMountTarget(group))
        {
            var mountCommand = this.GetMountCommandForGroup(group);
            ImGui.TextWrapped(Localization.Text("Mount groups use one shared command."));
            if (mountCommand.Length > 0)
            {
                var runMount = group.RunSelectedMountAfterSwitch;
                if (ImGui.Checkbox(Localization.Format("Run {0} after switching##run-selected-mount", mountCommand), ref runMount))
                {
                    group.RunSelectedMountAfterSwitch = runMount;
                    this.SaveConfiguration();
                }
            }
            else
                ImGui.TextDisabled(Localization.Text("The selected mount command could not be resolved."));
        }
        else if (!string.IsNullOrWhiteSpace(group.SelectedEffectKey))
        {
            ImGui.TextWrapped(Localization.Text("Set an optional in-game command to run after switching each mod. Leave it blank if switching the mod is all you need."));
            ImGui.TextWrapped(Localization.Text("For gear, apply its matching Glamourer design, e.g. /glamour apply Outfit | <me>."));
        }
        else
            ImGui.TextDisabled(Localization.Text("Select an affected item to set this group's command behavior and import all mods affecting the selected item."));

        var independentCommands = group.IndependentCommands;
        var style = ImGui.GetStyle();
        var checkboxLabel = Localization.Text("Independent commands");
        var checkboxWidth = ImGui.GetFrameHeight() + style.ItemInnerSpacing.X + ImGui.CalcTextSize(checkboxLabel).X;
        var checkboxX = Math.Max(0f, ImGui.GetWindowContentRegionMax().X - checkboxWidth);
        var checkboxY = panelHeight - ImGui.GetFrameHeight() - style.WindowPadding.Y;
        ImGui.SetCursorPos(new System.Numerics.Vector2(checkboxX, checkboxY));
        if (ImGui.Checkbox($"{checkboxLabel}##independent-commands", ref independentCommands))
        {
            group.IndependentCommands = independentCommands;
            if (independentCommands)
            {
                group.LastSelectedCollectionId = null;
                group.LastSelectedModDirectory = string.Empty;
            }

            this.SaveConfiguration();
            this.RebuildCommandHandlers();
        }

        ImGui.EndChild();
    }

    private static GroupMode GetGroupMode(SwitchGroup group)
        => Enum.TryParse<GroupMode>(group.Mode, true, out var mode) ? mode : GroupMode.Emote;

    private static bool IsBroadTargetEffect(string key)
    {
        key = key.Trim();
        return key.Equals("Sound", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Animation", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Vfx", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Visual Effect", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Sound:", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Animation:", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Vfx:", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Visual Effect:", StringComparison.OrdinalIgnoreCase);
    }

    private GroupMode GetEffectiveGroupMode(SwitchGroup group)
        => !group.IndependentCommands && (this.IsEmoteTarget(group) || this.IsMountTarget(group))
            ? GroupMode.Emote
            : GroupMode.Advanced;

    private static GroupMode GetGroupModeForTargetKey(string effectKey)
    {
        if (string.IsNullOrWhiteSpace(effectKey))
            return GroupMode.Advanced;

        return effectKey.StartsWith("Emote:", StringComparison.OrdinalIgnoreCase)
            || effectKey.EndsWith("(Mount)", StringComparison.OrdinalIgnoreCase)
            ? GroupMode.Emote
            : GroupMode.Advanced;
    }

    private bool AssignGroupModeForTarget(SwitchGroup group)
    {
        var mode = this.IsEmoteTarget(group) || this.IsMountTarget(group)
            ? GroupMode.Emote
            : GroupMode.Advanced;
        if (GetGroupMode(group) == mode && group.UsePerModCommands == (mode == GroupMode.Advanced))
            return false;

        group.Mode = mode.ToString();
        group.UsePerModCommands = mode == GroupMode.Advanced;
        return true;
    }

    private void SyncTargetGroupModes()
    {
        var changed = false;
        foreach (var group in this.configuration.Groups)
            changed |= this.AssignGroupModeForTarget(group);

        if (changed)
            this.SaveConfiguration();
    }

    private string GetMountCommandForGroup(SwitchGroup group)
    {
        var mountName = this.GetSelectedEffect(group)?.Key ?? group.SelectedEffectKey;
        const string mountSuffix = "(Mount)";
        if (mountName.EndsWith(mountSuffix, StringComparison.OrdinalIgnoreCase))
            mountName = mountName[..^mountSuffix.Length].Trim();
        else if (mountName.StartsWith("Mount:", StringComparison.OrdinalIgnoreCase))
            mountName = mountName["Mount:".Length..].Trim();

        if (mountName.Length == 0)
            return string.Empty;

        mountName = mountName.Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"{this.GetMountCommand()} \"{mountName}\"";
    }

    private string GetMountCommand()
    {
        if (this.localizedMountCommand is not null)
            return this.localizedMountCommand;

        this.localizedMountCommand = "/mount";
        if (this.clientState.ClientLanguage == ClientLanguage.English)
            return this.localizedMountCommand;

        try
        {
            var english = this.dataManager.GetExcelSheet<LuminaTextCommand>(ClientLanguage.English)
                .FirstOrDefault(row => string.Equals(row.Command.ExtractText(), "/mount", StringComparison.OrdinalIgnoreCase));
            if (english.RowId != 0
                && this.dataManager.GetExcelSheet<LuminaTextCommand>(this.clientState.ClientLanguage).TryGetRow(english.RowId, out var localized)
                && NormalizeNativeEmoteCommand(localized.Command.ExtractText()) is { } command)
                this.localizedMountCommand = command;
        }
        catch (Exception ex)
        {
            this.log.Debug(ex, "Could not resolve the localized mount command.");
        }
        return this.localizedMountCommand;
    }

    private ChangedEffect? GetSelectedEffect(SwitchGroup group)
        => this.installedMods
                .SelectMany(mod => mod.Effects)
                .Where(effect => MatchesTarget(group, effect))
                .OrderByDescending(effect => effect.NativeEmoteCommands.Length > 0)
                .FirstOrDefault();

    private static bool MatchesTarget(SwitchGroup group, ChangedEffect effect)
        => group.SelectedEffectId.Length > 0
            ? string.Equals(effect.GameId, group.SelectedEffectId, StringComparison.OrdinalIgnoreCase)
            : group.SelectedEffectKey.Length > 0 && string.Equals(effect.Key, group.SelectedEffectKey, StringComparison.OrdinalIgnoreCase);

    private static string EffectIdentity(ChangedEffect effect)
        => effect.GameId.Length > 0 ? effect.GameId : "key:" + effect.Key;

    private bool IsEmoteTarget(SwitchGroup group)
    {
        var effect = this.GetSelectedEffect(group);
        return string.Equals(effect?.TypeName, "Emote", StringComparison.OrdinalIgnoreCase)
            || group.SelectedEffectKey.StartsWith("Emote:", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsMountTarget(SwitchGroup group)
    {
        var effect = this.GetSelectedEffect(group);
        return string.Equals(effect?.TypeName, "Mount", StringComparison.OrdinalIgnoreCase)
            || group.SelectedEffectKey.EndsWith("(Mount)", StringComparison.OrdinalIgnoreCase);
    }

    private bool ModSupportsToggle(SwitchMember member)
        => this.installedMods.FirstOrDefault(mod =>
                string.Equals(mod.Directory, member.ModDirectory, StringComparison.OrdinalIgnoreCase))?.Effects
            .Any(effect => effect.Key.StartsWith("Customization:", StringComparison.OrdinalIgnoreCase)
                || effect.TypeName.Equals("Customization", StringComparison.OrdinalIgnoreCase)
                || effect.Key.Equals("Sound", StringComparison.OrdinalIgnoreCase)
                || effect.Key.Equals("Voice", StringComparison.OrdinalIgnoreCase)
                || effect.Key.StartsWith("Voice:", StringComparison.OrdinalIgnoreCase)
                || effect.TypeName.Equals("Sound", StringComparison.OrdinalIgnoreCase)
                || effect.TypeName.Equals("Voice", StringComparison.OrdinalIgnoreCase)) == true;

    private string[] GetNativeEmoteCommandsForGroup(SwitchGroup group)
        => this.IsEmoteTarget(group) ? this.GetSelectedEffect(group)?.NativeEmoteCommands ?? [] : [];

    private static string FormatEffectLabel(ChangedEffect effect)
    {
        if (!string.Equals(effect.TypeName, "Emote", StringComparison.OrdinalIgnoreCase)
            && !effect.Key.StartsWith("Emote:", StringComparison.OrdinalIgnoreCase))
            return effect.DisplayName;

        var emoteName = effect.DisplayName.StartsWith("Emote:", StringComparison.OrdinalIgnoreCase)
            ? effect.DisplayName["Emote:".Length..].Trim()
            : effect.DisplayName;
        return effect.NativeEmoteCommands.Length == 0
            ? emoteName
            : $"{emoteName} — {string.Join(", ", effect.NativeEmoteCommands)}";
    }

    private void DrawEffectTargetPicker(SwitchGroup group)
    {
        var memberDirectories = group.Members
            .Select(member => member.ModDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allEffects = this.installedMods
            .SelectMany(mod => mod.Effects)
            .Where(effect => !string.IsNullOrWhiteSpace(effect.Key) && !IsBroadTargetEffect(effect.Key))
            .GroupBy(EffectIdentity, StringComparer.OrdinalIgnoreCase)
            .Select(effects => effects
                .OrderByDescending(effect => effect.NativeEmoteCommands.Length > 0)
                .First())
            .OrderBy(FormatEffectLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(effect => effect.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var groupEffectKeys = this.installedMods
            .Where(mod => memberDirectories.Contains(mod.Directory))
            .SelectMany(mod => mod.Effects)
            .Select(EffectIdentity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groupEffects = allEffects.Where(effect => groupEffectKeys.Contains(EffectIdentity(effect))).ToArray();
        var otherEffects = allEffects.Where(effect => !groupEffectKeys.Contains(EffectIdentity(effect))).ToArray();
        var selectedEffect = this.GetSelectedEffect(group);
        var preview = selectedEffect is not null
            ? FormatEffectLabel(selectedEffect)
            : string.IsNullOrWhiteSpace(group.SelectedEffectKey)
                ? Localization.Text("Select an affected item...")
                : group.SelectedEffectKey;

        ImGui.TextUnformatted(Localization.Text("Group target"));
        ImGui.SameLine();
        var targetWidth = Math.Clamp(ImGui.GetContentRegionAvail().X - 125f, 240f, 620f);
        ImGui.SetNextItemWidth(targetWidth);
        ImGui.SetNextWindowSizeConstraints(new System.Numerics.Vector2(300f, 0), new System.Numerics.Vector2(720f, 480f));
        ImGui.BeginDisabled(allEffects.Length == 0);
        if (ImGui.BeginCombo("##effect-picker", preview))
        {
            ImGui.SetNextItemWidth(-1);
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            ImGui.InputTextWithHint("##effect-search", Localization.Text("Search emote, item, mount, or other effect..."), ref this.effectSearch, 128);

            var search = this.effectSearch.Trim();
            if (ImGui.Selectable(Localization.Text("Clear group target##clear-effect-target"), selectedEffect is null))
            {
                group.SelectedEffectKey = string.Empty;
                group.SelectedEffectId = string.Empty;
                this.AssignGroupModeForTarget(group);
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }

            DrawEffects(groupEffects, Localization.Text("Effects in this group"));
            if (otherEffects.Length > 0)
            {
                if (groupEffects.Length > 0)
                    ImGui.Separator();
                DrawEffects(otherEffects, Localization.Text("Other installed effects"));
            }

            ImGui.EndCombo();

            void DrawEffects(ChangedEffect[] effects, string heading)
            {
                var matching = effects
                    .Where(effect => search.Length == 0
                        || effect.Key.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || FormatEffectLabel(effect).Contains(search, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matching.Length == 0)
                    return;

                ImGui.TextDisabled(heading);
                foreach (var effect in matching)
                {
                    ImGui.PushID(effect.Key);
                    var isSelected = MatchesTarget(group, effect);
                    if (ImGui.Selectable(FormatEffectLabel(effect), isSelected))
                    {
                        group.SelectedEffectKey = effect.Key;
                        group.SelectedEffectId = effect.GameId;
                        this.AssignGroupModeForTarget(group);
                        this.SaveConfiguration();
                        this.RebuildCommandHandlers();
                    }

                    if (isSelected)
                        ImGui.SetItemDefaultFocus();
                    if (ImGui.IsItemHovered() && effect.NativeEmoteCommands.Length > 1)
                        ImGui.SetTooltip(Localization.Format("Native emote commands: {0}", string.Join(", ", effect.NativeEmoteCommands)));
                    ImGui.PopID();
                }
            }
        }
        ImGui.EndDisabled();

        ImGui.SameLine();
        var alreadyImported = memberDirectories;
        var affectedMods = selectedEffect is null
            ? []
            : this.installedMods
                .Where(mod => mod.Effects.Any(effect =>
                    string.Equals(EffectIdentity(effect), EffectIdentity(selectedEffect), StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        var modsToImport = affectedMods
            .Where(mod => !alreadyImported.Contains(mod.Directory))
            .ToArray();
        var canImport = selectedEffect is not null && modsToImport.Length > 0;
        ImGui.BeginDisabled(!canImport);
        var importAll = ImGui.Button(Localization.Text("Import all"));
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            var tooltip = selectedEffect is null
                ? Localization.Text("Choose a group target first.")
                : canImport
                    ? Localization.Format("Import {0} mod(s) affecting {1}. Existing group members will be skipped.", modsToImport.Length, FormatEffectLabel(selectedEffect))
                    : Localization.Text("All installed mods affecting this target are already in the group.");
            ImGui.SetTooltip(tooltip);
        }

        if (importAll && selectedEffect is not null)
        {
            foreach (var mod in modsToImport)
            {
                group.Members.Add(new SwitchMember
                {
                    ModDirectory = mod.Directory,
                    ModName = mod.Name,
                    Command = string.Empty,
                });
            }

            var skippedCount = affectedMods.Length - modsToImport.Length;
            this.SaveConfiguration();
            this.RebuildCommandHandlers();
            this.SetAction(Localization.Format("Imported {0} mod(s) affecting {1} into {2}; skipped {3} already in the group.", modsToImport.Length, FormatEffectLabel(selectedEffect), group.Name, skippedCount));
        }

        if (allEffects.Length == 0)
            ImGui.TextDisabled(Localization.Text("No specific group targets were reported. Broad VFX, sound, and animation effects are hidden."));
    }

    private void DrawInstalledModPicker(SwitchGroup group)
    {
        var alreadyImportedDirectories = group.Members
            .Select(member => member.ModDirectory)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var availableMods = this.installedMods
            .Where(mod => !alreadyImportedDirectories.Contains(mod.Directory))
            .ToArray();
        var selectedMod = this.installedMods.FirstOrDefault(mod =>
            string.Equals(mod.Directory, this.selectedModDirectory, StringComparison.OrdinalIgnoreCase));
        var preview = selectedMod is null
            ? Localization.Text("Search installed mods...")
            : alreadyImportedDirectories.Contains(selectedMod.Directory)
                ? $"{selectedMod.Name} (already in group)"
                : selectedMod.Name;

        ImGui.TextUnformatted(Localization.Text("Add mod"));
        ImGui.SameLine();
        var rowWidth = ImGui.GetContentRegionAvail().X;
        var pickerWidth = Math.Clamp(rowWidth - (group.IndependentCommands ? 235f : 110f), 250f, 560f);
        ImGui.SetNextItemWidth(pickerWidth);
        ImGui.SetNextWindowSizeConstraints(new System.Numerics.Vector2(280f, 0), new System.Numerics.Vector2(720f, 480f));
        if (ImGui.BeginCombo("##mod-picker", preview))
        {
            ImGui.SetNextItemWidth(-1);
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            if (ImGui.InputTextWithHint("##mod-search", Localization.Text("Search mod names..."), ref this.modSearch, 128))
                this.selectedModDirectory = string.Empty;

            var search = this.modSearch.Trim();
            var matchingMods = this.installedMods
                .Where(mod => search.Length == 0
                    || mod.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || mod.Directory.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matchingMods.Length == 0)
                ImGui.TextDisabled(Localization.Text("No installed mods match that search."));

            foreach (var mod in matchingMods)
            {
                var alreadyInGroup = alreadyImportedDirectories.Contains(mod.Directory);
                var groupDescription = alreadyInGroup ? "  " + Localization.Text("(already in group)") : string.Empty;
                var label = $"{mod.Name}{groupDescription}##{mod.Directory}";
                if (ImGui.Selectable(label, string.Equals(this.selectedModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase),
                        ImGuiSelectableFlags.None, new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X, 0)))
                    this.selectedModDirectory = mod.Directory;
            }

            ImGui.EndCombo();
        }

        var selected = availableMods.FirstOrDefault(mod =>
            string.Equals(mod.Directory, this.selectedModDirectory, StringComparison.OrdinalIgnoreCase));
        ImGui.SameLine();
        ImGui.BeginDisabled(selected is null);
        var addMod = ImGui.Button(Localization.Text("Add mod"));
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

        if (group.IndependentCommands)
        {
            ImGui.SameLine();
            if (ImGui.Button(Localization.Text("Add command##add-command-only")))
            {
                group.StandaloneCommands.Add(new StandaloneCommand());
                this.SaveConfiguration();
                this.RebuildCommandHandlers();
            }
        }

        if (this.installedMods.Count == 0)
            ImGui.TextDisabled(Localization.Text("No installed mods were returned by Penumbra."));
        else if (availableMods.Length == 0)
            ImGui.TextDisabled(Localization.Text("All installed mods are already in this group."));
    }

    private void SaveConfiguration()
        => this.pluginInterface.SavePluginConfig(this.configuration);

    private void ScheduleCommandHandlerRefresh()
    {
        this.commandHandlerRefreshPending = true;
        this.nextCommandHandlerRefresh = DateTime.UtcNow.AddMilliseconds(250);
    }

    private static string NormalizeCommand(string command)
    {
        command = command.Trim();
        if (command.Length == 0)
            return string.Empty;

        return command[0] == '/' ? command : $"/{command}";
    }

    private string GetPostSwitchCommand(SwitchGroup group, SwitchMember member)
    {
        if (group.IndependentCommands)
            return member.AfterSwitchCommand;

        if (this.IsEmoteTarget(group))
        {
            if (!group.RunSelectedEmoteAfterSwitch)
                return string.Empty;

            return this.GetNativeEmoteCommandsForGroup(group).FirstOrDefault() ?? string.Empty;
        }

        if (this.IsMountTarget(group))
            return group.RunSelectedMountAfterSwitch ? this.GetMountCommandForGroup(group) : string.Empty;

        return member.AfterSwitchCommand;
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

    private static bool IsValidNativeCommand(string command)
        => command.Length >= 2 && command[0] == '/' && char.IsLetter(command[1])
            && command.Skip(2).All(character => char.IsLetterOrDigit(character) || character is '_' or '-');

    private static bool IsValidGameCommand(string command)
    {
        if (command.Length < 2 || command[0] != '/' || command.Any(character => character is '\r' or '\n'))
            return false;

        var commandEnd = command.IndexOfAny([' ', '\t']);
        var commandName = commandEnd < 0 ? command : command[..commandEnd];
        return IsValidNativeCommand(commandName);
    }

    private static Dictionary<string, List<string>> CloneSettings(Dictionary<string, List<string>> settings)
        => settings.ToDictionary(entry => entry.Key, entry => entry.Value.ToList(), StringComparer.Ordinal);

    private sealed record InstalledMod(string Directory, string Name, List<ChangedEffect> Effects);

    private sealed record ChangedEffect(
        string Key,
        string TypeName,
        string[] NativeEmoteCommands,
        string[] GlamourerSlots,
        ulong? GlamourerItemId,
        string GameId,
        string DisplayName);

    private sealed record SwitchState(
        SwitchMember Member,
        bool DesiredEnabled,
        bool CurrentEnabled,
        int CurrentPriority,
        Dictionary<string, List<string>> CurrentSettings,
        bool CurrentInherited);
}
