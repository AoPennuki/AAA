using System.Reflection;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game.Control.MoveControl;

internal static class MoveControllerProbe
{
    internal static void Verify()
    {
        var type = typeof(MoveController);
        Console.WriteLine($"MoveController size=0x{Marshal.SizeOf(type):X}");
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic))
        {
            int offset;
            try { offset = Marshal.OffsetOf(type, field.Name).ToInt32(); }
            catch { continue; }
            string typeName = field.FieldType.IsPointer ? field.FieldType.GetElementType()!.Name + "*" : field.FieldType.Name;
            Console.WriteLine($"{field.Name} @0x{offset:X} {typeName}");
        }
        Console.WriteLine("PASS MoveController layout dumped.");
        foreach (var name in Enum.GetNames(typeof(FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind)))
        {
            var value = Enum.Parse(typeof(FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind), name);
            Console.WriteLine($"{name} = {Convert.ToInt32(value)}");
        }
    }
}
