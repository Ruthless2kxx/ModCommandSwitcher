# Mod Command Switcher

Mod Command Switcher is a Dalamud companion plugin for Penumbra. It lets you assign slash commands to groups of installed mods, then optionally run a game or plugin command after switching.

## How It Works

Suppose two animation mods both replace `/hum`. Add both to a group, assign `/mod1` and `/mod2` as their switch commands, and set `/hum` as the group's shared follow-up command.

When you type `/mod1`, Mod Command Switcher:

1. Enables the selected mod and disables every other mod in that group.
2. Changes only those mods' enabled states in the collection Penumbra resolves for your current character. Priorities and option selections are left alone.
3. Requests a character redraw if the change requires one.
4. Runs the configured group-wide or per-mod follow-up command, if one is set.

You can also give each mod its own follow-up command. For example, a per-mod command can ask Glamourer to apply a design or run a mount command. These actions must be configured by the user; the plugin does not infer what a mod changes or which command it needs.

Groups are created and maintained manually. Mod Command Switcher does not detect Penumbra conflicts. It disables every other mod you add to the same group, whether or not those mods actually conflict. Mods in other groups are unaffected.

## Vanilla Emote Option

In group-wide command mode, you can enable **Use vanilla emote upon typing this command**. When enabled, typing the group's configured command directly disables every mod in that group, redraws if needed, and then runs the command as a game command. When the option is off, vanilla commands use the mods that are currently enabled.

## Features

- **Custom switch commands:** Give each group member its own slash command, such as `/mod1` and `/mod2`.
- **Custom emote aliases, even if there are no conflicting mods:** Put an emote mod in its own group, assign a memorable switch command such as `/spank`, and configure the original emote such as `/highfive` as its follow-up. The alias switches on the mod and then runs the emote, making a long or unrelated command easier to use or better suited to the mod.
- **Group-wide or per-mod follow-up commands:** Run one command after every switch in a group, or configure a different command for each mod.
- **Exclusive group switching:** Switching to one mod disables the other mods in that group; priorities and options are preserved.
- **Glamourer and mount commands:** Configure a per-mod follow-up command to apply a Glamourer design or run a mount command.
- **Makeup and other appearance mods:** Switch between installed appearance mods using your own commands.
- **Optional vanilla emote behavior:** Use the group-wide command option to disable that group's mods before running its configured game command.

## Penumbra Integration

Mod Command Switcher uses Penumbra's public IPC API to change mod enabled states in the collection resolved for your logged-in character. It does not modify mod files, priorities, or option selections, and it does not create groups inside Penumbra.

Enabled states are saved in Penumbra. Unloading or uninstalling Mod Command Switcher does not restore earlier enabled states or remove your mods; you can continue managing them in Penumbra.

## Getting Started

Open the plugin window with `/modswitch`, create a group, add installed mods, and assign switch commands. Then optionally configure a shared group command or per-mod follow-up commands.

## Install for Local Testing

1. Build `ModCommandSwitcher.csproj` in Release mode.
2. Add this project's `DevPlugin` folder to Dalamud's Dev Plugin Locations.
3. Scan Dev Plugins, then enable **Mod Command Switcher**.
4. Open the plugin with `/modswitch`.

The build stages the plugin DLL, manifest, dependency manifest, and required runtime dependencies into `DevPlugin`.

## Install from the Custom Plugin Repository

Add `https://raw.githubusercontent.com/Ruthless2kxx/ModCommandSwitcher/main/repo.json` to Dalamud's custom plugin repositories in `/xlsettings`, then find **Mod Command Switcher** in `/xlplugins` and install it. This community repository is not part of Dalamud's official plugin repository.

The switch behavior is adapted from Penumbra's custom mod command service. This derived project is distributed under the GNU Affero General Public License v3.0; see `LICENSE`. Penumbra.Api is used only through its public IPC subscribers.
