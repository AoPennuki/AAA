namespace TimelineRecorder.Timeline;

public sealed class ActorBinding
{
	public ActorBindingSource Source { get; set; }

	public string Name { get; set; } = string.Empty;

	public string ObjectKind { get; set; } = string.Empty;

	public ulong GameObjectId { get; set; }

	public uint EntityId { get; set; }

	public uint DataId { get; set; }

	public ushort ObjectIndex { get; set; }
	internal nint NativeAddress { get; set; }
	internal long LocalEntityGeneration { get; set; }
}

public readonly record struct ActorBindingIdentity(ActorBindingSource Source, ushort ObjectIndex, ulong GameObjectId,
	uint EntityId, uint DataId, string Name, string ObjectKind)
{
	public static ActorBindingIdentity From(ActorBinding actor) => new(actor.Source, actor.ObjectIndex,
		actor.GameObjectId, actor.EntityId, actor.DataId, actor.Name, actor.ObjectKind);
}
