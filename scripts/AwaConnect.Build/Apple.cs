using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Build;

// Inspect only compiler outputs. Never rewrite SDK inputs or signed executables.
// See MachObjectWriter.PrepareRelptr32Addend and lld/MachO/InputFiles.cpp.
internal sealed class Apple
{
    internal const uint X64 = 0x01000007, Arm64 = 0x0100000C;
    private readonly byte[] raw;
    private readonly uint cpu;
    private readonly List<Section> sections = [];
    private readonly Dictionary<uint, int> commands = [];
    private record Section(string Name, string Segment, ulong Address, ulong Size, int Data, int Reloc, int Count);

    private uint U32(int p) => ReadUInt32LittleEndian(raw.AsSpan(p));
    private int Index(int p) => checked((int)U32(p));
    private ulong U64(int p) => ReadUInt64LittleEndian(raw.AsSpan(p));
    private string Name(int p) => Encoding.ASCII.GetString(raw, p, 16).TrimEnd('\0');
    private void Bounds(int start, int count, int stride, string error) =>
        Require(start >= 0 && count >= 0 && start + (long)count * stride <= raw.Length, error);

    private Apple(byte[] buffer, uint kind)
    {
        raw = buffer;
        Require(raw.Length >= 32 && U32(0) == 0xfeedfacf && U32(12) == kind, "Mach-O format");
        cpu = U32(4);
        int p = 32, end = checked(p + Index(20)), count = Index(16);
        Require(end <= raw.Length, "Invalid load commands");
        for (int i = 0; i < count; i++)
        {
            Require(p <= end - 8, "Truncated command");
            uint cmd = U32(p);
            int size = Index(p + 4);
            Require(size >= 8 && size <= end - p, "Invalid command size");
            if (cmd == 0x19)
            {
                Require(size >= 72 && size == 72 + 80L * Index(p + 64), "Invalid section count");
                for (int at = p + 72; at < p + size; at += 80)
                    sections.Add(new(Name(at), Name(at + 16), U64(at + 32), U64(at + 40), Index(at + 48), Index(at + 56), Index(at + 60)));
            }
            else if (cmd is 2 or 0xb or 0x1d)
            {
                Require(size >= (cmd switch { 2 => 24, 0xb => 80, _ => 16 }), "Truncated command");
                Require(commands.TryAdd(cmd, p), "Duplicate Mach-O command");
            }
            p += size;
        }
        Require(p == end && commands.ContainsKey(2), "Invalid symbol table");
    }

    public static void Verify(byte[] bytes, string rid) => new Apple(bytes, 2).Check(rid);

    private void Check(string rid)
    {
        Require(cpu == (rid switch { "osx-x64" => X64, "osx-arm64" => Arm64, _ => 0u }), "Mach-O CPU");
        HashSet<string> required = ["__managedcode", "__unbox", ".dotnet_eh_table", "__eh_frame", "__unwind_info"];
        foreach (var s in sections)
            if (s.Size > 0 && s.Data > 0 && s.Data < raw.Length && s.Size <= (ulong)(raw.Length - s.Data))
                required.Remove(s.Name);
        Require(required.Count == 0, "Missing NativeAOT or unwind sections");
        Require(commands.ContainsKey(0xb) && commands.ContainsKey(0x1d), "Missing dynamic symbols or code signature");
        int sig = commands[0x1d], sym = commands[2], dyn = commands[0xb];
        Require(Index(sig + 12) > 0, "Empty signature");
        Bounds(Index(sig + 8), Index(sig + 12), 1, "Code signature bounds");
        int symbols = Index(sym + 12), pos = Index(dyn + 56), count = Index(dyn + 60);
        Require(count > 0, "Missing symbols");
        Bounds(Index(sym + 8), symbols, 16, "Symbol table bounds");
        Bounds(pos, count, 4, "Indirect symbol bounds");
        for (int i = 0; i < count; i++)
        {
            uint value = U32(pos + 4 * i);
            Require(value < symbols || value is 0x80000000 or 0x40000000 or 0xc0000000, "Bad indirect symbol index");
        }
    }

    public static void Prepare(string file)
    {
        Regular(file);
        Require(GetExtension(file) == ".o", "Expected original ILC .o file");
        string output = ChangeExtension(file, ".lld.o");
        Require(!Linked(output), "Linked intermediate output");
        if (File.Exists(output)) Regular(output);
        Atomic(output, Align(File.ReadAllBytes(file)));
    }

    internal static byte[] Align(byte[] input) => new Apple(input, 1).AlignFrames();

    // ILC inserts local anchors inside large unwind frames. LLVM splits
    // __eh_frame by frame first. Rebase each local anchor to the start and
    // adjust only paired subtractor addends, preserving every target.
    private byte[] AlignFrames()
    {
        Require(cpu == X64, "Expected Intel object");
        var frame = sections.Single(s => s.Segment == "__TEXT" && s.Name == "__eh_frame");
        int section = sections.IndexOf(frame) + 1, size = checked((int)frame.Size);
        int table = commands[2], symbols = Index(table + 8), count = Index(table + 12);
        int names = Index(table + 16), length = Index(table + 20);
        Bounds(frame.Data, size, 1, "Unwind table bounds");
        Bounds(symbols, count, 16, "Symbol table bounds");
        Bounds(names, length, 1, "String table bounds");
        var offsets = new List<int>();
        for (int pos = 0; pos < size;)
        {
            offsets.Add(pos);
            int len = Index(frame.Data + pos);
            Require(len >= 4 && len <= size - pos - 4, "Invalid unwind frame size");
            pos += len + 4;
        }
        byte[] result = (byte[])raw.Clone();
        var changes = new Dictionary<int, (int Old, int New)>();
        for (int i = 0; i < count; i++)
        {
            int at = symbols + i * 16;
            if (raw[at + 5] != section) continue;
            int offset = checked((int)(U64(at + 8) - frame.Address));
            Require(offset < size, "Invalid unwind symbol offset");
            int hit = offsets.BinarySearch(offset);
            if (hit >= 0) continue;
            int next = offsets[~hit - 1], text = Index(at);
            Require(text < length, "Invalid symbol name");
            int end = Array.IndexOf(raw, (byte)0, names + text, length - text);
            Require(raw[at + 4] == 14 && end >= 0 && Regex.IsMatch(
                Encoding.ASCII.GetString(raw, names + text, end - names - text), @"\Alreloc_anchor[0-9]+\z"),
                "Unrecognized unwind symbol");
            changes.Add(i, (offset, next));
            WriteUInt64LittleEndian(result.AsSpan(at + 8), checked(frame.Address + (ulong)next));
        }
        var used = new HashSet<int>();
        for (int j = 0; j < sections.Count; j++)
        {
            var s = sections[j];
            Bounds(s.Reloc, s.Count, 8, "Relocation table bounds");
            for (int k = 0; k < s.Count; k++)
            {
                int at = s.Reloc + 8 * k;
                uint tag = U32(at + 4);
                int index = (int)(tag & 0xffffff);
                if ((tag & 0x08000000) == 0 || !changes.TryGetValue(index, out var change)) continue;
                Require(j + 1 == section && tag >> 24 == 0x5c && k + 1 < s.Count, "Unknown anchor reference");
                int where = Index(at);
                uint pair = U32(at + 12);
                Require(where <= size - 4 && Index(at + 8) == where && pair >> 24 == 0xc &&
                    (pair & 0xffffff) < count, "Missing paired relocation");
                int addend = ReadInt32LittleEndian(raw.AsSpan(frame.Data + where));
                Require(change.Old - (long)addend == where, "Unexpected relative address");
                var data = result.AsSpan(frame.Data + where, 4);
                WriteInt32LittleEndian(data, change.New - where);
                Require(change.New - (long)ReadInt32LittleEndian(data) == where, "Relative address changed");
                used.Add(index);
            }
        }
        Require(used.SetEquals(changes.Keys), "Unreferenced anchor");
        return result;
    }
}
