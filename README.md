# Mod Command Switcher

Mod Command Switcher is a Dalamud companion plugin for Penumbra. It lets you organize installed mods into switch groups and activate each group member with your own slash command.

## Languages

The interface automatically uses English, French, or German based on the FFXIV client language. Other client languages use the English interface. Mod names, group names, and commands you enter remain unchanged.

Where Penumbra identifies an affected game item or emote by ID, the target is saved by ID so it can be matched across languages. Other targets retain their original names. Existing targets are migrated when they can be identified unambiguously.

## How it works

Add related mods to a group and give each member a switch command. By default, running one enables that member and disables the other members in the same group. It changes only their enabled states in the collection Penumbra resolves for your character; priorities and option selections are preserved. A character redraw is requested when needed.

Groups are configured manually. Mod Command Switcher does not detect conflicts. By default, it disables every other mod in the selected group even if they do not conflict; **Independent commands** leaves the other group members unchanged. Mods in other groups are unaffected.

## Group targets and commands

Choose a group's affected item from the searchable target list. Effects reported for mods already in the group appear first; other specific installed effects remain available. Broad VFX, sound, and animation entries are hidden. **Import all** adds installed mods affecting the exact target and skips mods already in the group. You can also add a mod manually.

The target assigns the group's command behavior automatically:

- **Emote:** The target picker shows the emote's native slash command. New groups automatically play the selected emote after a switch; you can turn that off. Vanilla fallback is optional and off by default. When enabled, typing the native emote command disables the group's mods before playing the vanilla emote.
- **Mount:** A checkbox controls whether the generated `/mount "Name"` command runs after a switch. It is enabled by default.
- **Other targets:** Each mod can have its own optional in-game command. Leave it blank to only switch the mod. For gear, a command can apply its matching Glamourer design, for example `/glamour apply Outfit | <me>`.

Every mod keeps its own switch command, regardless of target type.

Groups can instead use **Independent commands**. This hides the affected-item picker and makes each command affect only its assigned mod; other group members stay as they are. This mode does not handle conflicts. In this mode, each mod can have an optional in-game command that runs when enabled. Mods affecting customisation or sound/voice can also have a per-mod **Toggle on/off** checkbox.

Independent-command groups can also contain command-only shortcuts. Give a shortcut its own alias, such as `/sing`, and set the command it should run, such as `/glamour apply Outfit | <me>`. These shortcuts run game or plugin commands without changing any mods.

## Glamourer designs

When Glamourer is available, you can link a design to a group member. Running that member's switch command applies the linked design after the mod switch and any necessary redraw. Applying a design directly in Glamourer does not switch Mod Command Switcher group members.

## Features

- Assign custom switch commands, including memorable aliases for emotes.
- Import mods that affect the selected group target or add them manually.
- Automatically play the selected emote, or use its native command for vanilla fallback.
- Optionally run the selected mount's summon command after switching.
- Use optional per-mod follow-up commands for other effect types.
- Use **Independent commands** for groups whose mods should remain enabled separately; optionally toggle customisation and sound/voice mods on and off individually.
- Add command-only shortcuts in Independent-command groups to run longer game or plugin commands without switching mods.
- Link Glamourer designs to mod switch commands.
- Groups start at the top level; folders are optional. Create nested folders and organize them with drag and drop.
- Switch between makeup and other appearance mods using manually configured groups.

## Penumbra integration

Mod Command Switcher uses Penumbra's public IPC API to change mod enabled states in the collection resolved for your logged-in character. It does not modify mod files, priorities, or option selections, and it does not create groups inside Penumbra.

Enabled states are saved in Penumbra. Unloading or uninstalling Mod Command Switcher does not restore previous enabled states or remove mods; you can continue managing them in Penumbra.

## Getting started

1. Open the plugin with `/modswitch`.
2. Create a group and add installed mods.
3. For an exclusive group, choose its affected item and import matching mods or add them manually. For unrelated mods, enable **Independent commands** and add members manually.
4. Assign a switch command to each mod and configure any in-game commands, toggles, or Glamourer links.

## Install for local testing

1. Build `ModCommandSwitcher.csproj` in Release mode.
2. Add this project's `DevPlugin` folder to Dalamud's Dev Plugin Locations.
3. Scan Dev Plugins, then enable **Mod Command Switcher**.
4. Open the plugin with `/modswitch`.

The build stages the plugin DLL, manifest, dependency manifest, and runtime dependencies into `DevPlugin`.

## Install from the custom plugin repository

Add `https://raw.githubusercontent.com/Ruthless2kxx/ModCommandSwitcher/main/repo.json` to Dalamud's custom plugin repositories in `/xlsettings`, then find **Mod Command Switcher** in `/xlplugins` and install it. This community repository is not part of Dalamud's official plugin repository.

The switch behavior is adapted from Penumbra's custom mod command service. This derived project is distributed under the GNU Affero General Public License v3.0; see `LICENSE`. Penumbra.Api is used through its public IPC subscribers.

## Support

If Mod Command Switcher is useful to you, you can [support its development on Ko-fi](https://ko-fi.com/ruthless2kxx).
