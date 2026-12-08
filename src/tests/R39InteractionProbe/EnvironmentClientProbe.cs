using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using TimelineRecorder.Game;

internal static class EnvironmentClientProbe
{
    internal static unsafe void Verify(string gameImage)
    {
        using var input = File.OpenRead(gameImage);
        using var image = new PEReader(input);
        var section = image.PEHeaders.SectionHeaders.Single(s => s.Name == ".text");
        var text = image.GetSectionData(section.VirtualAddress).GetContent().AsSpan();
        Require(sizeof(EnvState) == 0x2F8 && Marshal.OffsetOf<EnvManager>(nameof(EnvManager.EnvState)) == 0x58,
            "the referenced SDK layout");
        WeatherManager weather = default;
        weather.Weathers[2].NextWeatherId = 77;
        Require(*((byte*)&weather + 0x50) == 77, "the SDK's pending server weather field");
        Require(EnvironmentBindings.TryFindStateCopy(text, out int entry), "the environment call and its full field copy");
        Require(EnvironmentBindings.HasWaterClocks(text), "all four water clock writes");

        const int target = 96;
        byte[] relocated = new byte[target + 737];
        ReadOnlySpan<byte> caller = [0x48, 0x8D, 0x4B, 0x58, 0x48, 0x8B, 0xD6, 0xE8, 0, 0, 0, 0,
                                    0x49, 0x3B, 0xF5, 0x75, 0x0D, 0x80, 0x7B, 0x26, 0x00];
        caller.CopyTo(relocated);
        BinaryPrimitives.WriteInt32LittleEndian(relocated.AsSpan(8), target - 12);
        text.Slice(entry, 737).CopyTo(relocated.AsSpan(target));
        Require(EnvironmentBindings.TryFindStateCopy(relocated, out int moved) && moved == target, "a relocated call and target");
        relocated[^2] ^= 1;
        Require(!EnvironmentBindings.TryFindStateCopy(relocated, out _), "rejection of a changed copy layout");
        relocated[^2] ^= 1;
        caller.CopyTo(relocated.AsSpan(32));
        Require(!EnvironmentBindings.TryFindStateCopy(relocated, out _), "rejection of an ambiguous call");
        relocated[32] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(relocated.AsSpan(8), int.MinValue);
        Require(!EnvironmentBindings.TryFindStateCopy(relocated, out _), "rejection of an invalid relative address");
        ReadOnlySpan<byte> reads = [0xF3, 0x0F, 0x10, 0x81, 0x40, 0x01, 0x00, 0x00,
                                    0xF3, 0x0F, 0x10, 0xB1, 0x44, 0x01, 0x00, 0x00];
        var water = text.Slice(text.IndexOf(reads), 0x29B).ToArray();
        Require(EnvironmentBindings.HasWaterClocks(water), "relocated water clock fields");
        water[0x297] ^= 1;
        Require(!EnvironmentBindings.HasWaterClocks(water), "rejection of a moved fourth clock");
        Console.WriteLine($"PASS installed PE environment binding 0x{section.VirtualAddress + entry:X}, SDK layout and water clocks; relocated, ambiguous and changed inputs. {gameImage}");
    }

    private static void Require(bool valid, string operation)
    {
        if (!valid) throw new InvalidOperationException("Could not verify " + operation);
    }
}
