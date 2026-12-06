using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Gearsetter.GameData;
using Gearsetter.Model;
using LLib.GameData;
using LLib.Gear;
using LLib.ImGui;
using Lumina.Excel.Sheets;

namespace Gearsetter.Windows;

internal sealed class EquipmentBrowserWindow : LWindow, IDisposable
{
    private static readonly TimeSpan MinInventoryRefreshInterval = TimeSpan.FromSeconds(2);
    private static readonly string WidestSubstatSample = "9999 +99 " + SeIconChar.Debuff.ToIconString();

    private readonly GearsetterPlugin _plugin;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly GameDataHolder _dataHolder;
    private readonly IClientState _clientState;
    private readonly IChatGui _chatGui;
    private readonly IDataManager _dataManager;
    private readonly IGameInventory _gameInventory;

    private readonly IObjectTable _objectTable;
    private readonly string[] _classJobNames;
    private readonly EClassJob[] _classJobIds;

    private EClassJob _selectedClassJob = EClassJob.Paladin;
    private EEquipSlotCategory _selectedEquipmentCategory = EEquipSlotCategory.None;
    private string[] _equipmentCategoryNames = [];
    private EEquipSlotCategory[] _equipmentCategoryIds = [];

    private bool _onlyShowOwnedItems;
    private bool _onlyShowEquippableItems;
    private bool _hideNormalQualityItems = true;

    // Cache for TakeInventorySnapshot(): that call re-scans all 4 bags + the full
    // armoury chest and recalculates materia stats per item, which used to run on
    // every single ImGui frame while this window was open. Recompute only when the
    // inventory actually changed (IGameInventory.InventoryChanged) or, as a safety
    // net in case that event is ever missed, at most once every 2 seconds.
    private Dictionary<(uint ItemId, bool Hq), List<EquipmentStats>> _cachedInventoryItems = new();
    private bool _inventoryDirty = true;
    private DateTime _lastInventoryRefresh = DateTime.MinValue;

    // 要畫的列（已套用持有物、排序、篩選）；鍵沒變就沿用，不每幀重排。背包快取換新時字典參考跟著換。
    private List<BaseItem> _visibleRows = [];
    private (ItemList? List, Dictionary<(uint ItemId, bool Hq), List<EquipmentStats>>? Inventory, bool OnlyOwned,
        bool HideNq, byte MaxLevel) _visibleRowsKey;

    public EquipmentBrowserWindow(GearsetterPlugin plugin,
        IDalamudPluginInterface pluginInterface,
        GameDataHolder dataHolder,
        IClientState clientState,
        IChatGui chatGui,
        IDataManager dataManager,
        IGameInventory gameInventory,
        IObjectTable objectTable)
        : base("Equipment Browser".Loc() + "###GearsetterBrowser")
    {
        _plugin = plugin;
        _pluginInterface = pluginInterface;
        _dataHolder = dataHolder;
        _clientState = clientState;
        _chatGui = chatGui;
        _dataManager = dataManager;
        _gameInventory = gameInventory;
        _objectTable = objectTable;
        _gameInventory.InventoryChanged += OnInventoryChanged;
        _classJobNames = dataHolder.ClassJobNames
            .Where(x => x.ClassJob.AsJob() == x.ClassJob)
            .Select(x => x.Name)
            .ToArray();
        _classJobIds = dataHolder.ClassJobNames
            .Where(x => x.ClassJob.AsJob() == x.ClassJob)
            .Select(x => x.ClassJob)
            .ToArray();
        UpdateEquipmentCategories();

        SizeCondition = ImGuiCond.FirstUseEver;
    }

    // Size／SizeConstraints 會被 Window 再乘一次 GlobalScale，所以先除掉；建構子沒有 ImGui context，只能在這裡算。
    public override void PreDraw()
    {
        Vector2 size = new Vector2(800, 500) * (ImGui.GetFontSize() / 16f / ImGuiHelpers.GlobalScale);
        Size = size;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = size };
        base.PreDraw();
    }

    public void Dispose()
    {
        _gameInventory.InventoryChanged -= OnInventoryChanged;
    }

    private void OnInventoryChanged(IReadOnlyCollection<InventoryEventArgs> events) => _inventoryDirty = true;

    private Dictionary<(uint ItemId, bool Hq), List<EquipmentStats>> GetCachedInventoryItems()
    {
        if (_inventoryDirty || DateTime.UtcNow - _lastInventoryRefresh > MinInventoryRefreshInterval)
        {
            _cachedInventoryItems = _plugin.TakeInventorySnapshot().Items;
            _inventoryDirty = false;
            _lastInventoryRefresh = DateTime.UtcNow;
        }

        return _cachedInventoryItems;
    }

    public override void OnOpen()
    {
        if (_objectTable.LocalPlayer != null)
            _selectedClassJob = ((EClassJob)_objectTable.LocalPlayer.ClassJob.RowId).AsJob();

        UpdateEquipmentCategories();
        _inventoryDirty = true;
    }

    public override bool DrawConditions()
    {
        return _clientState.IsLoggedIn;
    }

    public override unsafe void DrawContent()
    {
        int currentClassJob = Array.IndexOf(_classJobIds, _selectedClassJob);
        if (currentClassJob == -1)
        {
            _selectedClassJob = EClassJob.Paladin;
            currentClassJob = Array.IndexOf(_classJobIds, _selectedClassJob);
            UpdateEquipmentCategories();
        }

        if (ImGui.Combo("Class/Job".Loc(), ref currentClassJob, _classJobNames, _classJobNames.Length))
        {
            _selectedClassJob = _classJobIds[currentClassJob];
            UpdateEquipmentCategories();
        }

        int currentCategory = Array.IndexOf(_equipmentCategoryIds, _selectedEquipmentCategory);
        if (currentCategory == -1)
        {
            if (_equipmentCategoryIds.Length == 0)
                return;

            _selectedEquipmentCategory = _equipmentCategoryIds[0];
            currentCategory = 0;
        }

        if (ImGui.Combo("Category".Loc(), ref currentCategory, _equipmentCategoryNames, _equipmentCategoryNames.Length))
            _selectedEquipmentCategory = _equipmentCategoryIds[currentCategory];

        var itemList = _dataHolder.GetItemList(_selectedClassJob, _selectedEquipmentCategory);
        if (itemList == null)
            return;

        ImGui.Checkbox("Only show items matching your level".Loc(), ref _onlyShowEquippableItems);
        ImGui.SameLine();
        ImGui.Checkbox("Only show owned items".Loc(), ref _onlyShowOwnedItems);
        ImGui.SameLine();
        ImGui.Checkbox("Hide normal quality items".Loc(), ref _hideNormalQualityItems);

        byte maxLevel = byte.MaxValue;
        if (_onlyShowEquippableItems)
            maxLevel = _plugin.GetLevel(_selectedClassJob);

        List<BaseItem> rows = GetVisibleRows(itemList, maxLevel);

        bool includeDamage = _selectedEquipmentCategory is EEquipSlotCategory.OneHandedMainHand
                                 or EEquipSlotCategory.Shield
                                 or EEquipSlotCategory.TwoHandedMainHand
                             && !itemList.ClassJob.IsCrafter()
                             && !itemList.ClassJob.IsGatherer();

        var hoverColorPtr = ImGui.GetStyleColorVec4(ImGuiCol.HeaderHovered);
        var hoverColor = new Vector4(hoverColorPtr->X, hoverColorPtr->Y, hoverColorPtr->Z, 0.3f);

        if (ImGui.BeginTable("ItemList", 3 + (includeDamage ? 1 : 0) + itemList.SubstatPriorities.Count,
                ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable))
        {
            // 固定欄寬取「表頭」與「最寬的值」較大者，CalcTextSize 已隨字級縮放。
            ImGui.TableSetupColumn("Name".Loc(), ImGuiTableColumnFlags.None, 300);
            ImGui.TableSetupColumn("###ItemSource", ImGuiTableColumnFlags.WidthFixed, 20 * ImGui.GetFontSize() / 16);
            ImGui.TableSetupColumn("Level".Loc(), ImGuiTableColumnFlags.WidthFixed, ColumnWidth("Level".Loc(), "100 (999)"));
            if (includeDamage)
                ImGui.TableSetupColumn("Damage".Loc(), ImGuiTableColumnFlags.WidthFixed, ColumnWidth("Damage".Loc(), "999"));
            foreach (var substat in itemList.SubstatPriorities)
            {
                string header = _dataHolder.StatNames.GetValueOrDefault(substat, substat.ToString());
                ImGui.TableSetupColumn(header, ImGuiTableColumnFlags.WidthFixed, ColumnWidth(header, WidestSubstatSample));
            }

            ImGui.TableHeadersRow();

            ImGui.PushStyleColor(ImGuiCol.HeaderHovered, hoverColor);
            var clipper = ImGui.ImGuiListClipper();
            try
            {
                clipper.Begin(rows.Count);
                while (clipper.Step())
                {
                    for (int i = Math.Max(0, clipper.DisplayStart); i < clipper.DisplayEnd && i < rows.Count; ++i)
                        DrawItemRow(rows[i], includeDamage, itemList);
                }
            }
            finally
            {
                clipper.End();
                clipper.Destroy();
            }

            ImGui.PopStyleColor();
            ImGui.EndTable();
        }
    }

    private static float ColumnWidth(string header, string widestValue)
        => Math.Max(ImGui.CalcTextSize(header).X, ImGui.CalcTextSize(widestValue).X);

    private List<BaseItem> GetVisibleRows(ItemList itemList, byte maxLevel)
    {
        var inventory = GetCachedInventoryItems();
        var key = (itemList, inventory, _onlyShowOwnedItems, _hideNormalQualityItems, maxLevel);
        if (_visibleRowsKey == key)
            return _visibleRows;

        _visibleRows = itemList.WithInventory(inventory, _onlyShowOwnedItems)
            .Where(item => item is InventoryItem || !_onlyShowOwnedItems)
            .Where(item => item.Level <= maxLevel)
            .Where(item => !_hideNormalQualityItems || item is not { CanBeHq: true, Hq: false })
            .ToList();
        _visibleRowsKey = key;
        return _visibleRows;
    }

    private void DrawItemRow(BaseItem item, bool includeDamage, ItemList itemList)
    {
        ImGui.TableNextRow();

        if (ImGui.TableNextColumn())
        {
            Vector4? color = item.Rarity switch
            {
                2 => ImGuiColors.ParsedGreen,
                3 => ImGuiColors.ParsedBlue,
                4 => ImGuiColors.ParsedPurple,
                7 => ImGuiColors.ParsedPink,
                _ => null,
            };

            string name = item.Name;
            if (item.Hq)
                name += $" {SeIconChar.HighQuality.ToIconString()}";
            if (item is InventoryItem { Stats.MateriaCount: > 0 } inventoryItem)
                name +=
                    $"    {string.Join("", Enumerable.Repeat(SeIconChar.Circle.ToIconString(), inventoryItem.Stats.MateriaCount))}";

            if (color != null)
                ImGui.PushStyleColor(ImGuiCol.Text, color.Value);

            ImGui.Selectable(name, false, ImGuiSelectableFlags.SpanAllColumns);

            if (color != null)
                ImGui.PopStyleColor();

            if (ImGui.IsItemClicked())
            {
                try
                {
                    _chatGui.Print(SeString.CreateItemLink(item.ItemId, item.Hq));
                }
                catch (Exception)
                {
                    // doesn't matter, just nice-to-have
                }
            }
        }

        if (ImGui.TableNextColumn())
        {
            if (item.SourceIds.Count > 0)
            {
                using (_ = _pluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
                    ImGui.Text(FontAwesomeIcon.Suitcase.ToIconString());

                if (ImGui.IsItemHovered())
                {
                    using (_ = ImRaii.Tooltip())
                    {
                        foreach (var source in item.SourceIds)
                        {
                            var sourceItem = _dataManager.GetExcelSheet<Item>().GetRow(source);
                            ImGui.BulletText(sourceItem.Name.ExtractText());
                        }
                    }
                }
            }
        }

        if (ImGui.TableNextColumn())
        {
            if (item.Level >= 50 && item.Level % 10 == 0)
                ImGui.Text(string.Create(CultureInfo.InvariantCulture, $"{item.Level} ({item.ItemLevel})"));
            else
                ImGui.Text(item.Level.ToString(CultureInfo.InvariantCulture));
        }

        if (includeDamage && ImGui.TableNextColumn())
            ImGui.Text(item.Damage.ToString(CultureInfo.CurrentCulture));

        foreach (EBaseParam substat in itemList.SubstatPriorities)
        {
            if (ImGui.TableNextColumn())
            {
                var estat = item.Stats.GetEquipment(substat);
                var mstat = item.Stats.GetMateria(substat);
                if (estat == 0 && mstat == 0)
                    ImGui.Text("-");
                else if (mstat == 0)
                    ImGui.Text(string.Create(CultureInfo.InvariantCulture, $"{estat}"));
                else
                    ImGui.Text(string.Create(CultureInfo.InvariantCulture, $"{estat} +{mstat}"));

                if (item.Stats.IsOvercapped(substat))
                {
                    ImGui.SameLine();
                    ImGui.Text(SeIconChar.Debuff.ToIconString());
                }
            }
        }
    }

    private void UpdateEquipmentCategories()
    {
        var categories = _dataHolder.GetItemListsForJob(_selectedClassJob);
        _equipmentCategoryNames = categories.Select(x => x.UiCategoryName).ToArray();
        _equipmentCategoryIds = categories.Select(x => x.EquipSlotCategory).ToArray();

        if (_equipmentCategoryIds.Length > 0 && !_equipmentCategoryIds.Contains(_selectedEquipmentCategory))
            _selectedEquipmentCategory = _equipmentCategoryIds[0];
        else if (_equipmentCategoryIds.Length == 0)
            _selectedEquipmentCategory = EEquipSlotCategory.None;
    }
}
