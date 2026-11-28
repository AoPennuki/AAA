using System;
using Dalamud;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Anamnesis.Memory;

// In-process transport adapter for the original Anamnesis NopHook.
internal static class MemoryService
{
	public static void Read(nint address, byte[] destination, int count)
	{
		if (!SafeMemory.ReadBytes(address, count, out var bytes)) throw new InvalidOperationException("Unable to read time instruction.");
		Array.Copy(bytes, destination, count);
	}
	public static void WriteExecutable(nint address, byte[] bytes)
	{
		if (!SafeMemory.WriteBytes(address, bytes)) throw new InvalidOperationException("Unable to write time instruction.");
		if (!FlushInstructionCache(new nint(-1), address, (nuint)bytes.Length)) throw new Win32Exception(Marshal.GetLastWin32Error());
	}
	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool FlushInstructionCache(nint process, nint address, nuint size);
}
