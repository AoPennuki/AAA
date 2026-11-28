using System.Collections.Generic;

namespace TimelineRecorder.Timeline;

public static class ActorAnimationSlots
{
	public const uint MinSlot = 0u;

	public const uint MaxSlot = 13u;

	public const uint LipsSlot = 7u;

	public static IReadOnlyList<uint> All { get; } = new _003C_003Ez__ReadOnlyArray<uint>(new uint[14]
	{
		0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u,
		10u, 11u, 12u, 13u
	});

	public static IReadOnlyList<uint> DefaultVisiblePartitions { get; } = new _003C_003Ez__ReadOnlyArray<uint>(new uint[3] { 1u, 2u, 7u });

	public static bool IsDefaultVisiblePartition(uint slot)
	{
		if (slot - 1 <= 1 || slot == 7)
		{
			return true;
		}
		return false;
	}

	public static string LabelCn(uint slot)
	{
		return slot switch
		{
			0u => "基础 / 全身", 
			1u => "上半身", 
			2u => "面部 / 表情 / 眼神", 
			3u => "叠加", 
			4u => "未知 4", 
			5u => "未知 5", 
			6u => "未知 6", 
			7u => "嘴型", 
			8u => "部件 1", 
			9u => "部件 2", 
			10u => "部件 3", 
			11u => "部件 4", 
			12u => "覆盖", 
			13u => "扩展 13", 
			_ => $"槽位 {slot}", 
		};
	}

	public static string LabelEn(uint slot)
	{
		return slot switch
		{
			0u => "Base / Full Body", 
			1u => "Upper Body", 
			2u => "Facial / Expression / Eyes", 
			3u => "Additive", 
			4u => "Unknown 4", 
			5u => "Unknown 5", 
			6u => "Unknown 6", 
			7u => "Lips", 
			8u => "Parts 1", 
			9u => "Parts 2", 
			10u => "Parts 3", 
			11u => "Parts 4", 
			12u => "Overlay", 
			13u => "Extra 13", 
			_ => $"Slot {slot}", 
		};
	}

	public static string ShortLabelCn(uint slot)
	{
		return $"S{slot} {LabelCn(slot)}";
	}

	public static string ShortLabelEn(uint slot)
	{
		return $"S{slot} {LabelEn(slot)}";
	}

	public static string ShortLabelJp(uint slot)
	{
		string label = slot switch
		{
			0 => "基本・全身",
			1 => "上半身",
			2 => "表情・視線",
			3 => "加算",
			7 => "口パク",
			>= 8 and <= 11 => $"パーツ {slot - 7}",
			12 => "オーバーレイ",
			13 => "拡張",
			_ => "不明",
		};
		return $"S{slot} {label}";
	}
}
