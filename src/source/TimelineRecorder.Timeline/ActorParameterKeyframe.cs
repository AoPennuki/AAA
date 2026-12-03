using System;
using System.Numerics;

namespace TimelineRecorder.Timeline;

public enum ActorParameterChannel { Wetness, Opacity, Size, MainHandSize, OffHandSize }

public sealed class ActorParameterKeyframe
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");
	public float Time { get; set; }
	public ActorParameterChannel Channel { get; set; }
	// Wetness: weather/swimming/depth. Opacity and Size: X scalar.
	// Hand props: native model XYZ scale. No skeleton or bone data.
	public Vector3 Value { get; set; }
	public KeyframeInterpolationMode Interpolation { get; set; }
	public ActorParameterKeyframe Clone() => new() { Id = Id, Time = Time, Channel = Channel, Value = Value, Interpolation = Interpolation };
}
