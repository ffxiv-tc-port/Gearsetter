using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using LLib.GameData;
using LLib.Gear;

namespace Gearsetter.Model;

/// <summary>
/// 在框架執行緒上一次抄下的背包與職業等級；建好後不再改動，背景評估只碰這份、不讀原生記憶體。
/// <see cref="Slots"/> 依掃描順序（容器順序、格號遞增），找來源格時取第一個相符的格子。
/// </summary>
internal sealed class InventorySnapshot
{
    public required Dictionary<(uint ItemId, bool Hq), List<EquipmentStats>> Items { get; init; }
    public required IReadOnlyList<InventorySlot> Slots { get; init; }
    public required IReadOnlyDictionary<EClassJob, byte> Levels { get; init; }

    public byte GetLevel(EClassJob classJob) => Levels.GetValueOrDefault(classJob);
}

internal sealed record InventorySlot(InventoryType Type, int Slot, uint ItemId, bool Hq, EquipmentStats Stats);
