using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Quests;
using StardewValley.GameData.Characters;
using StardewValley.Locations;
using StardewValley.Objects;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.Linq;

namespace StardewValleyItemTracker;

/// <summary>Tracks items through SMAPI console commands and notifies when one is acquired.</summary>
internal sealed class ModEntry : Mod
{
    private const string SaveDataKey = "tracking-v1";
    private TrackerSaveData data = new();
    private List<CatalogItem> catalog = new();
    private readonly Dictionary<string, int> inventoryBaselines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, int>> qualityInventoryBaselines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> lastNotificationByItem = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<BirthdayMatch>> birthdayWatch = new(StringComparer.Ordinal);
    private readonly Queue<HudNotice> pendingHudNotices = new();
    private HudNotice? currentHudNotice;
    private float currentHudNoticeTimeLeft;
    private float goalCelebrationTimeLeftMs;

    public override void Entry(IModHelper helper)
    {
        helper.Events.GameLoop.SaveLoaded += this.OnSaveLoaded;
        helper.Events.GameLoop.DayStarted += this.OnDayStarted;
        helper.Events.GameLoop.Saving += this.OnSaving;
        helper.Events.Player.InventoryChanged += this.OnInventoryChanged;
        helper.Events.GameLoop.UpdateTicked += this.OnUpdateTicked;
        helper.Events.Display.RenderedHud += this.OnRenderedHud;
        helper.Events.GameLoop.ReturnedToTitle += (_, _) =>
        {
            this.data = new();
            this.catalog.Clear();
            this.inventoryBaselines.Clear();
            this.qualityInventoryBaselines.Clear();
            this.lastNotificationByItem.Clear();
            this.birthdayWatch.Clear();
            this.pendingHudNotices.Clear();
            this.currentHudNotice = null;
            this.currentHudNoticeTimeLeft = 0;
            this.goalCelebrationTimeLeftMs = 0;
        };

        this.RegisterChatCommand("track", "Track an item: /track <item name>[, note]", this.TrackCommand);
        this.RegisterChatCommand("untrack", "Stop tracking an item or villager: /untrack <item name|NPC name>", this.UntrackCommand);
        this.RegisterChatCommand("tracking", "List items currently on your wishlist: /tracking", this.ListTrackedCommand);
        this.RegisterChatCommand("check", "Check an item's inventory count, a villager's loved items, or active quest items: /check <item|NPC name|quests>", this.CheckCommand);
    }

    private void RegisterChatCommand(string name, string help, StardewValley.Delegates.ChatCommandHandlerDelegate handler)
    {
        try
        {
            if (!ChatCommands.Exists(name))
            {
                ChatCommands.Register(name, handler, _ => help, Array.Empty<string>(), false, false, false);
                return;
            }

            var namespacedName = $"{this.ModManifest.UniqueID}_{name}";
            if (!ChatCommands.Exists(namespacedName))
            {
                ChatCommands.Register(namespacedName, handler, _ => $"{help} (use /{namespacedName})", Array.Empty<string>(), false, false, false);
                this.Monitor.Log($"/{name} is already registered; use /{namespacedName} for this mod's command.", LogLevel.Warn);
            }
        }
        catch (Exception ex)
        {
            this.Monitor.Log($"Couldn't register chat command /{name}: {ex.Message}", LogLevel.Warn);
        }
    }

    private void OnSaveLoaded(object? sender, SaveLoadedEventArgs e)
    {
        this.lastNotificationByItem.Clear();
        this.pendingHudNotices.Clear();
        this.currentHudNotice = null;
        this.currentHudNoticeTimeLeft = 0;
        this.data = this.Helper.Data.ReadSaveData<TrackerSaveData>(SaveDataKey) ?? new();
        this.BuildCatalog();
        this.RefreshBirthdayWatch();
        this.ResetInventoryBaselines();
        this.Monitor.Log($"Loaded {this.catalog.Count} item definitions. Use /track, /untrack, or /tracking in the in-game chat.", LogLevel.Info);
    }

    private void OnSaving(object? sender, SavingEventArgs e) => this.Persist();

    private void OnDayStarted(object? sender, DayStartedEventArgs e)
    {
        if (!Context.IsWorldReady) return;
        this.RefreshBirthdayWatch();
        this.ResetInventoryBaselines();
        this.NotifyBirthdayGiftsToday();
    }

    private void RefreshBirthdayWatch()
    {
        this.birthdayWatch.Clear();
        var seasons = new[] { "spring", "summer", "fall", "winter" };
        var season = Array.IndexOf(seasons, Game1.currentSeason);
        if (season < 0) return;
        var today = season * 28 + Game1.dayOfMonth;
        var characterData = this.Helper.GameContent.Load<Dictionary<string, CharacterData>>("Data/Characters");
        var birthdays = new List<(NPC Npc, int Days)>();
        foreach (var npc in Utility.getAllVillagers())
        {
            if (!characterData.TryGetValue(npc.Name, out var info) || info is null) continue;
            var birthSeason = info.BirthSeason?.ToString();
            if (string.IsNullOrWhiteSpace(birthSeason) || info.BirthDay < 1) continue;
            var birthdaySeason = Array.IndexOf(seasons, birthSeason.ToLowerInvariant());
            if (birthdaySeason < 0) continue;
            var delta = (birthdaySeason * 28 + info.BirthDay - today + 112) % 112;
            if (delta <= 5 && this.HasRoomForFriendshipGrowth(npc, info)) birthdays.Add((npc, delta));
        }

        foreach (var entry in this.catalog)
        {
            Item item;
            try { item = ItemRegistry.Create(entry.Id); }
            catch { continue; }
            if (!item.canBeGivenAsGift()) continue;
            var matches = birthdays
                .Where(birthday => birthday.Npc.getGiftTasteForThisItem(item) == NPC.gift_taste_love)
                .OrderBy(birthday => birthday.Days)
                .ThenBy(birthday => birthday.Npc.displayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(birthday => new BirthdayMatch(birthday.Npc.Name, birthday.Npc.displayName, birthday.Days))
                .ToList();
            if (matches.Count > 0) this.birthdayWatch[entry.Id] = matches;
        }
        this.Monitor.Log($"Birthday reminders prepared for {birthdays.Count} upcoming birthdays and {this.birthdayWatch.Count} loved gifts.", LogLevel.Trace);
    }

    private bool HasRoomForFriendshipGrowth(NPC npc, CharacterData info)
    {
        var maxHearts = info.CanBeRomanced ? 8 : 10;
        if (Game1.player.friendshipData.TryGetValue(npc.Name, out var friendship))
        {
            if (friendship.Status != FriendshipStatus.Friendly) maxHearts = 10;
            if (friendship.Status == FriendshipStatus.Married) maxHearts = 14;
        }
        return Game1.player.getFriendshipHeartLevelForNPC(npc.Name) < maxHearts;
    }

    private void NotifyBirthdayGiftsToday()
    {
        var today = this.birthdayWatch
            .Where(pair => pair.Value.Any(match => match.Days == 0))
            .ToList();
        if (today.Count == 0) return;

        var candidates = today.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var available = this.FindAvailableItemCounts(candidates);
        var itemNames = this.catalog.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal);
        var reminders = today
            .SelectMany(pair => pair.Value.Where(match => match.Days == 0).Select(match => (ItemId: pair.Key, match.Name)))
            .GroupBy(match => match.Name, StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase);

        foreach (var birthday in reminders)
        {
            var gifts = birthday
                .Where(match => available.GetValueOrDefault(match.ItemId) > 0 && itemNames.ContainsKey(match.ItemId))
                .Select(match => itemNames[match.ItemId])
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (gifts.Count == 0) continue;

            var giftList = gifts.Count switch
            {
                1 => gifts[0],
                2 => $"{gifts[0]} and {gifts[1]}",
                _ => $"{string.Join(", ", gifts.Take(gifts.Count - 1))} and {gifts[^1]}"
            };
            var pronoun = gifts.Count == 1 ? "that" : "those";
            this.QueueHudNotice(new HudNotice(
                $"{birthday.Key}'s birthday is today. You have {giftList}. {birthday.Key} loves {pronoun}.",
                10000f,
                HighlightTerms: gifts.Append(birthday.Key).ToArray()));
        }
    }

    private Dictionary<string, int> FindAvailableItemCounts(HashSet<string> candidates)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in Game1.player.Items)
            if (item is not null && candidates.Contains(item.QualifiedItemId))
                counts[item.QualifiedItemId] = counts.GetValueOrDefault(item.QualifiedItemId) + item.Stack;

        var visited = new HashSet<GameLocation>();
        var pending = new Queue<GameLocation>(Game1.locations);
        while (pending.Count > 0)
        {
            var location = pending.Dequeue();
            if (location is null || !visited.Add(location)) continue;

            foreach (var obj in location.objects.Values)
            {
                if (obj is Chest chest)
                {
                    foreach (var item in chest.Items)
                        if (item is not null && candidates.Contains(item.QualifiedItemId))
                            counts[item.QualifiedItemId] = counts.GetValueOrDefault(item.QualifiedItemId) + item.Stack;
                }
            }

            if (location is Farm farm)
            {
                foreach (var building in farm.buildings)
                {
                    var indoors = building.GetIndoors();
                    if (indoors is not null && !visited.Contains(indoors)) pending.Enqueue(indoors);
                }
            }
        }
        return counts;
    }

    private void Persist() => this.Helper.Data.WriteSaveData(SaveDataKey, this.data);

    private void BuildCatalog()
    {
        var found = new Dictionary<string, CatalogItem>(StringComparer.Ordinal);
        foreach (var type in ItemRegistry.ItemTypes)
        {
            foreach (var localId in type.GetAllIds())
            {
                var qualifiedId = $"{type.Identifier}{localId}";
                if (found.ContainsKey(qualifiedId)) continue;
                try
                {
                    var parsed = ItemRegistry.GetData(qualifiedId);
                    if (parsed is null) continue;
                    found.Add(qualifiedId, new CatalogItem(qualifiedId, parsed.DisplayName));
                }
                catch (Exception ex)
                {
                    this.Monitor.Log($"Skipped item {qualifiedId}: {ex.Message}", LogLevel.Trace);
                }
            }
        }

        this.catalog = found.Values.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void TrackCommand(string[] command, ChatBox chat)
    {
        if (!this.RequireLoadedSave(chat)) return;
        var input = string.Join(" ", command.Skip(1)).Trim();
        if (input.Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            this.ShowCommandHelp(chat);
            return;
        }
        if (input.Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            var clearedCount = this.data.Entries.Count;
            this.data.Entries.Clear();
            this.ResetInventoryBaselines();
            this.Persist();
            this.Reply(chat, $"Cleared {clearedCount} saved tracked item(s) and notes.");
            this.QueueHudNotice(new HudNotice("All saved item tracking was cleared.", 4000f));
            return;
        }
        if (this.IsVillagerName(input)) return;
        if (!TryParseTrackModifiers(ref input, out var quality, out var targetCount, out var hasExplicitAmount, out var modifierError))
        {
            this.ShowError("Invalid tracking modifier.", modifierError);
            return;
        }
        if (!TrySplitItemAndNote(input, out var itemName, out var note, out var hasNote))
        {
            this.ShowError("Usage: /track [item], [note] [-n|-s|-g|-i] [-a=amount]. Type /track help for commands.");
            return;
        }
        if (!this.TryFindItem(itemName, out var item, chat)) return;
        if (!this.data.Entries.TryGetValue(item.Id, out var entry)) this.data.Entries[item.Id] = entry = new TrackedEntry();
        var currentCount = this.CountInventoryItem(item.Id, quality);
        if (!hasExplicitAmount) targetCount = currentCount + 1;
        entry.Active = currentCount < targetCount;
        entry.Quality = quality;
        entry.TargetCount = targetCount;
        if (hasNote) entry.Note = note.Length > 64 ? note[..64] : note;
        this.inventoryBaselines[item.Id] = this.CountInventoryItem(item.Id);
        this.qualityInventoryBaselines[item.Id] = this.CountQualityCounts(item.Id);
        this.Persist();
        this.QueueHudNotice(new HudNotice(
            currentCount >= targetCount
                ? $"You already have {currentCount} {FormatTrackedItemName(item.Name, quality)}; goal of {targetCount} reached."
                : string.IsNullOrWhiteSpace(entry.Note) ? $"Now tracking {FormatTrackedItemName(item.Name, quality)} ({currentCount}/{targetCount})." : $"Now tracking {FormatTrackedItemName(item.Name, quality)} ({currentCount}/{targetCount}) for {entry.Note}.",
            5000f,
            FadeDurationMs: 1000f,
            HighlightTerms: new[] { item.Name }));
    }

    private void ShowCommandHelp(ChatBox chat)
    {
        this.Reply(chat, $"{this.ModManifest.Name} {this.ModManifest.Version} commands");
        this.Reply(chat, "/track [item], [note] [modifiers] - track an item by optional exact quality and amount.");
        this.Reply(chat, "Modifiers: -n normal, -s silver, -g gold, -i iridium, -a=1 to 1000.");
        this.Reply(chat, "Examples: /track Acorn, Needed for a tree; /track Parsnip -g -a=5");
        this.Reply(chat, "/untrack [item] - stop tracking item.");
        this.Reply(chat, "Use /track [item], [note] again to add or replace its note.");
        this.Reply(chat, "/tracking - show the list of tracked items and notes.");
        this.Reply(chat, "/track reset - clear all saved tracked items and notes.");
        this.Reply(chat, "/check [item name] - show how many you have in your inventory.");
        this.Reply(chat, "/check [NPC name] - list their loved items and your available count.");
        this.Reply(chat, "/check quests (or /check q) - list active delivery quest items you have.");
    }

    private void CheckCommand(string[] command, ChatBox chat)
    {
        if (!this.RequireLoadedSave(chat)) return;
        var input = string.Join(" ", command.Skip(1)).Trim();
        if (input.Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            this.ShowCommandHelp(chat);
            return;
        }
        if (input.Equals("quests", StringComparison.OrdinalIgnoreCase) || input.Equals("q", StringComparison.OrdinalIgnoreCase))
        {
            this.ListAvailableQuestItems(chat);
            return;
        }
        if (this.TryFindVillager(input, out var villager, chat))
        {
            this.ListVillagerLovedItems(villager, chat);
            return;
        }
        if (string.IsNullOrWhiteSpace(input))
        {
            this.Reply(chat, "Usage: /check [item name], /check [NPC name], or /check quests.");
            return;
        }
        if (this.TryFindItem(input, out var item, chat))
            this.Reply(chat, $"You have {this.CountInventoryItem(item.Id)} {item.Name} in your inventory.");
    }

    private void UntrackCommand(string[] command, ChatBox chat)
    {
        if (!this.RequireLoadedSave(chat)) return;
        var itemName = string.Join(" ", command.Skip(1)).Trim();
        if (!this.TryFindItem(itemName, out var item, chat)) return;
        if (!this.data.Entries.TryGetValue(item.Id, out var entry) || !entry.Active)
        {
            this.ShowError($"{item.Name} is not currently tracked.");
            return;
        }
        entry.Active = false;
        entry.Note = "";
        this.inventoryBaselines.Remove(item.Id);
        this.qualityInventoryBaselines.Remove(item.Id);
        this.Persist();
        this.QueueHudNotice(new HudNotice($"Stopped tracking {item.Name}; its note was deleted.", 3000f, HighlightTerms: new[] { item.Name }));
    }

    private void ListTrackedCommand(string[] command, ChatBox chat)
    {
        if (!this.RequireLoadedSave(chat)) return;
        var tracked = this.catalog.Where(item => this.data.Entries.TryGetValue(item.Id, out var entry) && entry.Active).ToList();
        this.Reply(chat, tracked.Count == 0 ? "Your wishlist is empty." : $"Currently tracking {tracked.Count} item(s):");
        foreach (var item in tracked)
        {
            var entry = this.data.Entries[item.Id];
            var count = this.CountInventoryItem(item.Id, entry.Quality);
            var trackedName = FormatTrackedItemName(item.Name, entry.Quality);
            var note = entry.Note;
            this.Reply(chat, $"- {trackedName} ({count}/{entry.TargetCount})" + (string.IsNullOrWhiteSpace(note) ? "" : $" — {note}"));
        }
    }

    private void ListAvailableQuestItems(ChatBox chat)
    {
        var requirements = this.GetActiveDeliveryQuestRequirements();
        if (requirements.Count == 0)
        {
            this.Reply(chat, "You have no active item-delivery quests.");
            return;
        }

        var candidates = requirements.Select(quest => quest.ItemId).ToHashSet(StringComparer.Ordinal);
        var available = this.FindAvailableItemCounts(candidates);
        this.Reply(chat, $"Active quest items ({requirements.Count} quest(s); counts include inventory and chests):");
        foreach (var quest in requirements)
        {
            var itemName = this.catalog.FirstOrDefault(item => item.Id == quest.ItemId)?.Name ?? quest.ItemId;
            var count = available.GetValueOrDefault(quest.ItemId);
            this.Reply(chat, $"- {itemName} — {quest.QuestName} — {count} owned / {quest.RequiredCount} needed");
        }
    }

    private bool TryFindVillager(string name, out NPC villager, ChatBox chat)
    {
        var matches = Utility.getAllVillagers()
            .Where(npc => npc.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                || npc.displayName.Equals(name, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
        if (matches.Count == 1)
        {
            villager = matches[0];
            return true;
        }
        if (matches.Count > 1)
        {
            this.Reply(chat, $"'{name}' matches multiple villagers. Use the NPC's internal name:");
            foreach (var match in matches) this.Reply(chat, $"- {match.displayName}: {match.Name}");
        }
        villager = null!;
        return false;
    }

    private bool IsVillagerName(string name)
    {
        return Utility.getAllVillagers().Any(npc => npc.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            || npc.displayName.Equals(name, StringComparison.CurrentCultureIgnoreCase));
    }

    private List<CatalogItem> GetVillagerLovedItems(NPC villager)
    {
        var lovedItems = new List<CatalogItem>();
        foreach (var item in this.catalog)
        {
            try
            {
                var gift = ItemRegistry.Create(item.Id);
                if (gift.canBeGivenAsGift()
                    && villager.getGiftTasteForThisItem(gift) == NPC.gift_taste_love)
                    lovedItems.Add(item);
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Couldn't check {item.Id} as a gift for {villager.Name}: {ex.Message}", LogLevel.Trace);
            }
        }

        return lovedItems;
    }

    private void ListVillagerLovedItems(NPC villager, ChatBox chat)
    {
        var lovedItems = this.GetVillagerLovedItems(villager);
        if (lovedItems.Count == 0)
        {
            this.Reply(chat, $"No loved items were found for {villager.displayName}.");
            return;
        }

        var available = this.FindAvailableItemCounts(lovedItems.Select(item => item.Id).ToHashSet(StringComparer.Ordinal));
        var availableTotal = lovedItems.Count(item => available.GetValueOrDefault(item.Id) > 0);
        this.Reply(chat, $"Items {villager.displayName} loves ({availableTotal} available of {lovedItems.Count}):");
        foreach (var item in lovedItems)
            this.Reply(chat, $"- {item.Name} — {available.GetValueOrDefault(item.Id)} available");
    }

    private bool RequireLoadedSave(ChatBox chat)
    {
        if (Context.IsWorldReady) return true;
        this.Reply(chat, "Load a save before using item tracking commands.");
        return false;
    }

    private bool TryFindItem(string name, out CatalogItem item, ChatBox chat)
    {
        var matches = this.catalog.Where(candidate => candidate.Id.Equals(name, StringComparison.OrdinalIgnoreCase) || candidate.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)).ToList();
        if (matches.Count == 1)
        {
            item = matches[0];
            return true;
        }
        if (matches.Count > 1)
        {
            this.ShowError($"'{name}' matches multiple items; see chat for qualified IDs.");
            this.Reply(chat, $"'{name}' matches multiple items. Use a qualified item ID:");
            foreach (var match in matches) this.Reply(chat, $"- {match.Name}: {match.Id}");
        }
        else this.ShowError($"Item '{name}' not found.", "Check spelling or use its exact name.");
        item = null!;
        return false;
    }

    private void Reply(ChatBox chat, string message) => chat.addMessage(message, Color.White);

    private void ShowError(string message, string? detail = null) => this.QueueHudNotice(new HudNotice(message, 3000f, IsError: true, Subtitle: detail));

    private void OnUpdateTicked(object? sender, UpdateTickedEventArgs e)
    {
        if (Context.IsWorldReady && e.Ticks % 4 == 0) this.CheckInventoryChanges();
        if (this.currentHudNotice is not null)
            this.currentHudNoticeTimeLeft = Math.Max(0, this.currentHudNoticeTimeLeft - (float)Game1.currentGameTime.ElapsedGameTime.TotalMilliseconds);
        this.goalCelebrationTimeLeftMs = Math.Max(0, this.goalCelebrationTimeLeftMs - (float)Game1.currentGameTime.ElapsedGameTime.TotalMilliseconds);
        if (this.currentHudNotice is not null && this.currentHudNoticeTimeLeft <= 0)
        {
            this.currentHudNotice = null;
            this.currentHudNoticeTimeLeft = 0;
        }
        if (this.currentHudNotice is null && this.pendingHudNotices.Count > 0)
            this.ActivateHudNotice(this.pendingHudNotices.Dequeue());
    }

    private void OnRenderedHud(object? sender, RenderedHudEventArgs e)
    {
        if (this.currentHudNotice is null || this.currentHudNoticeTimeLeft <= 0) return;

        var batch = e.SpriteBatch;
        var font = Game1.smallFont;
        var hasSubtitle = !string.IsNullOrWhiteSpace(this.currentHudNotice.Subtitle);
        var maxWidth = Math.Max(80, Math.Min(Game1.viewport.Width - 60, (Game1.viewport.Width - 48) * 0.5f));
        var titleLines = WrapText(this.currentHudNotice.Title, font, maxWidth);
        var subtitleLines = hasSubtitle ? WrapText(this.currentHudNotice.Subtitle!, font, maxWidth) : new List<string>();
        var lines = titleLines.Concat(subtitleLines).ToList();
        var alpha = Math.Clamp(this.currentHudNoticeTimeLeft / this.currentHudNotice.FadeDurationMs, 0f, 1f);
        var color = (this.currentHudNotice.IsError ? new Color(255, 176, 0) : Color.LimeGreen) * alpha;
        var panelX = 18;
        var panelY = 74;
        var contentWidth = (int)lines.Max(line => font.MeasureString(line).X);
        var panelWidth = Math.Min(Game1.viewport.Width - 36, contentWidth + 24);
        var panelHeight = 16 + (lines.Count * 26);
        var panel = new Rectangle(panelX, panelY, panelWidth, panelHeight);
        batch.Draw(Game1.staminaRect, panel, new Color(18, 47, 28) * (0.88f * alpha));
        batch.Draw(Game1.staminaRect, new Rectangle(panel.X, panel.Y, panel.Width, 2), Color.PaleGreen * alpha);
        batch.Draw(Game1.staminaRect, new Rectangle(panel.X, panel.Bottom - 2, panel.Width, 2), Color.PaleGreen * alpha);
        batch.Draw(Game1.staminaRect, new Rectangle(panel.X, panel.Y, 2, panel.Height), Color.PaleGreen * alpha);
        batch.Draw(Game1.staminaRect, new Rectangle(panel.Right - 2, panel.Y, 2, panel.Height), Color.PaleGreen * alpha);
        for (var i = 0; i < lines.Count; i++)
        {
            var shakeX = this.currentHudNotice.IsGoalComplete && this.goalCelebrationTimeLeftMs > 0
                ? MathF.Sin((float)Game1.currentGameTime.TotalGameTime.TotalMilliseconds / 24f) * 4f
                : 0f;
            var position = new Vector2(panelX + 12 + (i == 0 ? shakeX : 0), panelY + 8 + (i * 26));
            batch.DrawString(font, lines[i], position + new Vector2(2, 2), Color.Black * alpha);
            this.DrawHighlightedString(batch, font, lines[i], position, color, alpha, this.currentHudNotice.HighlightTerms);
        }
    }

    private void DrawHighlightedString(SpriteBatch batch, SpriteFont font, string text, Vector2 position, Color baseColor, float alpha, string[]? highlightTerms)
    {
        if (highlightTerms is null || highlightTerms.Length == 0)
        {
            batch.DrawString(font, text, position, baseColor);
            return;
        }

        var x = position.X;
        var index = 0;
        var amber = new Color(255, 176, 0) * alpha;
        while (index < text.Length)
        {
            var nextIndex = -1;
            string? nextTerm = null;
            foreach (var term in highlightTerms)
            {
                if (string.IsNullOrWhiteSpace(term)) continue;
                var foundAt = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase);
                if (foundAt < 0 || (nextIndex >= 0 && foundAt >= nextIndex)) continue;
                nextIndex = foundAt;
                nextTerm = term;
            }

            if (nextIndex < 0 || nextTerm is null)
            {
                var remaining = text[index..];
                batch.DrawString(font, remaining, new Vector2(x, position.Y), baseColor);
                break;
            }

            if (nextIndex > index)
            {
                var prefix = text[index..nextIndex];
                batch.DrawString(font, prefix, new Vector2(x, position.Y), baseColor);
                x += font.MeasureString(prefix).X;
            }

            var matchedText = text.Substring(nextIndex, nextTerm.Length);
            batch.DrawString(font, matchedText, new Vector2(x, position.Y), amber);
            x += font.MeasureString(matchedText).X;
            index = nextIndex + nextTerm.Length;
        }
    }

    private void QueueHudNotice(HudNotice notice)
    {
        if (this.currentHudNotice is null)
            this.ActivateHudNotice(notice);
        else this.pendingHudNotices.Enqueue(notice);
    }

    private void ActivateHudNotice(HudNotice notice)
    {
        this.currentHudNotice = notice;
        this.currentHudNoticeTimeLeft = notice.DurationMs;
        this.goalCelebrationTimeLeftMs = notice.IsGoalComplete ? 1800f : 0f;
    }

    private static List<string> WrapText(string text, SpriteFont font, float maxWidth)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var currentLine = "";
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = currentLine.Length == 0 ? word : $"{currentLine} {word}";
                if (currentLine.Length > 0 && font.MeasureString(candidate).X > maxWidth)
                {
                    lines.Add(currentLine);
                    currentLine = word;
                }
                else currentLine = candidate;
            }

            if (currentLine.Length > 0) lines.Add(currentLine);
        }

        return lines;
    }

    private static bool TrySplitItemAndNote(string input, out string itemName, out string note, out bool hasNote)
    {
        var comma = input.IndexOf(',');
        hasNote = comma >= 0;
        itemName = (comma < 0 ? input : input[..comma]).Trim();
        note = comma < 0 ? "" : input[(comma + 1)..].Trim();
        return itemName.Length > 0;
    }

    private static bool TryParseTrackModifiers(ref string input, out int? quality, out int targetCount, out bool hasExplicitAmount, out string error)
    {
        quality = null;
        targetCount = 1;
        hasExplicitAmount = false;
        error = "Use -n, -s, -g, or -i for an exact quality, and -a=1 through -a=1000 for an amount.";
        var tokens = input.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var foundQuality = false;
        var foundAmount = false;
        while (tokens.Count > 0)
        {
            var token = tokens[^1].ToLowerInvariant();
            var parsedQuality = token switch { "-n" => 0, "-s" => 1, "-g" => 2, "-i" => 4, _ => (int?)null };
            if (parsedQuality.HasValue)
            {
                if (foundQuality) return false;
                foundQuality = true;
                quality = parsedQuality.Value;
                tokens.RemoveAt(tokens.Count - 1);
                continue;
            }
            if (token.StartsWith("-a=", StringComparison.Ordinal))
            {
                if (foundAmount || !int.TryParse(token[3..], out targetCount) || targetCount < 1 || targetCount > 1000) return false;
                foundAmount = true;
                hasExplicitAmount = true;
                tokens.RemoveAt(tokens.Count - 1);
                continue;
            }
            if (token.StartsWith("-", StringComparison.Ordinal) && token.Length == 2)
                return false;
            break;
        }
        input = string.Join(" ", tokens);
        error = "";
        return true;
    }

    private static string FormatTrackedItemName(string itemName, int? quality) => quality switch
    {
        0 => $"Normal {itemName}",
        1 => $"Silver {itemName}",
        2 => $"Gold {itemName}",
        4 => $"Iridium {itemName}",
        _ => itemName
    };

    private Dictionary<int, int> CountQualityCounts(string qualifiedId)
    {
        return Game1.player.Items
            .Where(item => item is not null && item.QualifiedItemId == qualifiedId)
            .GroupBy(item => item!.Quality)
            .ToDictionary(group => group.Key, group => group.Sum(item => item!.Stack));
    }

    private void OnInventoryChanged(object? sender, InventoryChangedEventArgs e)
    {
        if (!e.IsLocalPlayer || !Context.IsWorldReady) return;
        var updatedTrackingState = false;
        foreach (var group in e.Added.Concat(e.QuantityChanged.Where(change => change.NewSize > change.OldSize).Select(change => change.Item)).GroupBy(item => item.QualifiedItemId, StringComparer.Ordinal))
        {
            var id = group.Key;
            var currentCount = this.CountInventoryItem(id);
            var previousCount = this.inventoryBaselines.GetValueOrDefault(id, currentCount);
            var previousQualityCounts = this.qualityInventoryBaselines.GetValueOrDefault(id) ?? new Dictionary<int, int>();
            var trackedEntry = this.data.Entries.GetValueOrDefault(id);
            var currentQualityCounts = this.CountQualityCounts(id);
            var trackedQualityIncreased = trackedEntry?.Active == true && trackedEntry.Quality.HasValue
                && currentQualityCounts.GetValueOrDefault(trackedEntry.Quality.Value) > previousQualityCounts.GetValueOrDefault(trackedEntry.Quality.Value);
            this.inventoryBaselines[id] = currentCount;
            this.qualityInventoryBaselines[id] = currentQualityCounts;
            if (currentCount <= previousCount && !trackedQualityIncreased) continue;
            var item = trackedEntry?.Quality is int requiredQuality
                ? group.FirstOrDefault(candidate => candidate.Quality == requiredQuality) ?? group.First()
                : group.First();
            updatedTrackingState |= this.HandleAcquiredItem(item);
        }
        if (updatedTrackingState) this.Persist();
    }

    private void ResetInventoryBaselines()
    {
        this.inventoryBaselines.Clear();
        this.qualityInventoryBaselines.Clear();
        foreach (var id in this.GetMonitoredItemIds())
        {
            this.inventoryBaselines[id] = this.CountInventoryItem(id);
            this.qualityInventoryBaselines[id] = this.CountQualityCounts(id);
        }
    }

    private int CountInventoryItem(string qualifiedId, int? quality = null) => Game1.player.Items
        .Where(item => item is not null && item.QualifiedItemId == qualifiedId && (!quality.HasValue || item.Quality == quality.Value))
        .Sum(item => item!.Stack);

    private void CheckInventoryChanges()
    {
        var monitoredIds = this.GetMonitoredItemIds();
        foreach (var oldId in this.inventoryBaselines.Keys.Where(id => !monitoredIds.Contains(id)).ToList())
        {
            this.inventoryBaselines.Remove(oldId);
            this.qualityInventoryBaselines.Remove(oldId);
        }
        foreach (var id in monitoredIds)
        {
            if (!this.inventoryBaselines.ContainsKey(id)) this.inventoryBaselines[id] = this.CountInventoryItem(id);
            if (!this.qualityInventoryBaselines.ContainsKey(id)) this.qualityInventoryBaselines[id] = this.CountQualityCounts(id);
        }
        if (monitoredIds.Count == 0) return;

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var countsByQuality = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
        var representatives = new Dictionary<string, Item>(StringComparer.Ordinal);
        foreach (var item in Game1.player.Items)
        {
            if (item is null || !monitoredIds.Contains(item.QualifiedItemId)) continue;
            counts[item.QualifiedItemId] = counts.GetValueOrDefault(item.QualifiedItemId) + item.Stack;
            if (!countsByQuality.TryGetValue(item.QualifiedItemId, out var qualityCounts))
                countsByQuality[item.QualifiedItemId] = qualityCounts = new Dictionary<int, int>();
            qualityCounts[item.Quality] = qualityCounts.GetValueOrDefault(item.Quality) + item.Stack;
            representatives[item.QualifiedItemId] = item;
        }

        var updatedTrackingState = false;
        foreach (var id in monitoredIds)
        {
            var currentCount = counts.GetValueOrDefault(id);
            var previousCount = this.inventoryBaselines[id];
            var previousQualityCounts = this.qualityInventoryBaselines[id];
            var currentQualityCounts = countsByQuality.GetValueOrDefault(id) ?? new Dictionary<int, int>();
            this.qualityInventoryBaselines[id] = currentQualityCounts;
            if (representatives.TryGetValue(id, out var anyQualityItem))
            {
                var trackedEntry = this.data.Entries.GetValueOrDefault(id);
                var trackedQualityIncreased = trackedEntry?.Active == true && trackedEntry.Quality.HasValue
                    && currentQualityCounts.GetValueOrDefault(trackedEntry.Quality.Value) > previousQualityCounts.GetValueOrDefault(trackedEntry.Quality.Value);
                if (currentCount < previousCount && !trackedQualityIncreased)
                {
                    this.inventoryBaselines[id] = currentCount;
                    continue;
                }
                if (currentCount <= previousCount && !trackedQualityIncreased) continue;
                this.inventoryBaselines[id] = currentCount;
                var item = trackedEntry?.Quality is int requiredQuality
                    && currentQualityCounts.GetValueOrDefault(requiredQuality) > previousQualityCounts.GetValueOrDefault(requiredQuality)
                    ? Game1.player.Items.FirstOrDefault(candidate => candidate is not null && candidate.QualifiedItemId == id && candidate.Quality == requiredQuality) ?? anyQualityItem
                    : anyQualityItem;
                updatedTrackingState |= this.HandleAcquiredItem(item);
            }
        }
        if (updatedTrackingState) this.Persist();
    }

    private HashSet<string> GetMonitoredItemIds()
    {
        var ids = this.data.Entries.Where(pair => pair.Value.Active).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        ids.UnionWith(this.birthdayWatch.Keys);
        foreach (var quest in Game1.player.questLog.OfType<ItemDeliveryQuest>())
        {
            if (quest.completed.Value) continue;
            var id = QualifyQuestItemId(quest.ItemId.Value);
            if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
        }
        return ids;
    }

    private bool HandleAcquiredItem(Item item)
    {
        var id = item.QualifiedItemId;
        var hasActiveTracking = this.data.Entries.TryGetValue(id, out var entry)
            && entry.Active
            && (!entry.Quality.HasValue || entry.Quality.Value == item.Quality);
        var questNames = this.GetMatchingDeliveryQuestNames(id);
        var birthdayMatches = (this.birthdayWatch.GetValueOrDefault(id) ?? new List<BirthdayMatch>())
            .Where(match => match.Days != 0 || !this.HasGiftedNpcToday(match.NpcName))
            .ToList();
        if (!hasActiveTracking && questNames.Count == 0 && birthdayMatches.Count == 0) return false;

        var trackingComplete = false;
        var currentTrackedCount = 0;
        if (hasActiveTracking)
        {
            currentTrackedCount = this.CountInventoryItem(id, entry!.Quality);
            trackingComplete = currentTrackedCount >= entry.TargetCount;
            if (trackingComplete) entry.Active = false;
        }

        var now = Game1.currentGameTime.TotalGameTime;
        if (this.lastNotificationByItem.TryGetValue(id, out var lastNotification)
            && now - lastNotification < TimeSpan.FromSeconds(10)
            && !trackingComplete)
            return false;
        this.lastNotificationByItem[id] = now;

        var note = hasActiveTracking && !string.IsNullOrWhiteSpace(entry!.Note) ? $" — {entry.Note}" : "";
        var questText = questNames.Count > 0 ? $"Needed for quest {string.Join(", ", questNames)}." : "";
        var birthdayTexts = FormatBirthdayReminder(birthdayMatches);
        var title = hasActiveTracking
            ? $"{FormatTrackedItemName(item.DisplayName, entry!.Quality)} found! {currentTrackedCount} of {entry.TargetCount}.{(trackingComplete ? " Goal complete!" : "")}{note}"
            : $"{item.DisplayName} found!{note}";
        if (birthdayTexts.Count > 0) title += $" {birthdayTexts[0]}";
        var secondaryDetails = new[] { questText }
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Concat(birthdayTexts.Skip(1));
        var subtitle = string.Join("\n", secondaryDetails);
        var duration = hasActiveTracking ? 10000f : questNames.Count > 0 ? 6000f : 4000f;
        var highlightTerms = new[] { item.DisplayName }
            .Concat(questNames)
            .Concat(birthdayMatches.Select(match => match.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        this.QueueHudNotice(new HudNotice(
            title,
            duration,
            Subtitle: string.IsNullOrWhiteSpace(subtitle) ? null : subtitle,
            HighlightTerms: highlightTerms,
            IsGoalComplete: trackingComplete));
        if (trackingComplete) Game1.playSound("questcomplete");
        else if (!hasActiveTracking) Game1.playSound("newArtifact");
        return trackingComplete;
    }

    private bool HasGiftedNpcToday(string npcName)
    {
        return Game1.player.friendshipData.TryGetValue(npcName, out var friendship)
            && friendship.GiftsToday > 0;
    }

    private static List<string> FormatBirthdayReminder(List<BirthdayMatch> matches)
    {
        return matches.Select(match =>
        {
            var when = match.Days == 0 ? "today" : match.Days == 1 ? "tomorrow" : $"in {match.Days} days";
            return $"{match.Name} loves it; birthday {when}.";
        }).ToList();
    }

    private List<QuestItemRequirement> GetActiveDeliveryQuestRequirements()
    {
        var requirements = new List<QuestItemRequirement>();
        foreach (var quest in Game1.player.questLog.OfType<ItemDeliveryQuest>())
        {
            if (quest.completed.Value) continue;
            var itemId = QualifyQuestItemId(quest.ItemId.Value);
            if (string.IsNullOrWhiteSpace(itemId)) continue;

            var title = quest.questTitle;
            if (string.IsNullOrWhiteSpace(title)) title = "Help Wanted";
            var targetName = quest.target.Value;
            if (!string.IsNullOrWhiteSpace(targetName))
            {
                var npcName = Game1.getCharacterFromName(targetName, false, false)?.displayName;
                if (!string.IsNullOrWhiteSpace(npcName) && !title.Contains(npcName, StringComparison.CurrentCultureIgnoreCase))
                    title = $"{title} for {npcName}";
            }
            requirements.Add(new QuestItemRequirement(itemId, title, quest.number.Value));
        }
        return requirements;
    }

    private List<string> GetMatchingDeliveryQuestNames(string qualifiedId)
    {
        return this.GetActiveDeliveryQuestRequirements()
            .Where(quest => string.Equals(quest.ItemId, qualifiedId, StringComparison.Ordinal))
            .Select(quest => quest.QuestName)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string QualifyQuestItemId(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return "";
        try { return ItemRegistry.QualifyItemId(itemId); }
        catch { return itemId; }
    }
}

internal sealed class TrackerSaveData
{
    public Dictionary<string, TrackedEntry> Entries { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class TrackedEntry
{
    public string Note { get; set; } = "";
    public bool Active { get; set; }
    public int? Quality { get; set; }
    public int TargetCount { get; set; } = 1;
}

internal sealed record CatalogItem(string Id, string Name);
internal sealed record BirthdayMatch(string NpcName, string Name, int Days);
internal sealed record QuestItemRequirement(string ItemId, string QuestName, int RequiredCount);
internal sealed record HudNotice(string Title, float DurationMs, bool IsError = false, string? Subtitle = null, float FadeDurationMs = 500f, string[]? HighlightTerms = null, bool IsGoalComplete = false);
