# SVTracker

A command-based SMAPI mod for tracking items you want to find. It saves each save file's wishlist and notes, then shows in-game HUD reminders when tracked items, quest items, or timely birthday gifts enter your inventory.

## Requirements

- Stardew Valley 1.6
- SMAPI 4.0 or later

## Install

1. Install and launch Stardew Valley through SMAPI once.
2. Copy the `SVTracker` mod folder into the game's `Mods` folder. It should contain `manifest.json` and `SVTracker.dll` directly inside it.
3. Start the game with SMAPI and load a save.

## Commands

Enter these in the in-game chat while a save is loaded:

| Command | What it does |
| --- | --- |
| `/track [item], [note] [modifiers]` | Track an item, optionally by exact quality (`-n`, `-s`, `-g`, `-i`) and amount (`-a=1` to `-a=1000`). |
| `/check [item name]` | Show how many of that item you have in your inventory. |
| `/check [NPC name]` | List that villager's loved items and how many you have in your inventory and scanned chests. |
| `/check quests` or `/check q` | List active item-delivery quest items and how many you own in your inventory and scanned chests. |
| `/untrack [item]` | Stop tracking the item and delete its note. |
| `/tracking` | List currently tracked items and their notes. |
| `/track reset` | Clear all saved tracked items and notes for the current save. |
| `/track help` | Show the command help in chat. |

Use the item's displayed name or qualified item ID. If a name matches multiple items, the mod reports the matching IDs. Quality modifiers match that exact quality. Without `-a`, the goal defaults to one additional matching item; it completes on the next matching pickup, even if you already own some. With `-a`, the amount is the target total currently in your inventory. The amount must be from 1 to 1000. Put optional modifiers at the end of the command, after any note, for example `/track Parsnip, Pantry goal -g -a=5`. Notes are limited to 64 characters; longer notes are silently truncated.

## Reminders

- When a tracked item is acquired, the HUD shows the current inventory total for the tracked quality. Amount goals stay active until that total reaches the target; the completion notice plays a sound and briefly shakes the text. The note remains saved.
- A newly acquired item needed for an active item-delivery quest shows a HUD reminder with the quest information.
- Repeated notifications for the same item are muted for ten seconds; the next notice shows the current inventory total. Goal completion is announced immediately.
- Each in-game morning, the mod checks birthdays in the next five days for villagers whose friendship isn't at its heart cap. If you acquire an item one of them loves, it shows a four-second gift reminder. Giving a villager a gift only suppresses further reminders for that villager when their birthday is today; it doesn't suppress reminders for upcoming birthdays. The nearest birthday appears first, with other villagers included when space allows. Birthday watches refresh daily and aren't saved as wishlist entries.
- On a villager's birthday morning, the mod checks the player's inventory and chests in loaded locations and farm buildings. If it finds one or more gifts that villager loves, it shows a ten-second reminder saying the birthday is today and listing them.
- Notices appear in the upper-left HUD area. Item, villager, and quest names are highlighted in amber; other reminder text is green. Errors use amber text.

Wishlist entries and notes are stored separately for each save file. Birthday reminders are temporary and rebuilt each morning.


The “Now tracking” confirmation stays visible for five seconds and fades during its final second.

## Testing notes

Acquisition detection uses the player's inventory change event with a periodic inventory check as a fallback. It can only notify for an item when it enters the player's inventory, so sources that bypass inventory may not trigger a reminder. Multiplayer behavior has not been verified.

## Build from source

The project targets .NET 6 and references the Stardew Valley and SMAPI assemblies from a local game installation. From the project directory, run:

```powershell
dotnet build -p:InstallMod=false
```

This writes the compiled mod to `bin/Debug/net6.0`. To copy the build into the default Steam installation's `Mods` folder, run `dotnet build` without `-p:InstallMod=false`. Set `-p:GamePath="path to Stardew Valley"` if the game is installed elsewhere.

## License

SVTracker is distributed under the MIT License. See [LICENSE](LICENSE).

