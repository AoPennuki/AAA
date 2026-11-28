using System;

namespace TimelineRecorder.Game.Camera.NativeControl;

public sealed record CameraPointerDiagnostic(string Name, bool IsValid, nint Address, nint VTableAddress, string Role, string Source, string Note)
{
	public string AddressText => Format(Address);

	public string VTableText
	{
		get
		{
			if (VTableAddress != IntPtr.Zero)
			{
				return Format(VTableAddress);
			}
			return "n/a";
		}
	}

	private static string Format(nint address)
	{
		if (address != IntPtr.Zero)
		{
			nint num = address;
			return "0x" + ((IntPtr)num).ToString("X");
		}
		return "null";
	}
}
