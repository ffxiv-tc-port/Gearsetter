using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game.Command;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Gearsetter.External;
using Gearsetter.GameData;
using Gearsetter.Model;
using Gearsetter.Windows;
using LLib.GameData;
using LLib.Gear;
using Lumina.Excel.Sheets;
using GrandCompany = FFXIVClientStructs.FFXIV.Client.UI.Agent.GrandCompany;
using InventoryItem = FFXIVClientStructs.FFXIV.Client.Game.InventoryItem;

namespace Gearsetter;

[SuppressMessage("ReSharper", "UnusedType.Global")]
public sealed class GearsetterPlugin : IDalamudPlugin
{
    private readonly WindowSystem _windowSystem = new(nameof(GearsetterPlugin));
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IChatGui _chatGui;
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _pluginLog;
    private readonly IClientState _clientState;

    private readonly IObjectTable _objectTable;
    private readonly GearsetterIpc _gearsetterIpc;
    private readonly Configuration _configuration;
    private readonly GearStatsCalculator _gearStatsCalculator;
    private readonly GameDataHolder _gameDataHolder;
    private readonly EquipmentBrowserWindow _equipmentBrowserWindow;
    private readonly ConfigWindow _configWindow;
    private readonly ReadOnlyDictionary<byte, DalamudLinkPayload> _linkPayloads;
    private readonly Dictionary<EClassJob, byte> _classJobToArrayIndex;

    public GearsetterPlugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IChatGui chatGui,
        IDataManager dataManager, IPluginLog pluginLog, IClientState clientState, IGameInventory gameInventory,
        IObjectTable objectTable)
    {
        ArgumentNullException.ThrowIfNull(dataManager);
        ArgumentNullException.ThrowIfNull(pluginInterface);

        // Must run before any window is constructed or command registered, as those
        // resolve their .Loc() text once at construction time.
        Localization.Init(pluginInterface.AssemblyLocation.DirectoryName);

        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _chatGui = chatGui;
        _dataManager = dataManager;
        _pluginLog = pluginLog;
        _clientState = clientState;
        _objectTable = objectTable;

        Configuration? configuration = (Configuration?)_pluginInterface.GetPluginConfig();
        if (configuration == null)
        {
            configuration = Configuration.Create();
            _pluginInterface.SavePluginConfig(configuration);
        }

        configuration.RestoreNullLists();
        _configuration = configuration;
        _gearStatsCalculator = new GearStatsCalculator(dataManager);
        _gameDataHolder = new GameDataHolder(dataManager, _configuration, _gearStatsCalculator, _pluginLog);
        _equipmentBrowserWindow = new EquipmentBrowserWindow(this, _pluginInterface, _gameDataHolder, _clientState, _chatGui, _dataManager, gameInventory, _objectTable);
        _windowSystem.AddWindow(_equipmentBrowserWindow);
        _configWindow = new ConfigWindow(_pluginInterface, _configuration);
        _windowSystem.AddWindow(_configWindow);

        _commandManager.AddHandler("/gup", new CommandInfo(ShowUpgrades)
        {
            HelpMessage = "Show possible gear upgrades for all gearsets".Loc()
        });
        _commandManager.AddHandler("/gbrowser", new CommandInfo(ToggleEquipmentBrowser)
        {
            HelpMessage = "Toggle the equipment browser window".Loc()
        });
        _linkPayloads = Enumerable.Range(0, 100)
            .ToDictionary(x => (byte)x, x => _chatGui.AddChatLinkHandler((byte)x, ChangeGearset)).AsReadOnly();
        _clientState.TerritoryChanged += TerritoryChanged;
        _pluginInterface.UiBuilder.Draw += _windowSystem.Draw;
        _pluginInterface.UiBuilder.OpenMainUi += _equipmentBrowserWindow.Toggle;
        _pluginInterface.UiBuilder.OpenConfigUi += _configWindow.Toggle;

        _classJobToArrayIndex = dataManager.GetExcelSheet<ClassJob>()
            .Where(x => x.RowId > 0 && Enum.IsDefined(typeof(EClassJob), x.RowId))
            .ToDictionary(x => (EClassJob)x.RowId, x => (byte)x.ExpArrayIndex);

        // IPC 最後才註冊：前面任何一步擲例外，別的插件都不會叫到半建好的實例。
        _gearsetterIpc = new GearsetterIpc(this, _pluginInterface, _pluginLog);
    }

    private unsafe void TerritoryChanged(ushort territory)
    {
        if (!_configuration.ShowRecommendationsWhenEnteringGcArea)
            return;

        try
        {
            var playerState = PlayerState.Instance();
            if (playerState == null)
                return;

            var grandCompany = (GrandCompany)playerState->GrandCompany;
            if ((grandCompany == GrandCompany.Maelstrom && territory == 128) ||
                (grandCompany == GrandCompany.TwinAdder && territory == 132) ||
                (grandCompany == GrandCompany.ImmortalFlames && territory == 130))
                ShowUpgrades(automatic: true);
        }
        catch (Exception e)
        {
            _pluginLog.Warning(e, "Could not show upgrades when entering Grand Company area.");
        }
    }


    private void ToggleEquipmentBrowser(string command, string arguments)
        => _equipmentBrowserWindow.Toggle();

    private void ShowUpgrades(string command, string arguments)
    {
        byte? level = null;
        if (arguments.Length > 0 && byte.TryParse(arguments, out byte parsedLevel))
            level = parsedLevel;
        ShowUpgrades(level);
    }

    /// <summary>
    /// <paramref name="automatic"/>＝進城自動提示：資料沒載入就安靜跳過、沒有建議也不印「都沒有可以升級」；
    /// 手動 /gup 資料沒載入時印一行說明。
    /// </summary>
    private unsafe void ShowUpgrades(byte? level = null, bool automatic = false)
    {
        DateTime start = DateTime.Now;
        bool onlyCurrentJob = level != null;
        uint? currentClassJob = _objectTable.LocalPlayer?.ClassJob.RowId;
        var gearsetModule = RaptureGearsetModule.Instance();
        if (!_clientState.IsLoggedIn || gearsetModule == null || !IsInventoryLoaded() ||
            (onlyCurrentJob && currentClassJob == null))
        {
            if (automatic)
                _pluginLog.Information("Skipping automatic upgrade check: character or inventory data not loaded yet.");
            else
                _chatGui.Print("Character or inventory data isn't loaded yet. Please try again in a moment.".Loc());
            return;
        }

        InventorySnapshot inventory = TakeInventorySnapshot();

        if (onlyCurrentJob)
            _chatGui.Print("Checking only gearsets for your current class/job...".Loc());

        List<GearsetData> gearsets = new List<GearsetData>();
        for (int i = 0; i < 100; ++i)
        {
            var gearset = gearsetModule->GetGearset(i);
            if (gearset != null && gearset->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.Exists))
            {
                if (onlyCurrentJob && gearset->ClassJob != currentClassJob)
                    continue;

                var gearsetData = PrepareGearset(gearset);
                if (gearsetData != null)
                    gearsets.Add(gearsetData);
            }
        }

        _pluginLog.Information($"Preparing gearsets took {DateTime.Now - start}");

        // 背景只碰受管理快照（inventory、gearsets），不讀原生記憶體。
        Task.Run(() =>
        {
            try
            {
                start = DateTime.Now;
                bool anyUpgrade = false;
                foreach (GearsetData gearset in gearsets)
                    anyUpgrade |= HandleGearset(gearset, inventory, level);

                if (!anyUpgrade && !automatic)
                    _chatGui.Print("All your gearsets are OK.".Loc());

                _pluginLog.Information($"Evaluating gearsets took {DateTime.Now - start}");
            }
            catch (Exception e)
            {
                _pluginLog.Error(e, "Could not evaluate gearsets.");
            }
        });
    }

    private unsafe GearsetData? PrepareGearset(RaptureGearsetModule.GearsetEntry* gearset)
    {
        string name = GetGearsetName(gearset);
        if (name.Contains('_', StringComparison.Ordinal) ||
            name.Contains("Eureka", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Bozja", StringComparison.OrdinalIgnoreCase))
            return null;

        return new GearsetData(_dataManager, _gearStatsCalculator, gearset, name);
    }

    internal unsafe List<RecommendedItemChange> GetRecommendedUpgrades(RaptureGearsetModule.GearsetEntry* gearset,
        byte? level = null)
    {
        GearsetData gearsetData = new GearsetData(_dataManager, _gearStatsCalculator, gearset, GetGearsetName(gearset));
        InventorySnapshot inventoryItems = TakeInventorySnapshot();
        return GetRecommendedUpgrades(gearsetData, inventoryItems, level);
    }

    private List<RecommendedItemChange> GetRecommendedUpgrades(GearsetData gearset,
        InventorySnapshot inventoryItems, byte? level)
    {
        List<RecommendedItemChange> Handle(string label,
            (EquipmentItem?, RaptureGearsetModule.GearsetItemIndex)[] gearsetItems,
            EEquipSlotCategory category)
        {
            return HandleGearsetItem(label, gearset, gearsetItems, inventoryItems, category, level);
        }

        List<List<RecommendedItemChange>> upgrades = new()
        {
            Handle("Main Hand".Loc(), [(gearset.MainHand, RaptureGearsetModule.GearsetItemIndex.MainHand)],
                EEquipSlotCategory.None),
            HandleOffHand(gearset, inventoryItems, level),

            Handle("Head".Loc(), [(gearset.Head, RaptureGearsetModule.GearsetItemIndex.Head)],
                EEquipSlotCategory.Head),
            Handle("Body".Loc(), [(gearset.Body, RaptureGearsetModule.GearsetItemIndex.Body)],
                EEquipSlotCategory.Body),
            Handle("Hands".Loc(), [(gearset.Hands, RaptureGearsetModule.GearsetItemIndex.Hands)],
                EEquipSlotCategory.Hands),
            Handle("Legs".Loc(), [(gearset.Legs, RaptureGearsetModule.GearsetItemIndex.Legs)],
                EEquipSlotCategory.Legs),
            Handle("Feet".Loc(), [(gearset.Feet, RaptureGearsetModule.GearsetItemIndex.Feet)],
                EEquipSlotCategory.Feet),

            Handle("Ears".Loc(), [(gearset.Ears, RaptureGearsetModule.GearsetItemIndex.Ears)],
                EEquipSlotCategory.Ears),
            Handle("Neck".Loc(), [(gearset.Neck, RaptureGearsetModule.GearsetItemIndex.Neck)],
                EEquipSlotCategory.Neck),
            Handle("Wrists".Loc(), [(gearset.Wrists, RaptureGearsetModule.GearsetItemIndex.Wrists)],
                EEquipSlotCategory.Wrists),
            Handle("Rings".Loc(),
                [
                    (gearset.RingLeft, RaptureGearsetModule.GearsetItemIndex.RingLeft),
                    (gearset.RingRight, RaptureGearsetModule.GearsetItemIndex.RingRight)
                ],
                EEquipSlotCategory.Rings),
        };

        return upgrades.SelectMany(x => x).ToList();
    }


    private bool HandleGearset(GearsetData gearset, InventorySnapshot inventoryItems, byte? level)
    {
        List<RecommendedItemChange> upgrades = GetRecommendedUpgrades(gearset, inventoryItems, level);
        if (upgrades.Count == 0)
            return false;

        _chatGui.Print(
            new SeStringBuilder()
                .Append("Gearset".Loc() + " ")
                .AddUiForeground(1)
                .Add(_linkPayloads[gearset.Id])
                .Append($"#{gearset.Id + 1}: ")
                .Append(gearset.Name)
                .Add(RawPayload.LinkTerminator)
                .AddUiForegroundOff()
                .AddText(level != null ? " " + "at ??".Loc(level) : "")
                .Build());

        foreach (var upgrade in upgrades)
            _chatGui.Print(new SeString(new TextPayload("  - ")).Append(upgrade.Text));

        return true;
    }

    /// <summary>
    /// This probably includes the ilvl; at the very minimum attempting to print this directly to chat will act as if
    /// the string ends after the name (and not render ANY text on the same line after the name).
    /// </summary>
    private unsafe string GetGearsetName(RaptureGearsetModule.GearsetEntry* gearset)
        => gearset->NameString.Split((char)0)[0];

    private List<RecommendedItemChange> HandleGearsetItem(string label, GearsetData gearset,
        (EquipmentItem? Item, RaptureGearsetModule.GearsetItemIndex Slot)[] gearsetItems,
        InventorySnapshot inventoryItems,
        EEquipSlotCategory equipSlotCategory, byte? level)
    {
        EClassJob classJob = gearset.ClassJob;
        List<RaptureGearsetModule.GearsetItemIndex> availableGearsetSlots = gearsetItems.Select(x => x.Slot).ToList();

        if (equipSlotCategory == EEquipSlotCategory.None && gearsetItems.Any(x => x.Item != null))
        {
            var firstEquippedItem = gearsetItems.First(x => x.Item != null);
            equipSlotCategory = firstEquippedItem.Item!.EquipSlotCategory;
        }

        if (equipSlotCategory == EEquipSlotCategory.None)
        {
            _pluginLog.Warning("Unable to find item to determine equip slot category");
            return [];
        }

        // 不在該職業任何清單裡的現有裝備當成空格（null），讓那一格也能收到建議。
        ((uint ItemId, bool Hq)? Item, RaptureGearsetModule.GearsetItemIndex Slot)[] currentItems = gearsetItems
            .Select(x =>
            {
                if (x.Item == null || !_gameDataHolder.IsKnownItem(classJob, x.Item.ItemId, x.Item.Hq))
                    return ((ValueTuple<uint, bool>?)null, x.Slot);

                return ((x.Item.ItemId, x.Item.Hq), x.Slot);
            })
            .ToArray();

        var availableList = _gameDataHolder.GetItemList(classJob, equipSlotCategory);
        if (availableList == null)
            return [];

        if (level == null)
            level = inventoryItems.GetLevel(classJob);

        var bestItems = availableList.WithInventory(inventoryItems.Items, true)
            .Where(x => x.Level <= level)
            .Where(x => x is Model.InventoryItem)
            .Take(gearsetItems.Length)
            .ToList();
        foreach (var currentItem in currentItems)
        {
            var foundIndex = bestItems.FindIndex(x =>
                currentItem.Item != null && currentItem.Item.Value.ItemId == x.ItemId && currentItem.Item.Value.Hq == x.Hq);
            if (foundIndex >= 0)
            {
                bestItems.RemoveAt(foundIndex);
                availableGearsetSlots.Remove(currentItem.Slot);
            }
        }

        return bestItems
            .Select(x =>
            {
                var slot = availableGearsetSlots[0];
                availableGearsetSlots.RemoveAt(0);

                return ToItemRecommendation(x, slot,
                    new SeString(new TextPayload($"{label}: "))
                        .Append(SeString.CreateItemLink(x.ItemId, x.Hq)),
                    inventoryItems);
            })
            .ToList();
    }

    private List<RecommendedItemChange> HandleOffHand(GearsetData gearset,
        InventorySnapshot inventoryItems, byte? level)
    {
        var mainHand = gearset.MainHand;
        if (mainHand == null)
            return [];

        // if it's a twohanded weapon, ignore it
        EEquipSlotCategory equipSlotCategory = mainHand.EquipSlotCategory;
        if (equipSlotCategory != EEquipSlotCategory.OneHandedMainHand)
            return [];

        return HandleGearsetItem("Off Hand".Loc(), gearset,
            [(gearset.OffHand, RaptureGearsetModule.GearsetItemIndex.OffHand)],
            inventoryItems,
            EEquipSlotCategory.Shield, level);
    }

    private unsafe void ChangeGearset(uint commandId, SeString seString)
    {
        // RaptureGearsetModule.Instance() 走 UIModule，UI 尚未建立時回 null（CS 手寫實作）。
        // 取不到就不換裝——聊天連結點下去沒反應，而不是崩潰。
        RaptureGearsetModule* gearsetModule = RaptureGearsetModule.Instance();
        if (gearsetModule == null)
            return;

        gearsetModule->EquipGearset((byte)commandId);
    }


    /// <summary>同款同魔晶石的持有物有好幾件時，一律回第一個相符的格子（AutoDuty 的第二輪換裝靠這個行為）。</summary>
    private static RecommendedItemChange ToItemRecommendation(BaseItem baseItem,
        RaptureGearsetModule.GearsetItemIndex targetSlot, SeString text, InventorySnapshot inventory)
    {
        foreach (var slot in inventory.Slots)
        {
            if (slot.ItemId == baseItem.ItemId && slot.Hq == baseItem.Hq && baseItem.Stats == slot.Stats)
                return new RecommendedItemChange(slot.ItemId, slot.Type, slot.Slot, targetSlot, text);
        }

        return new RecommendedItemChange(baseItem.ItemId, null, null, targetSlot, text);
    }

    private static unsafe bool IsInventoryLoaded()
    {
        InventoryManager* inventoryManager = InventoryManager.Instance();
        if (inventoryManager == null)
            return false;

        var bag = inventoryManager->GetInventoryContainer(InventoryType.Inventory1);
        var equipped = inventoryManager->GetInventoryContainer(InventoryType.EquippedItems);
        return bag != null && bag->IsLoaded && equipped != null && equipped->IsLoaded;
    }

    /// <summary>只能在框架執行緒呼叫；回傳的快照可交給任何執行緒。取不到的容器略過。</summary>
    internal unsafe InventorySnapshot TakeInventorySnapshot()
    {
        Dictionary<(uint, bool), List<EquipmentStats>> inventoryItems = new();
        List<InventorySlot> slots = new();
        InventoryManager* inventoryManager = InventoryManager.Instance();
        if (inventoryManager != null)
        {
            foreach (var inventoryType in _gameDataHolder.DefaultInventoryTypes)
            {
                var container = inventoryManager->GetInventoryContainer(inventoryType);
                if (container == null)
                    continue;

                for (int i = 0; i < container->Size; ++i)
                {
                    var item = container->GetInventorySlot(i);
                    if (item != null && item->ItemId != 0)
                    {
                        bool hq = item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
                        var key = (item->ItemId, hq);
                        if (!inventoryItems.TryGetValue(key, out var list))
                        {
                            list = new List<EquipmentStats>();
                            inventoryItems[key] = list;
                        }

                        EquipmentStats stats = FetchMateriaStats(item);
                        list.Add(stats);
                        slots.Add(new InventorySlot(inventoryType, i, item->ItemId, hq, stats));
                    }
                }
            }
        }

        Dictionary<EClassJob, byte> levels = new();
        foreach (var classJob in _classJobToArrayIndex.Keys)
            levels[classJob] = GetLevel(classJob);

        return new InventorySnapshot { Items = inventoryItems, Slots = slots, Levels = levels };
    }

    private unsafe EquipmentStats FetchMateriaStats(InventoryItem* item)
        => _gearStatsCalculator.CalculateGearStats(item);

    internal unsafe byte GetLevel(EClassJob classJob)
    {
        var playerState = PlayerState.Instance();
        if (playerState == null || !_classJobToArrayIndex.TryGetValue(classJob, out byte index))
            return 0;

        var levels = playerState->ClassJobLevels;
        return index < levels.Length ? (byte)levels[index] : (byte)0;
    }

    public void Dispose()
    {
        _pluginInterface.UiBuilder.OpenConfigUi -= _configWindow.Toggle;
        _pluginInterface.UiBuilder.OpenMainUi -= _equipmentBrowserWindow.Toggle;
        _pluginInterface.UiBuilder.Draw -= _windowSystem.Draw;
        _clientState.TerritoryChanged -= TerritoryChanged;
        _chatGui.RemoveChatLinkHandler();
        _commandManager.RemoveHandler("/gbrowser");
        _commandManager.RemoveHandler("/gup");
        _equipmentBrowserWindow.Dispose();
        _gearsetterIpc.Dispose();
    }
}
