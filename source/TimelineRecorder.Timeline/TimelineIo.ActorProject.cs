using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimelineRecorder.Timeline;

public static partial class TimelineIo
{
	private static readonly TimelineJsonContext ActorProjectReader = new(new JsonSerializerOptions(TimelineJsonContext.Default.Options)
	{
		Converters = { new BoneKeyStreamConverter() }
	});

	// Buffer one complete key before decoding nested optional P/R/S. A key can span several stream reads.
	private sealed class BoneKeyStreamConverter : JsonConverter<ActorBoneKeyframe>
	{
		public override ActorBoneKeyframe Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
			JsonSerializer.Deserialize(ref reader, TimelineJsonContext.Default.ActorBoneKeyframe)
			?? throw new JsonException("Missing actor bone keyframe.");

		public override void Write(Utf8JsonWriter writer, ActorBoneKeyframe key, JsonSerializerOptions options) =>
			JsonSerializer.Serialize(writer, key, TimelineJsonContext.Default.ActorBoneKeyframe);
	}

	public static void SaveActorProject(string path, ActorProjectFile project)
	{
		NormalizeActorProject(project);
		SaveJsonAtomically(path, project, TimelineJsonContext.Default.ActorProjectFile);
	}

	internal static void SaveActorProject(Stream destination, ActorProjectFile project)
	{
		NormalizeActorProject(project);
		JsonSerializer.Serialize(destination, project, TimelineJsonContext.Default.ActorProjectFile);
	}

	public static ActorProjectFile LoadActorProject(string path)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
			64 * 1024, FileOptions.SequentialScan);
		return ReadActorProject(stream, null);
	}

	internal static ActorProjectFile LoadActorProject(Stream stream, out string sha256)
	{
		using var hash = SHA256.Create();
		var project = ReadActorProject(stream, hash);
		sha256 = Convert.ToHexString(hash.Hash!);
		return project;
	}

	private static ActorProjectFile ReadActorProject(Stream stream, HashAlgorithm hash)
	{
		ValidateActorProjectShape(stream);
		stream.Position = 0;
		using var checkedInput = hash == null ? null : new CryptoStream(stream, hash, CryptoStreamMode.Read, leaveOpen: true);
		var project = JsonSerializer.Deserialize(checkedInput ?? stream, ActorProjectReader.ActorProjectFile)
			?? throw new InvalidDataException("Empty actor project.");
		checkedInput?.CopyTo(Stream.Null);
		NormalizeActorProject(project);
		return project;
	}

	private static void ValidateActorProjectShape(Stream stream)
	{
		byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
		int buffered = 0;
		string? rootProperty = null;
		bool formatValid = false;
		bool actorObject = false;
		bool actorObjectSeen = false;
		bool hasRootTimeline = false;
		bool hasAnimationTimeline = false;
		var state = new JsonReaderState();
		try
		{
			while (true)
			{
				int read = stream.Read(buffer, buffered, buffer.Length - buffered);
				bool finalBlock = read == 0;
				buffered += read;
				var reader = new Utf8JsonReader(buffer.AsSpan(0, buffered), finalBlock, state);
				while (reader.Read())
				{
					if (reader.TokenType == JsonTokenType.PropertyName)
					{
						if (reader.CurrentDepth == 1)
						{
							rootProperty = reader.GetString();
							continue;
						}
						if (actorObject && reader.CurrentDepth == 2)
						{
							string? actorProperty = reader.GetString();
							hasRootTimeline = actorProperty == "RootTimeline" || hasRootTimeline;
							hasAnimationTimeline = actorProperty == "AnimationTimeline" || hasAnimationTimeline;
						}
						continue;
					}

					if (reader.CurrentDepth == 1 && rootProperty == "Format")
					{
						formatValid = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("AAA.ActorProject"u8);
					}
					else if (reader.CurrentDepth == 1 && rootProperty == "Actor")
					{
						actorObject = reader.TokenType == JsonTokenType.StartObject;
						actorObjectSeen = actorObject;
						hasRootTimeline = false;
						hasAnimationTimeline = false;
					}
					else if (actorObject && reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.EndObject)
					{
						actorObject = false;
					}

					if (formatValid && actorObjectSeen && hasRootTimeline && hasAnimationTimeline) return;
				}

				int consumed = checked((int)reader.BytesConsumed);
				state = reader.CurrentState;
				if (consumed > 0)
				{
					buffer.AsSpan(consumed, buffered - consumed).CopyTo(buffer);
					buffered -= consumed;
				}
				if (finalBlock) break;
				if (buffered == buffer.Length)
				{
					if (buffer.Length >= 16 * 1024 * 1024)
						throw new InvalidDataException("Actor project contains an oversized JSON token.");
					byte[] larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
					buffer.AsSpan(0, buffered).CopyTo(larger);
					ArrayPool<byte>.Shared.Return(buffer);
					buffer = larger;
				}
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}

		throw new InvalidDataException("请选择完整角色工程（.gaactor），不是相机、场景或单独动画文件。");
	}

	private static void NormalizeActorProject(ActorProjectFile project)
	{
		if (project.Format != "AAA.ActorProject" || project.Version != 1 || project.Actor == null
			|| project.Actor.RootTimeline == null || project.Actor.AnimationTimeline == null)
			throw new InvalidDataException("Unsupported or incomplete actor project.");
		if (!float.IsFinite(project.Actor.LoopDuration) || project.Actor.LoopDuration < 0) throw new InvalidDataException("Invalid actor loop duration.");
		project.Actor.SavedBindingMetadata ??= new();
		project.GazeTargets ??= new();
		NormalizeActor(project.Actor.RootTimeline);
		NormalizeActorAnimation(project.Actor.AnimationTimeline);
		project.Actor.RootTimeline.Duration = TimelineMath.ActorDuration(project.Actor.RootTimeline);
		project.Actor.AnimationTimeline.Duration = TimelineMath.ActorAnimationDuration(project.Actor.AnimationTimeline);
	}
}
