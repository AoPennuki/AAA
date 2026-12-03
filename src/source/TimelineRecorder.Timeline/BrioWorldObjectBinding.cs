using System;
using System.Numerics;

namespace TimelineRecorder.Timeline;

public sealed class BrioWorldObjectBinding
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public string Name { get; set; } = string.Empty;

	public string ObjectType { get; set; } = string.Empty;

	public string AssetPath { get; set; } = string.Empty;

	public Vector3 Position { get; set; }

	public Quaternion Rotation { get; set; } = Quaternion.Identity;

	public Vector3 Scale { get; set; } = Vector3.One;
}
