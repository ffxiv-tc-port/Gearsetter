using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Gearsetter.GameData;
using LLib.GameData;
using LLib.Gear;

namespace Gearsetter.Model;

internal sealed class ItemList
{
    private static readonly ReadOnlyDictionary<uint, byte> PreferredItems = new Dictionary<uint, byte>()
    {
        { 16039, 50 },
        { 24589, 70 },
        { 33648, 80 },
        { 41081, 90 },
        { 44410, 60 },
    }.AsReadOnly();

    public required EClassJob ClassJob { get; init; }
    public required EEquipSlotCategory EquipSlotCategory { get; init; }
    public required uint ItemUiCategory { get; init; }
    /// <summary>
    /// 只放基礎項；<see cref="GameDataHolder"/> 建構完成後不再改動（背景評估、瀏覽器、IPC 同時讀）。
    /// 要含持有物的清單一律用 <see cref="WithInventory"/> 另建一份。
    /// </summary>
    public required List<BaseItem> Items { get; set; }
    public EBaseParam PrimaryStat { get; set; }
    public IReadOnlyList<EBaseParam> SubstatPriorities { get; private set; } = new List<EBaseParam>();

    private Dictionary<(uint ItemId, bool Hq), BaseItem>? _itemIndex;

    public void Sort()
    {
        Items = Items
            .OrderDescending(new ItemComparer(SubstatPriorities))
            .ToList();
        _itemIndex = null;
    }

    public void UpdateStats(Dictionary<EClassJob, EBaseParam> primaryStats, Configuration configuration)
    {
        if (ClassJob.IsTank())
            SubstatPriorities = configuration.StatPriorityTanks;
        else if (ClassJob.IsHealer())
            SubstatPriorities = configuration.StatPriorityHealer;
        else if (ClassJob.IsMelee())
            SubstatPriorities = configuration.StatPriorityMelee;
        else if (ClassJob.IsPhysicalRanged())
            SubstatPriorities = configuration.StatPriorityPhysicalRanged;
        else if (ClassJob.IsCaster())
            SubstatPriorities = configuration.StatPriorityCaster;
        else if (ClassJob.IsCrafter())
            SubstatPriorities = configuration.StatPriorityCrafter;
        else if (ClassJob.IsGatherer())
            SubstatPriorities = configuration.StatPriorityGatherer;
        else
            SubstatPriorities = [];

        if (primaryStats.TryGetValue(ClassJob, out EBaseParam primaryStat))
        {
            PrimaryStat = primaryStat;
            Items = Items
                .Where(x => x is EquipmentItem)
                .Cast<EquipmentItem>()
                .Select(x => x with { PrimaryStat = x.Stats.Get(primaryStat) })
                .Cast<BaseItem>()
                .ToList();
        }

        _itemIndex = null;
    }

    /// <summary>
    /// 回傳新清單：基礎項在前、持有項依背包順序接在後面，再穩定排序（比較相同時基礎項在前）。
    /// 不改 <see cref="Items"/>，可在任何執行緒呼叫。
    /// </summary>
    public List<BaseItem> WithInventory(Dictionary<(uint ItemId, bool Hq), List<EquipmentStats>> inventoryItems,
        bool includeWithoutMateria)
    {
        var index = _itemIndex ??= BuildItemIndex();
        List<BaseItem> result = new(Items);
        foreach (var inventoryItem in inventoryItems)
        {
            if (!index.TryGetValue(inventoryItem.Key, out var basicItem))
                continue;

            foreach (var inventoryStats in inventoryItem.Value)
            {
                if (includeWithoutMateria || inventoryStats.HasMateria())
                    result.Add(
                        new InventoryItem(basicItem.Item, basicItem.Hq, inventoryStats, basicItem.ClassJob, basicItem.SourceIds)
                        {
                            PrimaryStat = basicItem.Stats.Get(PrimaryStat)
                        });
            }
        }

        return result
            .OrderDescending(new ItemComparer(SubstatPriorities))
            .ToList();
    }

    private Dictionary<(uint ItemId, bool Hq), BaseItem> BuildItemIndex()
    {
        Dictionary<(uint ItemId, bool Hq), BaseItem> index = new();
        foreach (var item in Items)
            index.TryAdd((item.ItemId, item.Hq), item);
        return index;
    }

    private sealed class ItemComparer(IReadOnlyList<EBaseParam> substatPriorities) : IComparer<BaseItem>
    {
        public int Compare(BaseItem? a, BaseItem? b)
        {
            ArgumentNullException.ThrowIfNull(a);
            ArgumentNullException.ThrowIfNull(b);

            // weapons: most damage wins
            int damageA = a.Damage;
            int damageB = b.Damage;
            if (damageA != damageB)
                return damageA.CompareTo(damageB);

            bool hasPriorityA = TryGetPreferredItemPriority(a, b, out byte priorityA);
            bool hasPriorityB = TryGetPreferredItemPriority(b, a, out byte priorityB);
            if ((hasPriorityA || hasPriorityB) && priorityA != priorityB)
                return priorityA.CompareTo(priorityB);

            // gear: primary stat wins
            //
            // we pretend every gear item has at least 1 primary stat to ensure weathered items are sorted last(ish),
            // where they would otherwise get sorted as better-than-shire items (while that may be correct, it's also
            // stupid)
            int primaryStatA = Math.Max(1, a.PrimaryStat);
            int primaryStatB = Math.Max(1, b.PrimaryStat);
            if (primaryStatA != primaryStatB)
                return primaryStatA.CompareTo(primaryStatB);

            // gear: vitality wins
            int vitalityA = a.Stats.Get(EBaseParam.Vitality);
            int vitalityB = b.Stats.Get(EBaseParam.Vitality);
            if (vitalityA != vitalityB)
                return vitalityA.CompareTo(vitalityB);

            // sum of relevant substats
            int sumOfSubstatsA = SumOfSubstats(a);
            int sumOfSubstatsB = SumOfSubstats(b);

            // some relics have no substats in the sheets, since they can be allocated dynamically
            // they are -generally- better/equal to any other weapon on that ilvl
            if (sumOfSubstatsA == 0 && a.IsCombatRelicWithoutSubstats())
                sumOfSubstatsA = int.MaxValue;
            if (sumOfSubstatsB == 0 && b.IsCombatRelicWithoutSubstats())
                sumOfSubstatsB = int.MaxValue;

            if (sumOfSubstatsA != sumOfSubstatsB)
                return sumOfSubstatsA.CompareTo(sumOfSubstatsB);

            // level-based sorting
            if (a.Level != b.Level)
                return a.Level.CompareTo(b.Level);
            if (a.ItemLevel != b.ItemLevel)
                return a.ItemLevel.CompareTo(b.ItemLevel);
            if (a.Rarity != b.Rarity)
            {
                // aetherial items aren't "special" enough to be sorted higher than normal gear
                int rarityA = a.Rarity;
                int rarityB = b.Rarity;

                if (rarityA == 7)
                    rarityA = 1;

                if (rarityB == 7)
                    rarityB = 1;

                return rarityA.CompareTo(rarityB);
            }

            // individual substats
            foreach (EBaseParam substat in substatPriorities)
            {
                int substatA = a.Stats.Get(substat);
                int substatB = b.Stats.Get(substat);
                if (substatA != substatB)
                    return substatA.CompareTo(substatB);
            }

            // fallback
            return string.CompareOrdinal(a.Name, b.Name);
        }

        private int SumOfSubstats(BaseItem item)
        {
            int sum = 0;
            foreach (EBaseParam substat in substatPriorities)
                sum += item.Stats.Get(substat);
            return sum;
        }

        private static bool TryGetPreferredItemPriority(BaseItem self, BaseItem other, out byte priority)
        {
            if (PreferredItems.TryGetValue(self.ItemId, out byte levelSelf))
            {
                // both items are preferred, sort by level only
                if (PreferredItems.TryGetValue(other.ItemId, out byte _))
                {
                    priority = levelSelf;
                    return true;
                }

                // if they're the same level, place the preferred item last
                if (levelSelf == other.Level)
                {
                    priority = (byte)(levelSelf - 1);
                    return true;
                }

                priority = levelSelf;
                return true;
            }
            else
            {
                priority = self.Level;
                return false;
            }
        }
    }
}
