# Mod Command Switcher

A standalone Dalamud dev plugin for switching among user-defined Penumbra mod variants.

## How it works

- Create a switch group for mods that should not be active together.
- Add installed Penumbra mods to that group and assign each a slash command.
- A command enables its mod and disables only the other mods in that group. Mods in other groups are untouched.
- Choose one shared game command for a group, or use per-mod commands that run after switching (for example, applying a Glamourer design or summoning a mount).
- The plugin edits the collection currently resolved for your logged-in character, not the collection selected in Penumbra's Mods tab.
- Commands update only the saved enabled state of mods in the collection currently resolved for your character. Option selections and priorities are preserved, and changes remain in Penumbra after the plugin is unloaded.

Groups are manual because Penumbra's public API does not expose its internal conflict graph to external plugins. Add every variant you want a command to switch between to the same group.

## Install for local testing

1. Build `ModCommandSwitcher.csproj` in Release mode.
2. Add this project's `DevPlugin` folder to Dalamud's Dev Plugin Locations.
3. Scan Dev Plugins, then enable **Mod Command Switcher**.
4. Open its window with `/modswitch` and create a group.

The build stages the plugin DLL, manifest, dependency manifest, and required runtime dependencies into `DevPlugin`.

## Install from the custom plugin repository

Add `https://raw.githubusercontent.com/Ruthless2kxx/ModCommandSwitcher/main/repo.json` to Dalamud's custom plugin repositories in `/xlsettings`, then find **Mod Command Switcher** in `/xlplugins` and install it. The repository is community-maintained and is not part of Dalamud's official plugin repository.

The switch behavior is adapted from Penumbra's custom mod command service. This derived project is distributed under the GNU Affero General Public License v3.0; see `LICENSE`. Penumbra.Api is used only through its public IPC subscribers.
