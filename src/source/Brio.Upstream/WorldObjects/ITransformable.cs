using System;
namespace Brio.Core;
public interface ITransformable
{
    public bool TransformOverride { get; }
    public bool IsTransformFrozen { get; set; }

    public Transform Transform { get; set; }
    public Transform OriginalTransform { get; set; }

    public void Snapshot();
    public void SetTransform(Transform state);
}

