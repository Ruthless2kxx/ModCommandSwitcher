# Mod Command Switcher

Mod Command Switcher is a Dalamud companion plugin for Penumbra. It lets you organize installed mods into switch groups and activate each group member with your own slash command.

## How it works

Add related mods to a group and give each member a switch command. When you run one, the plugin enables that member and disables the other members in the same group. It changes only their enabled states in the collection Penumbra resolves for your character; priorities and option selections are preserved. A character redraw is requested when needed.

Groups are configured manually. Mod Command Switcher does not detect conflicts, and it disables every other mod in the selected group even if those mods do not actually conflict. Mods in other groups are unaffected.

## Command modes

Each group uses one of two modes:

- **Shared command** runs the same optional follow-up command after every switch in the group. For example, animation replacements for `/hum` can each have their own switch command and share `/hum` as the follow-up. Leave the field blank to only switch mods.
- **Per-mod commands (Advanced)** lets each mod have its own optional follow-up command. Leave a mod's field blank to only switch it. Examples include `/mount "mount name"` or `/glamour apply Outfit | <me>`.

In Shared command mode, you can enable **Use vanilla emote upon typing this command**. When enabled, typing the shared command disables all mods in that group, redraws if needed, and runs the command as a vanilla emote. When disabled, vanilla commands use whichever grouped mods are currently enabled.

## Glamourer designs

When Glamourer is available, you can link a design to a group member. Running that member's switch command applies the linked design after the mod switch and any necessary redraw. Applying a design directly in Glamourer does not switch Mod Command Switcher group members.

## Features

- Assign custom switch commands, including memorable aliases for emotes, even when a mod has no conflicts.
- Choose a shared follow-up command or optional per-mod follow-up commands.
- Link Glamourer designs to mod switch commands.
- Organize groups in nested folders. Rename, search, and drag groups and folders in the navigation tree.
- Find installed mods by mod name or affected item, then import all mods affecting a selected item. Already-added mods are skipped.
- Switch between makeup and other appearance mods using manually configured groups.

## Penumbra integration

Mod Command Switcher uses Penumbra's public IPC API to change mod enabled states in the collection resolved for your logged-in character. It does not modify mod files, priorities, or option selections, and it does not create groups inside Penumbra.

Enabled states are saved in Penumbra. Unloading or uninstalling Mod Command Switcher does not restore previous enabled states or remove mods; you can continue managing them in Penumbra.

## Getting started

1. Open the plugin with `/modswitch`.
2. Create a group and add installed mods.
3. Assign a switch command to each mod.
4. Choose Shared command or Per-mod commands (Advanced), then configure any follow-up commands or Glamourer links you need.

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
