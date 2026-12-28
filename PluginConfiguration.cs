using System.Collections.Generic;
using System;
using Dalamud.Configuration;

namespace ModCommandSwitcher;

public sealed class PluginConfiguration : IPluginConfiguration
{
    public int Version { get; set; } = 20;

    // Hidden opt-in for the legacy behavior that switches Penumbra mods when a Glamourer design is applied.
    public bool EnableGlamourerToModSwitching { get; set; }

    public List<string> Folders { get; set; } = [];

    public Dictionary<string, string> FolderParents { get; set; } = new();

    public List<SwitchGroup> Groups { get; set; } = [];
}

public sealed class SwitchGroup
{
    public string Name { get; set; } = string.Empty;

    public string FolderName { get; set; } = string.Empty;

    public string GameCommand { get; set; } = string.Empty;

    public string Mode { get; set; } = "Emote";

    public string SelectedEffectKey { get; set; } = string.Empty;

    // Stable game ID when Penumbra identifies the affected item or emote.
    public string SelectedEffectId { get; set; } = string.Empty;

    public bool IndependentCommands { get; set; }

    public bool RunSelectedEmoteAfterSwitch { get; set; }

    public bool RunSelectedMountAfterSwitch { get; set; } = true;

    // Temporary group behavior selector retained only to migrate v14 dev configurations.
    public string SwitchBehavior { get; set; } = string.Empty;

    // Retained for configuration migration and synchronized with Mode.
    public bool UsePerModCommands { get; set; }

    public bool EnableVanillaFallbackCommand { get; set; }

    // Read once when migrating configurations from the former Emote/Gear/Mount selector.
    public string? CommandType { get; set; }

    public Guid? LastSelectedCollectionId { get; set; }

    public string LastSelectedModDirectory { get; set; } = string.Empty;

    public List<SwitchMember> Members { get; set; } = [];

    public List<StandaloneCommand> StandaloneCommands { get; set; } = [];
}

public sealed class StandaloneCommand
{
    public string Command { get; set; } = string.Empty;

    public string GameCommand { get; set; } = string.Empty;
}

public sealed class SwitchMember
{
    public string ModDirectory { get; set; } = string.Empty;

    public string ModName { get; set; } = string.Empty;

    public string Command { get; set; } = string.Empty;

    public string AfterSwitchCommand { get; set; } = string.Empty;

    public bool ToggleEnabledOnCommand { get; set; }

    public Guid? GlamourerDesignId { get; set; }

    // Kept so version 3 configurations can migrate this value to the containing group.
    public string GameCommand { get; set; } = string.Empty;
}
