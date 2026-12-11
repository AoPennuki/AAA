using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace TimelineRecorder.Timeline;

public static class TimelineMath
{
	public static bool HasActorAnimationContent(ActorAnimationTimeline timeline) =>
		timeline.Keyframes.Count > 0 || timeline.LipKeyframes.Count > 0 || timeline.GazeKeyframes.Count > 0
		|| timeline.NativeEyeKeyframes.Count > 0 || timeline.VfxEvents.Count > 0 || timeline.ParameterKeyframes.Count > 0 || timeline.RaceKeyframes.Count > 0 || timeline.BoneTracks.Exists(track => track.Keyframes.Count > 0);

	public static float CameraDuration(CameraTimeline timeline)
	{
		float val;
		if (timeline.Keyframes.Count != 0)
		{
			List<CameraKeyframe> keyframes = timeline.Keyframes;
			val = keyframes[keyframes.Count - 1].Time;
		}
		else
		{
			val = 0f;
		}
		float val2;
		if (timeline.LensKeyframes.Count != 0)
		{
			List<CameraLensKeyframe> lensKeyframes = timeline.LensKeyframes;
			val2 = lensKeyframes[lensKeyframes.Count - 1].Time;
		}
		else
		{
			val2 = 0f;
		}
		float val3 = Math.Max(val, val2);
		float val4;
		if (timeline.FovKeyframes.Count != 0)
		{
			List<CameraLensKeyframe> fovKeyframes = timeline.FovKeyframes;
			val4 = fovKeyframes[fovKeyframes.Count - 1].Time;
		}
		else
		{
			val4 = 0f;
		}
		float val5;
		if (timeline.DistanceKeyframes.Count != 0)
		{
			List<CameraLensKeyframe> distanceKeyframes = timeline.DistanceKeyframes;
			val5 = distanceKeyframes[distanceKeyframes.Count - 1].Time;
		}
		else
		{
			val5 = 0f;
		}
		return Math.Max(val2: (timeline.DofKeyframes.Count == 0) ? 0f : timeline.DofKeyframes[timeline.DofKeyframes.Count - 1].Time, val1: Math.Max(val3, Math.Max(val4, val5)));
	}

	public static float ActorDuration(ActorTimeline timeline)
	{
		if (timeline.Keyframes.Count != 0)
		{
			List<ActorRootKeyframe> keyframes = timeline.Keyframes;
			return keyframes[keyframes.Count - 1].Time;
		}
		return 0f;
	}

	internal static float ActorBoneDuration(ActorAnimationTimeline timeline, ISet<string> muted = null)
	{
		float duration = 0;
		foreach (var track in timeline.BoneTracks)
			if (track.Keyframes.Count != 0 && (muted == null || ActorBoneLanes.Enabled(muted, ActorBoneLanes.For(track))))
				duration = Math.Max(duration, track.Keyframes[^1].Time);
		return duration;
	}

	public static float ActorAnimationDuration(ActorAnimationTimeline timeline)
	{
		float val;
		if (timeline.Keyframes.Count != 0)
		{
			List<ActorAnimationKeyframe> keyframes = timeline.Keyframes;
			val = keyframes[keyframes.Count - 1].Time;
		}
		else
		{
			val = 0f;
		}
		float val2;
		if (timeline.LipKeyframes.Count != 0)
		{
			List<ActorLipKeyframe> lipKeyframes = timeline.LipKeyframes;
			val2 = lipKeyframes[lipKeyframes.Count - 1].Time;
		}
		else
		{
			val2 = 0f;
		}
		float val3;
		if (timeline.GazeKeyframes.Count != 0)
		{
			List<ActorGazeKeyframe> gazeKeyframes = timeline.GazeKeyframes;
			val3 = gazeKeyframes[gazeKeyframes.Count - 1].Time;
		}
		else
		{
			val3 = 0f;
		}
		float val5 = ((timeline.VfxEvents.Count == 0) ? 0f : timeline.VfxEvents[timeline.VfxEvents.Count - 1].Time);
		float previous = Math.Max(timeline.RaceKeyframes.Count == 0 ? 0 : timeline.RaceKeyframes[^1].Time,
			Math.Max(timeline.ParameterKeyframes.Count == 0 ? 0 : timeline.ParameterKeyframes[^1].Time,
				Math.Max(Math.Max(Math.Max(val, val2), Math.Max(val3, val5)), timeline.NativeEyeKeyframes.Count == 0 ? 0f : timeline.NativeEyeKeyframes[^1].Time)));
		float renderedTakeEnd = timeline.RenderedBoneTakes.Count == 0 ? 0f : timeline.RenderedBoneTakes.Max(static take => take.EndTime);
		return Math.Max(Math.Max(previous, ActorBoneDuration(timeline)), renderedTakeEnd);
	}

	public static bool SampleCameraDof(CameraTimeline timeline, float time, out CameraDofKeyframe sample)
	{
		sample = new CameraDofKeyframe
		{
			Time = time
		};
		if (timeline.DofKeyframes.Count == 0)
		{
			return false;
		}
		if (timeline.DofKeyframes.Count == 1 || time <= timeline.DofKeyframes[0].Time)
		{
			sample = Clone(timeline.DofKeyframes[0]);
			sample.Time = time;
			return true;
		}
		CameraDofKeyframe cameraDofKeyframe = timeline.DofKeyframes[timeline.DofKeyframes.Count - 1];
		if (time >= cameraDofKeyframe.Time)
		{
			sample = Clone(cameraDofKeyframe);
			sample.Time = time;
			return true;
		}
		for (int i = 1; i < timeline.DofKeyframes.Count; i++)
		{
			CameraDofKeyframe cameraDofKeyframe2 = timeline.DofKeyframes[i];
			if (!(time > cameraDofKeyframe2.Time))
			{
				CameraDofKeyframe cameraDofKeyframe3 = timeline.DofKeyframes[i - 1];
				if (time == cameraDofKeyframe2.Time)
				{
					sample = Clone(cameraDofKeyframe2);
					sample.Time = time;
					return true;
				}
				if (cameraDofKeyframe2.Interpolation == KeyframeInterpolationMode.Cut)
				{
					sample = Clone(cameraDofKeyframe3);
					sample.Time = time;
					return true;
				}
				float num = Normalize(time, cameraDofKeyframe3.Time, cameraDofKeyframe2.Time);
				sample = new CameraDofKeyframe
				{
					Id = cameraDofKeyframe3.Id,
					Time = time,
					Enabled = cameraDofKeyframe3.Enabled,
					FocusDistance = cameraDofKeyframe3.FocusDistance + (cameraDofKeyframe2.FocusDistance - cameraDofKeyframe3.FocusDistance) * num,
					UpdatedRendering = cameraDofKeyframe3.UpdatedRendering,
					ManualFocus = cameraDofKeyframe3.ManualFocus,
					FocusDistanceOverride = cameraDofKeyframe3.FocusDistanceOverride,
					ReplayRecordedFocus = cameraDofKeyframe3.ReplayRecordedFocus,
					NearFocusDistance = LerpOptionalDof(cameraDofKeyframe3.NearFocusDistance, cameraDofKeyframe2.NearFocusDistance, num),
					FarFocusDistance = LerpOptionalDof(cameraDofKeyframe3.FarFocusDistance, cameraDofKeyframe2.FarFocusDistance, num),
					FarBlurDistance = LerpOptionalDof(cameraDofKeyframe3.FarBlurDistance, cameraDofKeyframe2.FarBlurDistance, num),
					NearBlurRate = LerpOptionalDof(cameraDofKeyframe3.NearBlurRate, cameraDofKeyframe2.NearBlurRate, num),
					FarBlurRate = LerpOptionalDof(cameraDofKeyframe3.FarBlurRate, cameraDofKeyframe2.FarBlurRate, num),
					EffectMaskRate = LerpOptionalDof(cameraDofKeyframe3.EffectMaskRate, cameraDofKeyframe2.EffectMaskRate, num),
					FNumber = LerpOptionalDof(cameraDofKeyframe3.FNumber, cameraDofKeyframe2.FNumber, num),
					Interpolation = cameraDofKeyframe2.Interpolation
				};
				return true;
			}
		}
		return false;
	}

	private static float? LerpOptionalDof(float? a, float? b, float t) => a.HasValue && b.HasValue ? a.Value + (b.Value - a.Value) * t : a;

	private static CameraDofKeyframe Clone(CameraDofKeyframe frame)
	{
		return new CameraDofKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Enabled = frame.Enabled,
			FocusDistance = frame.FocusDistance,
			UpdatedRendering = frame.UpdatedRendering,
			ManualFocus = frame.ManualFocus,
			FocusDistanceOverride = frame.FocusDistanceOverride,
			ReplayRecordedFocus = frame.ReplayRecordedFocus,
			NearFocusDistance = frame.NearFocusDistance,
			FarFocusDistance = frame.FarFocusDistance,
			FarBlurDistance = frame.FarBlurDistance,
			NearBlurRate = frame.NearBlurRate,
			FarBlurRate = frame.FarBlurRate,
			EffectMaskRate = frame.EffectMaskRate,
			FNumber = frame.FNumber,
			Interpolation = frame.Interpolation
		};
	}

	public static bool SampleActorGaze(ActorAnimationTimeline timeline, float time, out ActorGazePose pose)
	{
		pose = new ActorGazePose
		{
			Time = time, Channels = 0
		};
		bool flag = TrySampleGazeChannel(timeline.GazeKeyframes, ActorGazeChannel.Torso, time, out ActorGazeKeyframe frame);
		bool flag2 = TrySampleGazeChannel(timeline.GazeKeyframes, ActorGazeChannel.Head, time, out ActorGazeKeyframe frame2);
		bool flag3 = TrySampleGazeChannel(timeline.GazeKeyframes, ActorGazeChannel.Eyes, Math.Max(0f, time + Math.Max(0f, timeline.EyeLeadSeconds)), out ActorGazeKeyframe frame3);
		if (flag)
		{
			pose.Channels |= 1u;
			pose.TorsoEnabled = frame.Enabled;
			pose.TorsoTarget = frame.Target;
			pose.TorsoNativeMode = frame.NativeMode; pose.TorsoNativeTargetId = frame.NativeTargetId; pose.TorsoFollowCamera = frame.FollowCamera;
		}
		if (flag2)
		{
			pose.Channels |= 2u;
			pose.HeadEnabled = frame2.Enabled;
			pose.HeadTarget = frame2.Target;
			pose.HeadNativeMode = frame2.NativeMode; pose.HeadNativeTargetId = frame2.NativeTargetId; pose.HeadFollowCamera = frame2.FollowCamera;
		}
		if (flag3)
		{
			pose.Channels |= 4u;
			pose.EyesEnabled = frame3.Enabled;
			pose.EyesTarget = frame3.Target;
			pose.EyesNativeMode = frame3.NativeMode; pose.EyesNativeTargetId = frame3.NativeTargetId; pose.EyesFollowCamera = frame3.FollowCamera;
		}
		return flag | flag2 | flag3;
	}

	public static bool SampleNativeEye(ActorAnimationTimeline timeline, float time, out NativeEyeKeyframe sample)
	{
		sample = new(); var keys = timeline.NativeEyeKeyframes;
		if (keys.Count == 0) return false;
		var a = keys[0]; var b = a;
		for (int i = 1; i < keys.Count; i++) { b = keys[i]; if (time <= b.Time) break; a = b; }
		if (time <= keys[0].Time) a = b = keys[0];
		else if (time >= keys[^1].Time) a = b = keys[^1];
		float t = ReferenceEquals(a,b) || b.Interpolation == KeyframeInterpolationMode.Cut || b.Time <= a.Time ? 0 : Math.Clamp((time-a.Time)/(b.Time-a.Time),0,1);
		if (time >= b.Time) { a = b; t = 0; }
		float openingBlend = a.ManualOpening && b.ManualOpening ? t : 0f;
		float trackingBlend = a.Tracking && b.Tracking && a.LiveTrackingOverride == b.LiveTrackingOverride &&
			a.ManualOpening == b.ManualOpening ? t : 0f;
		sample = new NativeEyeKeyframe
		{
			Time = time, Tracking = a.Tracking, LiveTrackingOverride = a.LiveTrackingOverride,
			TrackingIntensity = trackingBlend > 0f ? LerpOptionalDof(a.TrackingIntensity, b.TrackingIntensity, trackingBlend) : a.TrackingIntensity,
			ManualOpening = a.ManualOpening,
			LeftOpening = a.LeftOpening + (b.LeftOpening - a.LeftOpening) * openingBlend,
			RightOpening = a.RightOpening + (b.RightOpening - a.RightOpening) * openingBlend
		};
		return true;
	}

	private static bool TrySampleGazeChannel(List<ActorGazeKeyframe> all, ActorGazeChannel channel, float time, out ActorGazeKeyframe frame)
	{
		ActorGazeKeyframe actorGazeKeyframe = null;
		ActorGazeKeyframe actorGazeKeyframe2 = null;
		ActorGazeKeyframe actorGazeKeyframe3 = null;
		foreach (ActorGazeKeyframe item in all)
		{
			if (item.Channel != channel)
			{
				continue;
			}
			actorGazeKeyframe3 = item;
			if (actorGazeKeyframe == null)
			{
				actorGazeKeyframe = item;
				if (time <= item.Time)
				{
					frame = Clone(item);
					frame.Time = time;
					return true;
				}
			}
			else if (actorGazeKeyframe2 == null)
			{
				if (time <= item.Time)
				{
					actorGazeKeyframe2 = item;
				}
				else
				{
					actorGazeKeyframe = item;
				}
			}
			if (actorGazeKeyframe2 != null && item.Time > time)
			{
				break;
			}
		}
		if (actorGazeKeyframe == null)
		{
			frame = new ActorGazeKeyframe
			{
				Channel = channel
			};
			return false;
		}
		if (actorGazeKeyframe2 == null || time >= actorGazeKeyframe3.Time)
		{
			frame = Clone(actorGazeKeyframe3);
			frame.Time = time;
			return true;
		}
		ActorGazeKeyframe actorGazeKeyframe4 = actorGazeKeyframe;
		ActorGazeKeyframe actorGazeKeyframe5 = actorGazeKeyframe2;
		// At an exact key time, all mode and target fields belong to that key.
		if (time >= actorGazeKeyframe5.Time)
		{
			frame = Clone(actorGazeKeyframe5);
			frame.Time = time;
			return true;
		}
		if ((actorGazeKeyframe5.Interpolation == KeyframeInterpolationMode.Cut || !actorGazeKeyframe4.Enabled || !actorGazeKeyframe5.Enabled || actorGazeKeyframe4.NativeMode != actorGazeKeyframe5.NativeMode || actorGazeKeyframe4.FollowCamera != actorGazeKeyframe5.FollowCamera || actorGazeKeyframe4.NativeMode == 1 || actorGazeKeyframe5.NativeMode == 1) && time < actorGazeKeyframe5.Time)
		{
			frame = Clone(actorGazeKeyframe4);
			frame.Time = time;
			return true;
		}
		if (actorGazeKeyframe5.Interpolation == KeyframeInterpolationMode.Cut || !actorGazeKeyframe4.Enabled || !actorGazeKeyframe5.Enabled)
		{
			frame = Clone(actorGazeKeyframe5);
			frame.Time = time;
			return true;
		}
		float amount = Normalize(time, actorGazeKeyframe4.Time, actorGazeKeyframe5.Time);
		frame = new ActorGazeKeyframe
		{
			Time = time,
			Channel = channel,
			Enabled = true,
			Target = Vector3.Lerp(actorGazeKeyframe4.Target, actorGazeKeyframe5.Target, amount),
			NativeMode = actorGazeKeyframe4.NativeMode, NativeTargetId = actorGazeKeyframe4.NativeTargetId, TargetActorSlot = actorGazeKeyframe4.TargetActorSlot, FollowCamera = actorGazeKeyframe4.FollowCamera,
			Interpolation = actorGazeKeyframe5.Interpolation
		};
		return true;
	}

	private static ActorGazeKeyframe Clone(ActorGazeKeyframe frame)
	{
		return new ActorGazeKeyframe
		{
			Id = frame.Id,
			Time = frame.Time,
			Channel = frame.Channel,
			Enabled = frame.Enabled,
			Target = frame.Target,
			NativeMode = frame.NativeMode, NativeTargetId = frame.NativeTargetId, TargetActorSlot = frame.TargetActorSlot, FollowCamera = frame.FollowCamera,
			Interpolation = frame.Interpolation
		};
	}



	public static CameraKeyframe Sample(CameraTimeline timeline, float time)
	{
		var frame = SampleCameraMotion(timeline, time);
		ApplyLens(timeline, frame, time);
		return frame;
	}

	internal static CameraKeyframe SampleCameraMotion(CameraTimeline timeline, float time)
	{
		CameraKeyframe cameraKeyframe;
		if (timeline.Keyframes.Count == 0)
		{
			cameraKeyframe = new CameraKeyframe
			{
				Time = time
			};
			return cameraKeyframe;
		}
		if (timeline.Keyframes.Count == 1 || time <= timeline.Keyframes[0].Time)
		{
			cameraKeyframe = Clone(timeline.Keyframes[0]);
			return cameraKeyframe;
		}
		List<CameraKeyframe> keyframes = timeline.Keyframes;
		if (time >= keyframes[keyframes.Count - 1].Time)
		{
			List<CameraKeyframe> keyframes2 = timeline.Keyframes;
			cameraKeyframe = Clone(keyframes2[keyframes2.Count - 1]);
			return cameraKeyframe;
		}
		int endIndex = FindIntervalEnd(keyframes, time);
		var cameraKeyframe2 = keyframes[endIndex - 1];
		var cameraKeyframe3 = keyframes[endIndex];
		// A key keeps its own follow target, even when the incoming segment cannot interpolate that target.
		if (time == cameraKeyframe3.Time) return Clone(cameraKeyframe3);
		if (cameraKeyframe3.Kind == CameraKeyframeKind.Cut || cameraKeyframe3.Interpolation == KeyframeInterpolationMode.Cut)
		{
			cameraKeyframe = Clone(cameraKeyframe2);
			return cameraKeyframe;
		}
		float num = Normalize(time, cameraKeyframe2.Time, cameraKeyframe3.Time);
		var retained = cameraKeyframe3.TrimmedIncomingCurve;
		if (retained is { } trim)
		{
			num *= trim.Fraction;
			cameraKeyframe3 = trim.SampleEndpoint(cameraKeyframe3);
		}
		bool flag = CanInterpolateActorFollow(cameraKeyframe2, cameraKeyframe3);
		CameraKeyframe cameraKeyframe4;
		switch (cameraKeyframe3.Kind)
		{
		case CameraKeyframeKind.OrbitLeft:
		case CameraKeyframeKind.OrbitRight:
		case CameraKeyframeKind.OrbitUp:
		case CameraKeyframeKind.OrbitDown:
			cameraKeyframe4 = SampleCameraOrbit(cameraKeyframe2, cameraKeyframe3, time, num, flag);
			break;
		default:
			cameraKeyframe4 = new CameraKeyframe
			{
				Time = time,
				Kind = cameraKeyframe3.Kind,
				Interpolation = cameraKeyframe3.Interpolation,
				Position = Vector3.Lerp(cameraKeyframe2.Position, cameraKeyframe3.Position, num),
				LookAt = Vector3.Lerp(cameraKeyframe2.LookAt, cameraKeyframe3.LookAt, num),
				HorizontalRotation = LerpAngle(cameraKeyframe2.HorizontalRotation, cameraKeyframe3.HorizontalRotation, num),
				VerticalRotation = LerpAngle(cameraKeyframe2.VerticalRotation, cameraKeyframe3.VerticalRotation, num),
				Roll = LerpAngle(cameraKeyframe2.Roll, cameraKeyframe3.Roll, num),
				Fov = Lerp(cameraKeyframe2.Fov, cameraKeyframe3.Fov, num),
				Distance = Lerp(cameraKeyframe2.Distance, cameraKeyframe3.Distance, num),
				FollowActorRoot = flag,
				FollowActorBinding = (flag ? CloneBinding(cameraKeyframe3.FollowActorBinding) : null),
				FollowRootPosition = (flag ? Vector3.Lerp(cameraKeyframe2.FollowRootPosition, cameraKeyframe3.FollowRootPosition, num) : default(Vector3))
			};
			break;
		}
		var tangents = retained?.Tangents;
		if (tangents == null && IsCameraCurve(keyframes[endIndex]) &&
			(SameCameraFollowSpace(cameraKeyframe2, cameraKeyframe3) ||
				cameraKeyframe3.IncomingTangents is { PreserveAcrossFollowBoundary: true }))
			tangents = ReadCameraCurveTangents(keyframes, endIndex);
		if (tangents is { } curve)
		{
			cameraKeyframe4.Position = EvaluateCurve(cameraKeyframe2.Position, cameraKeyframe3.Position, curve.PositionEntry, curve.PositionExit, num);
			cameraKeyframe4.LookAt = EvaluateCurve(cameraKeyframe2.LookAt, cameraKeyframe3.LookAt, curve.LookAtEntry, curve.LookAtExit, num);
			var aim = cameraKeyframe4.LookAt - cameraKeyframe4.Position;
			if (aim.LengthSquared() > 1e-8f)
			{
				aim = Vector3.Normalize(aim);
				cameraKeyframe4.HorizontalRotation = MathF.Atan2(-aim.X, -aim.Z);
				cameraKeyframe4.VerticalRotation = MathF.Asin(Math.Clamp(aim.Y, -1f, 1f));
			}
		}
		if (cameraKeyframe3.Kind == CameraKeyframeKind.Recorded)
			InterpolateRecordedCameraAim(cameraKeyframe2, cameraKeyframe3, num, cameraKeyframe4);
		ApplyCameraArcOffset(cameraKeyframe2, cameraKeyframe3, num, cameraKeyframe4);
		if (keyframes[endIndex].IncomingOrbit is { } orbit)
		{
			var raw = SampleCameraOrbitSlice(orbit, Lerp(orbit.From, orbit.To, num));
			cameraKeyframe4.Position = raw.Position + Vector3.Lerp(cameraKeyframe2.Position - orbit.ReferenceStart.Position,
				cameraKeyframe3.Position - orbit.ReferenceEnd.Position, num);
			cameraKeyframe4.LookAt = raw.LookAt + Vector3.Lerp(cameraKeyframe2.LookAt - orbit.ReferenceStart.LookAt,
				cameraKeyframe3.LookAt - orbit.ReferenceEnd.LookAt, num);
			UpdateCameraSampleAim(cameraKeyframe4);
		}
		cameraKeyframe = cameraKeyframe4;
		return cameraKeyframe;
	}

	private static void InterpolateRecordedCameraAim(CameraKeyframe start, CameraKeyframe end, float t, CameraKeyframe sample)
	{
		var from = start.LookAt - start.Position;
		var to = end.LookAt - end.Position;
		float fromLength = from.Length();
		float toLength = to.Length();
		if (!(fromLength > 1e-5f) || !(toLength > 1e-5f) ||
			!float.IsFinite(fromLength) || !float.IsFinite(toLength)) return;
		from /= fromLength;
		to /= toLength;
		float yaw = LerpAngle(Yaw(from, start.HorizontalRotation), Yaw(to, end.HorizontalRotation), t);
		float pitch = Lerp(MathF.Asin(Math.Clamp(from.Y, -1f, 1f)), MathF.Asin(Math.Clamp(to.Y, -1f, 1f)), t);
		float horizontal = MathF.Cos(pitch);
		var forward = new Vector3(-MathF.Sin(yaw) * horizontal, MathF.Sin(pitch), -MathF.Cos(yaw) * horizontal);
		sample.HorizontalRotation = yaw;
		sample.VerticalRotation = pitch;
		sample.LookAt = sample.Position + forward * Lerp(fromLength, toLength, t);

		static float Yaw(Vector3 direction, float fallback) => direction.X * direction.X + direction.Z * direction.Z > 1e-10f
			? MathF.Atan2(-direction.X, -direction.Z) : fallback;
	}

	internal static CameraKeyframe SampleCameraRecordingBoundary(CameraTimeline timeline, float time)
	{
		var sample = SampleCameraMotion(timeline, time);
		sample.Time = time;
		sample.Kind = CameraKeyframeKind.Smooth;
		sample.Interpolation = KeyframeInterpolationMode.Smooth;
		sample.ArcOffsetHorizontal = sample.ArcOffsetVertical = 0;
		sample.TrimmedIncomingCurve = null;
		sample.IncomingTangents = null;
		sample.IncomingOrbit = null;
		if (time <= timeline.Keyframes[0].Time || time >= timeline.Keyframes[^1].Time) return sample;

		var keys = timeline.Keyframes;
		int endIndex = FindIntervalEnd(keys, time);
		var end = keys[endIndex];
		if (end.Kind == CameraKeyframeKind.Cut || end.Interpolation == KeyframeInterpolationMode.Cut) return sample;
		float fraction = Normalize(time, keys[endIndex - 1].Time, end.Time);
		if (fraction <= 0) return sample;
		if (end.IncomingOrbit is { } orbit)
		{
			float split = Lerp(orbit.From, orbit.To, fraction);
			if (split > orbit.From)
				sample.IncomingOrbit = orbit with { To = split, ReferenceEnd = SampleCameraOrbitSlice(orbit, split) };
		}
		else if (end.TrimmedIncomingCurve is { } trimmed)
			sample.TrimmedIncomingCurve = trimmed with { Fraction = trimmed.Fraction * fraction };
		else if (FreezeCameraIncomingTangents(keys, endIndex) is { } tangents)
			sample.TrimmedIncomingCurve = RetainCameraCurve(end, fraction, tangents);
		else if (end.ArcOffsetHorizontal != 0 || end.ArcOffsetVertical != 0 ||
			 end.Kind is CameraKeyframeKind.OrbitLeft or CameraKeyframeKind.OrbitRight or CameraKeyframeKind.OrbitUp or CameraKeyframeKind.OrbitDown)
			sample.TrimmedIncomingCurve = new(fraction, end.Kind, end.Position, end.LookAt,
				end.HorizontalRotation, end.VerticalRotation, end.Fov, end.Distance,
				end.ArcOffsetHorizontal, end.ArcOffsetVertical, end.FollowRootPosition) { Roll = end.Roll };
		return sample;
	}

	internal static (CameraOrbitSlice Left, CameraOrbitSlice Right)? SplitCameraOrbit(
		CameraKeyframe start, CameraKeyframe boundary, float time)
	{
		var orbit = boundary.IncomingOrbit;
		if (orbit == null)
		{
			var trim = boundary.TrimmedIncomingCurve;
			var end = trim?.SampleEndpoint(boundary) ?? boundary;
			if (!IsCameraOrbit(end.Kind)) return null;
			orbit = new(end.Kind, OrbitAnchor(start), OrbitAnchor(end), end.ArcOffsetHorizontal, end.ArcOffsetVertical,
				0, trim?.Fraction ?? 1, OrbitAnchor(start), OrbitAnchor(boundary));
		}
		float split = Lerp(orbit.From, orbit.To, Normalize(time, start.Time, boundary.Time));
		if (split <= orbit.From || split >= orbit.To) return null;
		var middle = SampleCameraOrbitSlice(orbit, split);
		return (orbit with { To = split, ReferenceEnd = middle }, orbit with { From = split, ReferenceStart = middle });
	}

	private static CameraOrbitAnchor OrbitAnchor(CameraKeyframe frame) => new(frame.Position, frame.LookAt);

	private static CameraOrbitAnchor SampleCameraOrbitSlice(CameraOrbitSlice orbit, float fraction)
	{
		var raw = SampleCameraOrbitGeometry(orbit.Kind, orbit.SourceStart, orbit.SourceEnd, fraction);
		var offset = CameraArcVector(orbit.SourceStart, orbit.SourceEnd, orbit.ArcOffsetHorizontal, orbit.ArcOffsetVertical);
		return raw with { Position = raw.Position + offset * (4f * fraction * (1f - fraction)) };
	}

	internal static bool IsCameraOrbit(CameraKeyframeKind kind) => kind is CameraKeyframeKind.OrbitLeft or
		CameraKeyframeKind.OrbitRight or CameraKeyframeKind.OrbitUp or CameraKeyframeKind.OrbitDown;

	internal static void PreserveCameraPrefixTangent(CameraTimeline timeline, int firstRemoved)
	{
		var keys = timeline.Keyframes;
		int endIndex = firstRemoved - 1;
		if (endIndex <= 0 || firstRemoved >= keys.Count) return;
		var end = keys[endIndex];
		if (!IsCameraCurve(end) || end.TrimmedIncomingCurve != null || !IsCameraCurve(keys[firstRemoved]) ||
			!SameCameraFollowSpace(keys[endIndex - 1], end) || !SameCameraFollowSpace(end, keys[firstRemoved])) return;
		var kept = Clone(end);
		kept.TrimmedIncomingCurve = RetainCameraCurve(end, 1, ReadCameraCurveTangents(keys, endIndex));
		keys[endIndex] = kept;
	}

	internal static CameraCurveTangents? FreezeCameraIncomingTangents(IReadOnlyList<CameraKeyframe> keys, int endIndex)
	{
		if (endIndex <= 0 || endIndex >= keys.Count) return null;
		var end = keys[endIndex];
		if (end.TrimmedIncomingCurve != null || !IsCameraCurve(end) ||
			!SameCameraFollowSpace(keys[endIndex - 1], end) && end.IncomingTangents is not { PreserveAcrossFollowBoundary: true }) return null;
		return ReadCameraCurveTangents(keys, endIndex);
	}

	internal static (CameraCurveTangents Left, CameraCurveTangents Right)? SplitCameraIncomingTangents(
		IReadOnlyList<CameraKeyframe> keys, int endIndex, float time)
	{
		var start = keys[endIndex - 1];
		var boundary = keys[endIndex];
		if (boundary.Kind == CameraKeyframeKind.Cut || boundary.Interpolation == KeyframeInterpolationMode.Cut)
			return null;
		var trim = boundary.TrimmedIncomingCurve;
		var end = trim?.SampleEndpoint(boundary) ?? boundary;
		if (IsCameraOrbit(end.Kind) || boundary.IncomingOrbit != null) return null;
		var tangents = trim?.Tangents ?? FreezeCameraIncomingTangents(keys, endIndex);
		if (tangents == null && end.ArcOffsetHorizontal == 0 && end.ArcOffsetVertical == 0 && trim == null)
			return null;

		var positionChord = end.Position - start.Position;
		var lookAtChord = end.LookAt - start.LookAt;
		var original = tangents ?? new(positionChord, positionChord, lookAtChord, lookAtChord);
		var arcSlope = 4f * CameraArcVector(start, end);
		var positionEntry = original.PositionEntry + arcSlope;
		var positionExit = original.PositionExit - arcSlope;
		float endFraction = trim?.Fraction ?? 1f;
		if (trim != null && Vector3.DistanceSquared(boundary.Position,
			EvaluateCurve(start.Position, end.Position, positionEntry, positionExit, endFraction)) > .00000001f)
			return null;
		float split = endFraction * Normalize(time, start.Time, boundary.Time);
		float rightLength = endFraction - split;
		var middlePosition = CurveDerivative(positionChord, positionEntry, positionExit, split);
		var middleLookAt = CurveDerivative(lookAtChord, original.LookAtEntry, original.LookAtExit, split);
		var endPosition = CurveDerivative(positionChord, positionEntry, positionExit, endFraction);
		var endLookAt = CurveDerivative(lookAtChord, original.LookAtEntry, original.LookAtExit, endFraction);
		return (new(positionEntry * split, middlePosition * split, original.LookAtEntry * split, middleLookAt * split),
			new(middlePosition * rightLength, endPosition * rightLength, middleLookAt * rightLength, endLookAt * rightLength));
	}

	private static CameraCurveEnd RetainCameraCurve(CameraKeyframe end, float fraction, CameraCurveTangents tangents) =>
		new(fraction, end.Kind, end.Position, end.LookAt, end.HorizontalRotation, end.VerticalRotation,
			end.Fov, end.Distance, end.ArcOffsetHorizontal, end.ArcOffsetVertical, end.FollowRootPosition)
		{ Tangents = tangents, Roll = end.Roll };

	private static void ApplyCameraArcOffset(CameraKeyframe a, CameraKeyframe b, float t, CameraKeyframe sample)
	{
		sample.ArcOffsetHorizontal = b.ArcOffsetHorizontal; sample.ArcOffsetVertical = b.ArcOffsetVertical;
		if (t <= 0 || t >= 1 || (b.ArcOffsetHorizontal == 0 && b.ArcOffsetVertical == 0)) return;
		// A symmetric arc with zero offset at each endpoint and the requested
		// offset at the midpoint: weight(t) = 4 * t * (1 - t).
		float arcWeight = 4f * t * (1f - t);
		sample.Position += CameraArcVector(a, b) * arcWeight;
		UpdateCameraSampleAim(sample);
	}

	private static void UpdateCameraSampleAim(CameraKeyframe sample)
	{
		Vector3 direction = sample.LookAt - sample.Position;
		if (direction.LengthSquared() <= 1e-6f) return;
		direction = Vector3.Normalize(direction);
		sample.HorizontalRotation = MathF.Atan2(-direction.X, -direction.Z);
		sample.VerticalRotation = MathF.Asin(Math.Clamp(direction.Y, -1f, 1f));
	}

	private static Vector3 CameraArcVector(CameraKeyframe start, CameraKeyframe end) =>
		CameraArcVector(OrbitAnchor(start), OrbitAnchor(end), end.ArcOffsetHorizontal, end.ArcOffsetVertical);

	private static Vector3 CameraArcVector(CameraOrbitAnchor start, CameraOrbitAnchor end, float horizontal, float vertical)
	{
		if (horizontal == 0 && vertical == 0) return Vector3.Zero;
		Vector3 right = Vector3.Cross(Vector3.UnitY, end.Position - start.Position);
		if (right.LengthSquared() <= 1e-6f) right = Vector3.Cross(Vector3.UnitY, start.LookAt - start.Position);
		right = right.LengthSquared() <= 1e-6f ? Vector3.UnitX : Vector3.Normalize(right);
		return right * horizontal + Vector3.UnitY * vertical;
	}

	private static CameraKeyframe SampleCameraOrbit(CameraKeyframe a, CameraKeyframe b, float time, float t, bool followsActorRoot)
	{
		var pose = SampleCameraOrbitGeometry(b.Kind, OrbitAnchor(a), OrbitAnchor(b), t);
		var sample = new CameraKeyframe
		{
			Time = time,
			Kind = b.Kind,
			Interpolation = b.Interpolation,
			Position = pose.Position,
			LookAt = pose.LookAt,
			HorizontalRotation = LerpAngle(a.HorizontalRotation, b.HorizontalRotation, t),
			VerticalRotation = LerpAngle(a.VerticalRotation, b.VerticalRotation, t),
			Roll = LerpAngle(a.Roll, b.Roll, t),
			Fov = Lerp(a.Fov, b.Fov, t),
			Distance = Lerp(a.Distance, b.Distance, t),
			FollowActorRoot = followsActorRoot,
			FollowActorBinding = followsActorRoot ? CloneBinding(b.FollowActorBinding) : null,
			FollowRootPosition = followsActorRoot ? Vector3.Lerp(a.FollowRootPosition, b.FollowRootPosition, t) : Vector3.Zero,
		};
		UpdateCameraSampleAim(sample);
		return sample;
	}

	private static CameraOrbitAnchor SampleCameraOrbitGeometry(CameraKeyframeKind kind, CameraOrbitAnchor a, CameraOrbitAnchor b, float t)
	{
		var center = Vector3.Lerp(a.LookAt, b.LookAt, t);
		var start = a.Position - a.LookAt;
		var end = b.Position - b.LookAt;
		float startHorizontal = MathF.Sqrt(start.X * start.X + start.Z * start.Z);
		float endHorizontal = MathF.Sqrt(end.X * end.X + end.Z * end.Z);
		bool vertical = kind is CameraKeyframeKind.OrbitUp or CameraKeyframeKind.OrbitDown;
		float startRadius = vertical ? start.Length() : startHorizontal;
		float endRadius = vertical ? end.Length() : endHorizontal;
		if (startRadius < .001f || endRadius < .001f)
			return new(Vector3.Lerp(a.Position, b.Position, t), center);

		float startYaw = MathF.Atan2(start.X, start.Z);
		float endYaw = MathF.Atan2(end.X, end.Z);
		float yaw = startYaw + (vertical ? ShortestAngleDelta(startYaw, endYaw) : DirectedOrbitDelta(startYaw, endYaw, kind)) * t;
		float radius = Lerp(startRadius, endRadius, t);
		float height = Lerp(start.Y, end.Y, t);
		float horizontalRadius = radius;
		if (vertical)
		{
			float startPitch = MathF.Atan2(start.Y, startHorizontal);
			float endPitch = MathF.Atan2(end.Y, endHorizontal);
			float pitch = startPitch + DirectedOrbitDelta(startPitch, endPitch, kind) * t;
			height = MathF.Sin(pitch) * radius;
			horizontalRadius = MathF.Cos(pitch) * radius;
		}
		return new(center + new Vector3(MathF.Sin(yaw) * horizontalRadius, height, MathF.Cos(yaw) * horizontalRadius), center);
	}

	private static float DirectedOrbitDelta(float start, float end, CameraKeyframeKind kind)
	{
		float num = ShortestAngleDelta(start, end);
		if ((kind == CameraKeyframeKind.OrbitLeft || kind == CameraKeyframeKind.OrbitDown) && num >= 0f)
		{
			num -= (float)Math.PI * 2f;
		}
		else if ((uint)(kind - 4) <= 1u && num <= 0f)
		{
			num += (float)Math.PI * 2f;
		}
		return num;
	}

	public static CameraLensKeyframe SampleLens(CameraTimeline timeline, float time)
	{
		return new CameraLensKeyframe
		{
			Time = time,
			Fov = SampleFov(timeline, time),
			Distance = SampleDistance(timeline, time)
		};
	}

	public static float SampleFov(CameraTimeline timeline, float time)
	{
		List<CameraLensKeyframe> list = ((timeline.FovKeyframes.Count > 0) ? timeline.FovKeyframes : timeline.LensKeyframes);
		if (list.Count == 0)
		{
			return 0.78f;
		}
		return SampleLensScalar(list, time, (CameraLensKeyframe key) => key.Fov);
	}

	public static float SampleDistance(CameraTimeline timeline, float time)
	{
		List<CameraLensKeyframe> list = ((timeline.DistanceKeyframes.Count > 0) ? timeline.DistanceKeyframes : timeline.LensKeyframes);
		if (list.Count == 0)
		{
			return 8f;
		}
		return SampleLensScalar(list, time, (CameraLensKeyframe key) => key.Distance);
	}

	public static bool HasFovTrack(CameraTimeline timeline)
	{
		if (timeline.FovKeyframes.Count <= 0)
		{
			return timeline.LensKeyframes.Count > 0;
		}
		return true;
	}

	public static bool HasDistanceTrack(CameraTimeline timeline)
	{
		if (timeline.DistanceKeyframes.Count <= 0)
		{
			return timeline.LensKeyframes.Count > 0;
		}
		return true;
	}

	private static float SampleLensScalar(IReadOnlyList<CameraLensKeyframe> track, float time, Func<CameraLensKeyframe, float> valueSelector)
	{
		if (track.Count == 1 || time <= track[0].Time)
		{
			return valueSelector(track[0]);
		}
		if (time >= track[track.Count - 1].Time)
		{
			return valueSelector(track[track.Count - 1]);
		}
		int endIndex = FindIntervalEnd(track, time);
		var cameraLensKeyframe = track[endIndex - 1];
		var cameraLensKeyframe2 = track[endIndex];
		if (cameraLensKeyframe2.Interpolation == KeyframeInterpolationMode.Cut && time < cameraLensKeyframe2.Time)
		{
			return valueSelector(cameraLensKeyframe);
		}
		float amount = Normalize(time, cameraLensKeyframe.Time, cameraLensKeyframe2.Time);
		return Lerp(valueSelector(cameraLensKeyframe), valueSelector(cameraLensKeyframe2), amount);
	}

	public static ActorRootKeyframe Sample(ActorTimeline timeline, float time)
	{
		var frame = SampleRoot(timeline, time);
		if (timeline.Keyframes.Count > 0) frame.Position += timeline.AuthoredPositionOffset;
		return frame;
	}

	internal static Vector3 SampleRootPosition(ActorTimeline timeline, float time)
	{
		var keys = timeline.Keyframes;
		if (keys.Count == 0) return Vector3.Zero;
		var offset = timeline.AuthoredPositionOffset;
		if (time <= keys[0].Time || keys.Count == 1) return keys[0].Position + offset;
		if (time >= keys[^1].Time) return keys[^1].Position + offset;
		int endIndex = FindIntervalEnd(keys, time);
		var end = keys[endIndex];
		if (time == end.Time) return end.Position + offset;
		var start = keys[endIndex - 1];
		if (end.Interpolation == KeyframeInterpolationMode.Cut) return start.Position + offset;
		return RootRouteIntervalPosition(keys, endIndex, Normalize(time, start.Time, end.Time)) + offset;
	}

	internal static ActorRootKeyframe SampleRoot(ActorTimeline timeline, float time)
	{
		if (timeline.Keyframes.Count == 0)
		{
			return new ActorRootKeyframe();
		}
		if (timeline.Keyframes.Count == 1 || time <= timeline.Keyframes[0].Time)
		{
			return Clone(timeline.Keyframes[0]);
		}
		List<ActorRootKeyframe> keyframes = timeline.Keyframes;
		if (time >= keyframes[keyframes.Count - 1].Time)
		{
			List<ActorRootKeyframe> keyframes2 = timeline.Keyframes;
			return Clone(keyframes2[keyframes2.Count - 1]);
		}
		int endIndex = FindIntervalEnd(keyframes, time);
		var actorRootKeyframe = keyframes[endIndex - 1];
		var actorRootKeyframe2 = keyframes[endIndex];
		if (time == actorRootKeyframe2.Time) return Clone(actorRootKeyframe2);
		if (actorRootKeyframe2.Interpolation == KeyframeInterpolationMode.Cut && time < actorRootKeyframe2.Time)
		{
			return Clone(actorRootKeyframe);
		}
		float amount = Normalize(time, actorRootKeyframe.Time, actorRootKeyframe2.Time);
		return new ActorRootKeyframe
		{
			Time = time,
			Interpolation = actorRootKeyframe2.Interpolation,
			Position = RootRouteIntervalPosition(keyframes, endIndex, amount),
			Rotation = LerpAngle(actorRootKeyframe.Rotation, actorRootKeyframe2.Rotation, amount),
			Mount = actorRootKeyframe.Mount,
			ModelRotation = actorRootKeyframe.ModelRotation.HasValue || actorRootKeyframe2.ModelRotation.HasValue
				? Quaternion.Normalize(Quaternion.Slerp(actorRootKeyframe.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, actorRootKeyframe.Rotation), actorRootKeyframe2.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, actorRootKeyframe2.Rotation), amount)) : null
		};
	}

	internal static Vector3 RootIntervalPosition(ActorRootKeyframe start, ActorRootKeyframe end, float amount)
	{
		return Vector3.Lerp(start.Position, end.Position, amount) + RootIntervalBend(start, end) * (4f * amount * (1f - amount));
	}

	private static Vector3 RootIntervalBend(ActorRootKeyframe start, ActorRootKeyframe end)
	{
		Vector3 chord = end.Position - start.Position;
		Vector3 side = Vector3.Cross(Vector3.UnitY, chord);
		float lengthSquared = side.LengthSquared();
		side = lengthSquared > 1e-10f && float.IsFinite(lengthSquared) ? side / MathF.Sqrt(lengthSquared) : Vector3.UnitX;
		return side * end.IncomingBend.X + Vector3.UnitY * end.IncomingBend.Y;
	}

	internal static Vector3 RootRouteIntervalPosition(IReadOnlyList<ActorRootKeyframe> keys, int endIndex, float amount)
	{
		var start = keys[endIndex - 1];
		var end = keys[endIndex];
		return FreezeRootIncomingTangents(keys, endIndex) is { } tangents
			? EvaluateCurve(start.Position, end.Position, tangents.Entry, tangents.Exit, amount)
			: RootIntervalPosition(start, end, amount);
	}

	internal static RootCurveTangents? FreezeRootIncomingTangents(IReadOnlyList<ActorRootKeyframe> keys, int endIndex)
	{
		if (endIndex <= 0 || endIndex >= keys.Count) return null;
		var start = keys[endIndex - 1];
		var end = keys[endIndex];
		if (end.Interpolation != KeyframeInterpolationMode.Curve || end.IncomingBend != Vector2.Zero ||
			end.Time - start.Time <= 1e-6f) return null;
		if (end.IncomingTangents is { } existing) return existing;
		var before = endIndex > 1 && start.Interpolation == KeyframeInterpolationMode.Curve &&
			start.IncomingBend == Vector2.Zero ? keys[endIndex - 2] : null;
		var after = endIndex + 1 < keys.Count && keys[endIndex + 1].Interpolation == KeyframeInterpolationMode.Curve &&
			keys[endIndex + 1].IncomingBend == Vector2.Zero ? keys[endIndex + 1] : null;
		var tangents = CurveSlopes(before, start, end, after, static key => key.Position);
		return new(tangents.Entry, tangents.Exit);
	}

	internal static (RootCurveTangents Left, RootCurveTangents Right)? SplitRootIncomingTangents(
		IReadOnlyList<ActorRootKeyframe> keys, int endIndex, float time)
	{
		var start = keys[endIndex - 1];
		var end = keys[endIndex];
		if (end.Interpolation == KeyframeInterpolationMode.Cut) return null;
		var chord = end.Position - start.Position;
		var tangents = FreezeRootIncomingTangents(keys, endIndex);
		if (tangents == null && end.IncomingBend != Vector2.Zero)
		{
			var bendSlope = 4 * RootIntervalBend(start, end);
			tangents = new(chord + bendSlope, chord - bendSlope);
		}
		if (tangents is not { } original) return null;
		float fraction = Normalize(time, start.Time, end.Time);
		float remaining = 1 - fraction;
		var middle = CurveDerivative(chord, original.Entry, original.Exit, fraction);
		// Slopes are relative to the interval length, so each half rescales them.
		return (new(original.Entry * fraction, middle * fraction),
			new(middle * remaining, original.Exit * remaining));
	}

	internal static bool IsCameraCurveEligible(CameraKeyframe key) =>
		key.Kind is CameraKeyframeKind.Smooth or CameraKeyframeKind.Recorded &&
		key.Interpolation != KeyframeInterpolationMode.Cut && key.TrimmedIncomingCurve == null && key.IncomingOrbit == null &&
		key.ArcOffsetHorizontal == 0 && key.ArcOffsetVertical == 0;

	private static bool IsCameraCurve(CameraKeyframe key) =>
		key.Interpolation == KeyframeInterpolationMode.Curve &&
		(IsCameraCurveEligible(key) || key.TrimmedIncomingCurve is { Fraction: 1, Tangents: not null });

	private static CameraCurveTangents ReadCameraCurveTangents(IReadOnlyList<CameraKeyframe> keys, int endIndex)
	{
		var start = keys[endIndex - 1];
		var end = keys[endIndex];
		if (end.IncomingTangents is { } existing) return existing;
		var before = endIndex > 1 && IsCameraCurve(start) &&
			SameCameraFollowSpace(keys[endIndex - 2], start) ? keys[endIndex - 2] : null;
		var after = endIndex + 1 < keys.Count && IsCameraCurve(keys[endIndex + 1]) &&
			SameCameraFollowSpace(end, keys[endIndex + 1]) ? keys[endIndex + 1] : null;
		var position = CurveSlopes(before, start, end, after, static key => key.Position);
		var aim = CurveSlopes(before, start, end, after, static key => key.LookAt);
		return new(position.Entry, position.Exit, aim.Entry, aim.Exit);
	}

	internal static bool SameCameraFollowSpace(CameraKeyframe a, CameraKeyframe b) =>
		(!a.FollowActorRoot && !b.FollowActorRoot) || CanInterpolateActorFollow(a, b);

	private static (Vector3 Entry, Vector3 Exit) CurveSlopes<T>(T? before, T start, T end, T? after, Func<T, Vector3> read)
		where T : class, ITimedKeyframe
	{
		var a = read(start);
		var b = read(end);
		float duration = end.Time - start.Time;
		var chord = b - a;
		if (duration <= 1e-6f) return (chord, chord);
		Vector3 entry = before != null && start.Time - before.Time > 1e-6f
			? MatchSlope((a - read(before)) * (duration / (start.Time - before.Time)), chord) : chord;
		Vector3 exit = after != null && after.Time - end.Time > 1e-6f
			? MatchSlope(chord, (read(after) - b) * (duration / (after.Time - end.Time))) : chord;
		return (entry, exit);
	}

	private static Vector3 EvaluateCurve(Vector3 a, Vector3 b, Vector3 entry, Vector3 exit, float t) =>
		a + (b - a) * (t * t * (3 - 2 * t)) +
			entry * (t * (1 - t) * (1 - t)) - exit * (t * t * (1 - t));

	private static Vector3 CurveDerivative(Vector3 chord, Vector3 entry, Vector3 exit, float t) =>
		chord * (6 * t * (1 - t)) + entry * ((1 - t) * (1 - 3 * t)) + exit * (t * (3 * t - 2));

	private static Vector3 MatchSlope(Vector3 a, Vector3 b) =>
		new(Match(a.X, b.X), Match(a.Y, b.Y), Match(a.Z, b.Z));

	private static float Match(float a, float b)
	{
		if (a == 0 || b == 0 || (a < 0) != (b < 0)) return 0;
		float smaller = MathF.Min(MathF.Abs(a), MathF.Abs(b));
		float larger = MathF.Max(MathF.Abs(a), MathF.Abs(b));
		return MathF.CopySign(smaller * (2 / (1 + smaller / larger)), a);
	}

	private static int FindIntervalEnd<T>(IReadOnlyList<T> keys, float time) where T : ITimedKeyframe
	{
		int left = 1, right = keys.Count - 1;
		while (left < right)
		{
			int middle = left + (right - left) / 2;
			if (keys[middle].Time < time) left = middle + 1;
			else right = middle;
		}
		return left;
	}

	public static bool CameraChanged(CameraKeyframe a, CameraKeyframe b, SmartKeyframeSettings settings)
	{
		if (!(Vector3.Distance(a.Position, b.Position) >= settings.PositionThreshold) && !(Vector3.Distance(a.LookAt, b.LookAt) >= settings.PositionThreshold) && !(AngleDistance(a.HorizontalRotation, b.HorizontalRotation) >= settings.RotationThresholdRadians))
		{
			return AngleDistance(a.VerticalRotation, b.VerticalRotation) >= settings.RotationThresholdRadians ||
				AngleDistance(a.Roll, b.Roll) >= settings.RotationThresholdRadians;
		}
		return true;
	}

	public static bool ActorChanged(ActorRootKeyframe a, ActorRootKeyframe b, SmartKeyframeSettings settings)
	{
		if (Vector3.Distance(a.Position, b.Position) >= settings.PositionThreshold) return true;
		if (a.ModelRotation.HasValue || b.ModelRotation.HasValue)
		{
			var qa = a.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, a.Rotation);
			var qb = b.ModelRotation ?? Quaternion.CreateFromAxisAngle(Vector3.UnitY, b.Rotation);
			if (qa.LengthSquared() < 0.000001f || qb.LengthSquared() < 0.000001f) return true;
			float dot = Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(qa), Quaternion.Normalize(qb))), 0f, 1f);
			return 2f * MathF.Acos(dot) >= settings.RotationThresholdRadians;
		}
		return AngleDistance(a.Rotation, b.Rotation) >= settings.RotationThresholdRadians;
	}

	public static float LerpAngle(float a, float b, float amount)
	{
		return a + ShortestAngleDelta(a, b) * amount;
	}

	private static (CameraLensKeyframe A, CameraLensKeyframe B) FindLensPair(IReadOnlyList<CameraLensKeyframe> track, float time)
	{
		for (int i = 0; i < track.Count - 1; i++)
		{
			CameraLensKeyframe cameraLensKeyframe = track[i];
			CameraLensKeyframe cameraLensKeyframe2 = track[i + 1];
			if (time >= cameraLensKeyframe.Time && time <= cameraLensKeyframe2.Time)
			{
				return (A: cameraLensKeyframe, B: cameraLensKeyframe2);
			}
		}
		return (A: track[track.Count - 1], B: track[track.Count - 1]);
	}

	internal static void ApplyLens(CameraTimeline timeline, CameraKeyframe frame, float time)
	{
		if (HasFovTrack(timeline))
		{
			frame.Fov = SampleFov(timeline, time);
		}
		if (HasDistanceTrack(timeline))
		{
			frame.Distance = SampleDistance(timeline, time);
		}
	}

	private static (ActorRootKeyframe A, ActorRootKeyframe B) FindActorPair(ActorTimeline timeline, float time)
	{
		for (int i = 0; i < timeline.Keyframes.Count - 1; i++)
		{
			ActorRootKeyframe actorRootKeyframe = timeline.Keyframes[i];
			ActorRootKeyframe actorRootKeyframe2 = timeline.Keyframes[i + 1];
			if (time >= actorRootKeyframe.Time && time <= actorRootKeyframe2.Time)
			{
				return (A: actorRootKeyframe, B: actorRootKeyframe2);
			}
		}
		List<ActorRootKeyframe> keyframes = timeline.Keyframes;
		ActorRootKeyframe item = keyframes[keyframes.Count - 1];
		List<ActorRootKeyframe> keyframes2 = timeline.Keyframes;
		return (A: item, B: keyframes2[keyframes2.Count - 1]);
	}

	private static CameraKeyframe Clone(CameraKeyframe value)
	{
		return new CameraKeyframe
		{
			Time = value.Time,
			Id = value.Id,
			Interpolation = value.Interpolation,
			Kind = value.Kind,
			ArcOffsetHorizontal = value.ArcOffsetHorizontal,
			ArcOffsetVertical = value.ArcOffsetVertical,
			Position = value.Position,
			LookAt = value.LookAt,
			HorizontalRotation = value.HorizontalRotation,
			VerticalRotation = value.VerticalRotation,
			Roll = value.Roll,
			Fov = value.Fov,
			Distance = value.Distance,
			FollowActorRoot = value.FollowActorRoot,
			FollowActorBinding = ((value.FollowActorBinding == null) ? null : CloneBinding(value.FollowActorBinding)),
			FollowRootPosition = value.FollowRootPosition,
			IncomingTangents = value.IncomingTangents,
			IncomingOrbit = value.IncomingOrbit
		};
	}

	private static bool CanInterpolateActorFollow(CameraKeyframe a, CameraKeyframe b)
	{
		if (a.FollowActorRoot && b.FollowActorRoot && a.FollowActorBinding != null && b.FollowActorBinding != null)
		{
			return SameBinding(a.FollowActorBinding, b.FollowActorBinding);
		}
		return false;
	}

	private static bool SameBinding(ActorBinding a, ActorBinding b)
	{
		if (a.Source != b.Source)
		{
			return false;
		}
		if (a.ObjectIndex != 0 && b.ObjectIndex != 0 && a.ObjectIndex != b.ObjectIndex) return false;
		if (a.GameObjectId is not (0 or 0xE0000000) && b.GameObjectId is not (0 or 0xE0000000))
		{
			return a.GameObjectId == b.GameObjectId;
		}
		if (a.EntityId is not (0 or 0xE0000000) && b.EntityId is not (0 or 0xE0000000))
		{
			return a.EntityId == b.EntityId;
		}
		if (a.ObjectIndex == b.ObjectIndex && a.DataId == b.DataId)
		{
			return string.Equals(a.Name, b.Name, StringComparison.Ordinal);
		}
		return false;
	}

	private static ActorBinding CloneBinding(ActorBinding binding)
	{
		return new ActorBinding
		{
			Source = binding.Source,
			Name = binding.Name,
			ObjectKind = binding.ObjectKind,
			GameObjectId = binding.GameObjectId,
			EntityId = binding.EntityId,
			DataId = binding.DataId,
			ObjectIndex = binding.ObjectIndex
		};
	}

	private static CameraLensKeyframe Clone(CameraLensKeyframe value)
	{
		return new CameraLensKeyframe
		{
			Time = value.Time,
			Id = value.Id,
			Interpolation = value.Interpolation,
			Fov = value.Fov,
			Distance = value.Distance
		};
	}

	private static ActorRootKeyframe Clone(ActorRootKeyframe value)
	{
		return new ActorRootKeyframe
		{
			Time = value.Time,
			Id = value.Id,
			Interpolation = value.Interpolation,
			Position = value.Position,
			Rotation = value.Rotation,
			ModelRotation = value.ModelRotation,
			Mount = value.Mount,
			IncomingBend = value.IncomingBend,
			IncomingTangents = value.IncomingTangents
		};
	}

	private static float Normalize(float value, float min, float max)
	{
		if (!(max <= min))
		{
			return Math.Clamp((value - min) / (max - min), 0f, 1f);
		}
		return 0f;
	}

	private static float Lerp(float a, float b, float amount)
	{
		return a + (b - a) * amount;
	}

	private static float AngleDistance(float a, float b)
	{
		return MathF.Abs(ShortestAngleDelta(a, b));
	}

	private static float ShortestAngleDelta(float a, float b)
	{
		float num = (b - a) % ((float)Math.PI * 2f);
		if (num > (float)Math.PI)
		{
			num -= (float)Math.PI * 2f;
		}
		if (num < -(float)Math.PI)
		{
			num += (float)Math.PI * 2f;
		}
		return num;
	}
}
