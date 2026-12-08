using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game.Brio;

public static class BrioWorldObjectManifestReader
{
	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true,
		IncludeFields = true,
		WriteIndented = true
	};

	public static bool TryRead(string path, out BrioWorldObjectManifest manifest, out string status)
	{
		manifest = new BrioWorldObjectManifest();
		status = string.Empty;
		try
		{
			if (string.IsNullOrWhiteSpace(path))
			{
				status = "Brio 场景单位清单路径为空。";
				return false;
			}
			if (!File.Exists(path))
			{
				status = "找不到 Brio 场景单位清单：" + path;
				return false;
			}
			string json = File.ReadAllText(path);
			manifest = JsonSerializer.Deserialize<BrioWorldObjectManifest>(json, JsonOptions) ?? new BrioWorldObjectManifest();
			manifest.Objects = Normalize(manifest.Objects);
			status = $"已读取 Brio 场景/家具单位：{manifest.Objects.Count}";
			return true;
		}
		catch (Exception ex)
		{
			status = "读取 Brio 场景单位清单失败：" + ex.Message;
			return false;
		}
	}

	public static string ToJson(BrioWorldObjectManifest manifest)
	{
		return JsonSerializer.Serialize(manifest, JsonOptions);
	}

	private static List<BrioWorldObjectBinding> Normalize(IEnumerable<BrioWorldObjectBinding> objects)
	{
		List<BrioWorldObjectBinding> list = new List<BrioWorldObjectBinding>();
		int num = 1;
		foreach (BrioWorldObjectBinding @object in objects)
		{
			if (string.IsNullOrWhiteSpace(@object.Id))
			{
				@object.Id = Guid.NewGuid().ToString("N");
			}
			if (string.IsNullOrWhiteSpace(@object.Name))
			{
				@object.Name = (string.IsNullOrWhiteSpace(@object.ObjectType) ? $"Brio Scene Object {num:000}" : $"{@object.ObjectType} {num:000}");
			}
			list.Add(@object);
			num++;
		}
		return list;
	}
}
