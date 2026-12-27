global using Xunit;
global using AwaConnect.Build;
global using System.Text;
global using System.Text.Json.Nodes;
global using System.IO.Compression;
global using static System.IO.Path;
global using static AwaConnect.Build.BuildIO;
global using static AwaConnect.Build.Tests.Suite;
using System.Runtime.CompilerServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Build.Tests;

internal static class Suite
{
    [ModuleInitializer]
    internal static void Setup()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Combine(dir.FullName, "AwaConnect.slnx"))) dir = dir.Parent;
        Environment.SetEnvironmentVariable("AWA_SOURCE_ROOT", dir!.FullName);
    }

    internal static void U16(byte[] data, int pos, int value) =>
        WriteUInt16LittleEndian(data.AsSpan(pos), checked((ushort)value));
    internal static void U32(byte[] data, int pos, uint value) =>
        WriteUInt32LittleEndian(data.AsSpan(pos), value);
    internal static void U64(byte[] data, int pos, ulong value) =>
        WriteUInt64LittleEndian(data.AsSpan(pos), value);
    internal static void Words(byte[] data, int pos, params uint[] values)
    {
        foreach (uint value in values) { U32(data, pos, value); pos += 4; }
    }
    internal static string Script => Combine(Scripts, "awa");
    internal static void Reject(Action action) => Assert.Throws<InvalidDataException>(action);
}
