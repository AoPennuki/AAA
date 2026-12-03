using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace Ktisis.Services.Game;

internal static class KawariClient {
	private const int WorldPort = 22163;
	private const int AddressFamilyInet = 2;
	private const int OwnerPidConnections = 4;
	private const int InsufficientBuffer = 122;
	private const int Established = 5;
	private const int LoopbackAddress = 0x0100007F;

	public static bool IsConnected() {
		try {
			if (System.Environment.ProcessPath is not { } executable ||
				!string.Equals(Path.GetFileName(executable), "ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase)) return false;
			var game = new FileInfo(executable).Directory;
			if (game is null || !string.Equals(game.Name, "game", StringComparison.OrdinalIgnoreCase) ||
				game.Parent is not { } client || !string.Equals(client.Name, "client", StringComparison.OrdinalIgnoreCase) ||
				client.Parent is not { } phase || !File.Exists(Path.Combine(phase.FullName, "kawari", "kawari-world.exe"))) return false;
			if (File.ReadAllText(Path.Combine(game.FullName, "ffxivgame.ver")).Trim() != "2026.11.03.0000.0000") return false;
			return HasLocalWorldConnection();
		} catch (IOException) {
			return false;
		} catch (UnauthorizedAccessException) {
			return false;
		}
	}

	private static bool HasLocalWorldConnection() {
		var size = 0;
		if (GetExtendedTcpTable(nint.Zero, ref size, false, AddressFamilyInet, OwnerPidConnections, 0) != InsufficientBuffer) return false;
		var table = Marshal.AllocHGlobal(size);
		try {
			if (GetExtendedTcpTable(table, ref size, false, AddressFamilyInet, OwnerPidConnections, 0) != 0) return false;
			var count = Marshal.ReadInt32(table);
			const int rowSize = sizeof(int) * 6;
			if (count < 0 || count > (size - sizeof(int)) / rowSize) return false;
			var found = false;
			for (var i = 0; i < count; i++) {
				var row = table + sizeof(int) + i * rowSize;
				if (Marshal.ReadInt32(row, 20) != System.Environment.ProcessId || Marshal.ReadInt32(row, 0) != Established) continue;
				if (Marshal.ReadInt32(row, 12) != LoopbackAddress) return false;
				var port = (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(row, 16));
				found |= port == WorldPort;
			}
			return found;
		} finally {
			Marshal.FreeHGlobal(table);
		}
	}

	[DllImport("iphlpapi.dll")]
	private static extern uint GetExtendedTcpTable(nint table, ref int size, bool sort, int family, int tableClass, uint reserved);
}
