using System.Collections.Generic;
using System;
using Dalamud.Configuration;

namespace ModCommandSwitcher;

public sealed class PluginConfiguration : IPluginConfiguration
{
    public int Version { get; set; } = 12;

    public List<string> Folders { get; set; } = [];

    public Dictionary<string, string> FolderParents { get; set; } = new();

    public List<SwitchGroup> Groups { get; set; } = [];
}

public sealed class SwitchGroup
{
    public string Name { get; set; } = string.Empty;

    public string FolderName { get; set; } = string.Empty;

    public string GameCommand { get; set; } = string.Empty;

    public bool UsePerModCommands { get; set; }

    public bool EnableVanillaFallbackCommand { get; set; }

    // Read once when migrating configurations from the former Emote/Gear/Mount selector.
    public string? CommandType { get; set; }

    public Guid? LastSelectedCollectionId { get; set; }

    public string LastSelectedModDirectory { get; set; } = string.Empty;

    public List<SwitchMember> Members { get; set; } = [];
}

public sealed class SwitchMember
{
    public string ModDirectory { get; set; } = string.Empty;

    public string ModName { get; set; } = string.Empty;

    public string Command { get; set; } = string.Empty;

    public string AfterSwitchCommand { get; set; } = string.Empty;

    // Kept so version 3 configurations can migrate this value to the containing group.
    public string GameCommand { get; set; } = string.Empty;
}
