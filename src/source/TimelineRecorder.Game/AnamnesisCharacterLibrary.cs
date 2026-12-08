using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Anamnesis.Files;
using Brio.Files;
using Brio.Files.Converters;
using Brio.Game.Actor.Appearance;

namespace TimelineRecorder.Game;
public sealed class AnamnesisCharacterDocument
{
	public string Path { get; init; } = "";
	public AnamnesisCharaFile Character { get; init; } = new();
	public HashSet<string> PresentProperties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
	public ActorAppearance Appearance => Character;
	public SaveModes Sections { get; init; } = SaveModes.All;

	// Original ANA CharacterFile.Apply extended-field section rules, using
	// Brio's ModelShaderOverride field mapping. Missing colors stay untouched.
	public ModelShaderOverride ShaderOverride => new()
	{
		SkinColor=Sections.HasFlag(SaveModes.AppearanceBody)?Character.SkinColor:null,
		MuscleTone=Sections.HasFlag(SaveModes.AppearanceBody)&&PresentProperties.Contains("MuscleTone")?Character.MuscleTone:null,
		HairColor=Sections.HasFlag(SaveModes.AppearanceHair)?Character.HairColor:null,
		HairHighlight=Sections.HasFlag(SaveModes.AppearanceHair)?Character.HairHighlight:null,
		LeftEyeColor=Sections.HasFlag(SaveModes.AppearanceFace)?Character.LeftEyeColor:null,
		RightEyeColor=Sections.HasFlag(SaveModes.AppearanceFace)?Character.RightEyeColor:null,
		MouthColor=Sections.HasFlag(SaveModes.AppearanceFace)?Character.MouthColor:null,
		FeatureColor=Sections.HasFlag(SaveModes.AppearanceFace)?Character.LimbalRingColor:null
	};

	// Original Anamnesis CharacterFile.Apply section and nullable-field rules,
	// with Brio's file-to-native mapping supplying the actual values.
	public unsafe ActorAppearance MergeInto(ActorAppearance current, AppearanceImportOptions options)
	{
		var source=Appearance;
		bool Has(string name)=>PresentProperties.Contains(name);
		bool Section(SaveModes section)=>Sections.HasFlag(section);
		if(options.HasFlag(AppearanceImportOptions.Customize))
		{
			if((Sections&SaveModes.Appearance)!=0&&Has("ModelType"))current.ModelCharaId=source.ModelCharaId;
			string[] names={"Race","Gender","Age","Height","Tribe","Head","Hair","EnableHighlights","Skintone","REyeColor","HairTone","Highlights","FacialFeatures","LimbalEyes","Eyebrows","LEyeColor","Eyes","Nose","Jaw","Mouth","LipsToneFurPattern","EarMuscleTailSize","TailEarsType","Bust","FacePaint","FacePaintColor"};
			for(int i=0;i<ActorCustomize.Count;i++)
			{
				bool include=i switch
				{
					0 or 1 or 2 or 4 => Section(SaveModes.AppearanceFace)||Section(SaveModes.AppearanceBody),
					6 or 7 or 10 or 11 => Section(SaveModes.AppearanceHair),
					3 or 8 or 21 or 22 or 23 => Section(SaveModes.AppearanceBody),
					_ => Section(SaveModes.AppearanceFace)
				};
				if(include&&Has(names[i]))current.Customize.Data[i]=source.Customize.Data[i];
			}
		}
		if(options.HasFlag(AppearanceImportOptions.Equipment))
		{
			if(Section(SaveModes.EquipmentGear))
			{
				if(Has("HeadGear"))current.Equipment.Head=source.Equipment.Head;
				if(Has("Body"))current.Equipment.Top=source.Equipment.Top;
				if(Has("Hands"))current.Equipment.Arms=source.Equipment.Arms;
				if(Has("Legs"))current.Equipment.Legs=source.Equipment.Legs;
				if(Has("Feet"))current.Equipment.Feet=source.Equipment.Feet;
				if(Has("Glasses"))current.Facewear=source.Facewear;
			}
			if(Section(SaveModes.EquipmentAccessories))
			{
				if(Has("Ears"))current.Equipment.Ear=source.Equipment.Ear;
				if(Has("Neck"))current.Equipment.Neck=source.Equipment.Neck;
				if(Has("Wrists"))current.Equipment.Wrist=source.Equipment.Wrist;
				if(Has("LeftRing"))current.Equipment.LFinger=source.Equipment.LFinger;
				if(Has("RightRing"))current.Equipment.RFinger=source.Equipment.RFinger;
			}
		}
		if(options.HasFlag(AppearanceImportOptions.Weapon)&&Section(SaveModes.EquipmentWeapons))
		{
			if(Has("MainHand"))current.Weapons.MainHand=source.Weapons.MainHand;
			if(Has("OffHand"))current.Weapons.OffHand=source.Weapons.OffHand;
		}
		if(options.HasFlag(AppearanceImportOptions.ExtendedAppearance)&&Section(SaveModes.AppearanceExtended)&&Has("Transparency"))current.ExtendedAppearance.Transparency=source.ExtendedAppearance.Transparency;
		return current;
	}
}
public sealed class AnamnesisCharacterLibrary
{
	public string DirectoryPath { get; }
	public AnamnesisCharacterLibrary(string? path = null)
	{
		// The requested library is the profile's physical Documents directory.
		// Windows can redirect MyDocuments elsewhere while this library still exists.
		string requested=System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Documents","Anamnesis","Characters");
		DirectoryPath=path??(Directory.Exists(requested)?requested:System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"Anamnesis","Characters"));
	}
	private static readonly JsonSerializerOptions Options = new()
	{
		PropertyNameCaseInsensitive=true,ReadCommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true,
		Converters={new JsonStringEnumConverter(),new Vector2Converter(),new Vector3Converter(),new Vector4Converter()}
	};
	public IReadOnlyList<string> EnumerateFiles() => !Directory.Exists(DirectoryPath) ? Array.Empty<string>() : Directory.EnumerateFiles(DirectoryPath,"*.chara",SearchOption.AllDirectories).OrderBy(p=>p,StringComparer.OrdinalIgnoreCase).ToArray();
	public void Write(string path,AnamnesisCharaFile file,ModelShaderOverride? shaders=null)
	{
		// Same shader export assignments and enum/vector JSON converters as Brio.
		if(shaders is { } material)
		{
			file.SkinColor=material.SkinColor;file.LeftEyeColor=material.LeftEyeColor;file.RightEyeColor=material.RightEyeColor;
			file.HairColor=material.HairColor;file.HairHighlight=material.HairHighlight;file.MouthColor=material.MouthColor;
			if(material.MuscleTone is { } tone)file.MuscleTone=tone;file.LimbalRingColor=material.FeatureColor;
		}
		var options=new JsonSerializerOptions(Options){WriteIndented=true,DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull};
		var root=JsonSerializer.SerializeToNode(file,options)!.AsObject();
		root.Remove(nameof(AnamnesisCharaFile.IsExtendedAppearanceValid));
		if(shaders==null)root.Remove(nameof(AnamnesisCharaFile.MuscleTone));
		root["SaveMode"]="All";
		string output=System.IO.Path.GetFullPath(path);
		Directory.CreateDirectory(System.IO.Path.GetDirectoryName(output)!);
		string temporary=output+"."+Guid.NewGuid().ToString("N")+".tmp";
		try
		{
			File.WriteAllText(temporary,root.ToJsonString(options));
			_ = Read(temporary); // Validate before replacing an existing preset.
			if(File.Exists(output))File.Copy(output,output+".bak",true);
			File.Move(temporary,output,true);
		}
		finally{if(File.Exists(temporary))File.Delete(temporary);}
	}
	public AnamnesisCharacterDocument Read(string path)
	{
		string json=File.ReadAllText(path);
		var root=JsonNode.Parse(json,documentOptions:new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip}) as JsonObject ?? throw new InvalidDataException("请选择 Anamnesis .chara 外观存档。");
		foreach(string name in root.Where(p=>p.Value==null).Select(p=>p.Key).ToArray())root.Remove(name);
		var properties=root.Select(p=>p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
		if(!properties.Overlaps(new[]{"ModelType","Race","HeadGear","Body","MainHand","Hair","Head","SkinColor","HairColor","HairHighlight","MouthColor","LeftEyeColor","RightEyeColor","LimbalRingColor","MuscleTone"}))throw new InvalidDataException("请选择 Anamnesis .chara 外观存档。");
		SaveModes sections=SaveModes.All;
		if(root.TryGetPropertyValue("SaveMode",out var mode)&&mode!=null)
		{
			string value=mode is JsonValue v&&v.TryGetValue<string>(out var text)?text:mode.ToJsonString();
			if(!Enum.TryParse(value,true,out sections))throw new InvalidDataException("无法读取 Anamnesis SaveMode。");
		}
		var file=root.Deserialize<AnamnesisCharaFile>(Options) ?? throw new InvalidDataException("Empty .chara file.");
		if(file.ModelType>int.MaxValue)throw new InvalidDataException("ModelType 超出客户端模型范围。");
		var result=new AnamnesisCharacterDocument{Path=System.IO.Path.GetFullPath(path),Character=file,PresentProperties=properties,Sections=sections};
		if(!ShaderParameters.IsValid(result.ShaderOverride))throw new InvalidDataException("Invalid material color parameter.");
		return result;
	}
}
