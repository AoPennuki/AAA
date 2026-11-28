using System;
using System.IO;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;

namespace TimelineRecorder.Ui;

internal static class UiText
{
	private sealed class UiLanguageSettings
	{
		public string Language { get; set; } = "CN";
	}

	private const string SettingsFileName = "UiLanguage.json";

	private static string? settingsPath;

	private static IPluginLog? log;

	public static UiLanguage Language { get; private set; }

	public static void Load(string configDirectory, IPluginLog pluginLog)
	{
		log = pluginLog;
		settingsPath = Path.Combine(configDirectory, "UiLanguage.json");
		try
		{
			string? code = File.Exists(settingsPath)
				? JsonSerializer.Deserialize<UiLanguageSettings>(File.ReadAllText(settingsPath))?.Language
				: null;
			Language = code?.ToUpperInvariant() switch
			{
				"EN" => UiLanguage.En,
				"JP" => UiLanguage.Jp,
				_ => UiLanguage.Cn
			};
		}
		catch (Exception exception)
		{
			log?.Warning(exception, "TimelineRecorder UI language settings load failed.");
			Language = UiLanguage.Cn;
		}
	}

	public static string T(string cn, string en, string? jp = null) => Language switch
	{
		UiLanguage.Jp => jp ?? en,
		UiLanguage.En => en,
		_ => cn
	};

	private static string LanguageCode => Language switch
	{
		UiLanguage.Jp => "JP",
		UiLanguage.En => "EN",
		_ => "CN"
	};

	public static string Hidden(string visible, string id)
	{
		return visible + "##" + id;
	}

	public static void DrawLanguageSwitcher()
	{
		ImGui.AlignTextToFramePadding();
		ImGui.TextUnformatted(T("语言", "Language", "言語"));
		ImGui.SameLine();
		if (ImGui.RadioButton("CN##timeline_language_cn", Language == UiLanguage.Cn))
		{
			SetLanguage(UiLanguage.Cn);
		}
		ImGui.SameLine();
		if (ImGui.RadioButton("EN##timeline_language_en", Language == UiLanguage.En))
		{
			SetLanguage(UiLanguage.En);
		}
		ImGui.SameLine();
		if (ImGui.RadioButton("JP##timeline_language_jp", Language == UiLanguage.Jp))
			SetLanguage(UiLanguage.Jp);
	}

	public static void DrawCompactLanguageSwitcher(string id)
	{
		ImGui.SetNextItemWidth(58f);
		if (ImGui.BeginCombo("##timeline_language_" + id, LanguageCode))
		{
			if (ImGui.Selectable("CN", Language == UiLanguage.Cn))
			{
				SetLanguage(UiLanguage.Cn);
			}
			if (ImGui.Selectable("EN", Language == UiLanguage.En))
			{
				SetLanguage(UiLanguage.En);
			}
			if (ImGui.Selectable("JP", Language == UiLanguage.Jp)) SetLanguage(UiLanguage.Jp);
			ImGui.EndCombo();
		}
	}

	private static void SetLanguage(UiLanguage language)
	{
		if (Language != language)
		{
			Language = language;
			Save();
		}
	}

	private static void Save()
	{
		if (settingsPath == null)
		{
			return;
		}
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(settingsPath) ?? ".");
			UiLanguageSettings value = new UiLanguageSettings
			{
				Language = LanguageCode
			};
			File.WriteAllText(settingsPath, JsonSerializer.Serialize(value, new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
		catch (Exception exception)
		{
			log?.Warning(exception, "TimelineRecorder UI language settings save failed.");
		}
	}
}
