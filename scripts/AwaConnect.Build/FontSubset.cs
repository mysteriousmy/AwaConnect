using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Build;

// This tool runs only when refreshing the checked-in Web console fonts.
// The product and normal CI builds do not need a system font or HarfBuzz.
internal static partial class FontSubset
{
    const string Source = "b76b0433203017ca80401b2ee0dd69350349871c4b19d504c34dbdd80541690a";
    const string HB = "libharfbuzz.so.0", Subset = "libharfbuzz-subset.so.0";

    sealed class Blob() : SafeHandle(0, true)
    {
        public override bool IsInvalid => handle == 0;
        protected override bool ReleaseHandle() { hb_blob_destroy(handle); return true; }
    }
    sealed class Face() : SafeHandle(0, true)
    {
        public override bool IsInvalid => handle == 0;
        protected override bool ReleaseHandle() { hb_face_destroy(handle); return true; }
    }
    sealed class Input() : SafeHandle(0, true)
    {
        public override bool IsInvalid => handle == 0;
        protected override bool ReleaseHandle() { hb_subset_input_destroy(handle); return true; }
    }
    [LibraryImport(HB, StringMarshalling = StringMarshalling.Utf8)] private static partial Blob hb_blob_create_from_file_or_fail(string path);
    [LibraryImport(HB)] private static partial void hb_blob_destroy(nint blob);
    [LibraryImport(HB)] private static partial nint hb_blob_get_data(Blob blob, out uint length);
    [LibraryImport(HB)] private static partial Face hb_face_create(Blob blob, uint index);
    [LibraryImport(HB)] private static partial void hb_face_destroy(nint face);
    [LibraryImport(HB)] private static partial Blob hb_face_reference_blob(Face face);
    [LibraryImport(HB)] private static partial void hb_set_clear(nint set);
    [LibraryImport(HB)] private static partial void hb_set_add(nint set, uint code);
    [LibraryImport(Subset)] private static partial Input hb_subset_input_create_or_fail();
    [LibraryImport(Subset)] private static partial void hb_subset_input_destroy(nint input);
    [LibraryImport(Subset)] private static partial nint hb_subset_input_set(Input input, int kind);
    [LibraryImport(Subset)] private static partial void hb_subset_input_set_flags(Input input, uint flags);
    [LibraryImport(Subset)] private static partial Face hb_subset_or_fail(Face face, Input input);

    public static void Generate(string? source)
    {
        source ??= "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc";
        Require(ShaFile(source) == Source, "Expected Noto Sans CJK Regular 2.004 OTC");
        HashSet<int> ascii = [.. Enumerable.Range(0x20, 95), 0x2026];
        HashSet<int> basic = [.. ascii, .. Enumerable.Range(0xa0, 96)];
        foreach (string file in Directory.EnumerateFiles(Combine(Root, "src", "UI"), "*.cs"))
            foreach (var rune in File.ReadAllText(file).EnumerateRunes())
                if (rune.Value > 127) basic.Add(rune.Value);
        foreach (char ch in "•●…−←→家工作站书房主机移动路由器临时节点实验服务器号卧室办公室笔记本电脑客厅客人文件台式网关设备")
            basic.Add(ch);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gb = Encoding.GetEncoding(936);
        var names = new HashSet<int>();
        for (int a = 0xb0; a < 0xf8; a++)
            for (int b = 0xa1; b <= 0xfe; b++)
            {
                // The five unused level-one GB2312 slots are private-use in CP936.
                if (a == 0xd7 && b >= 0xfa) continue;
                string entry = gb.GetString([(byte)a, (byte)b]);
                if (entry is [>= '\u4e00' and <= '\u9fff']) names.Add(entry[0]);
            }
        Require(names.Count == 6763, "Incomplete GB2312 repertoire");
        names.ExceptWith(basic);
        using var ttc = hb_blob_create_from_file_or_fail(source);
        Require(!ttc.IsInvalid, "Cannot load font collection");
        Save(ttc, "Console", basic);
        Save(ttc, "Names", names);
        Save(ttc, "Mono", ascii);
    }

    private static void Save(Blob ttc, string name, HashSet<int> codes)
    {
        using var face = hb_face_create(ttc, name == "Mono" ? 7u : 2u);
        using var options = hb_subset_input_create_or_fail();
        Require(!face.IsInvalid && !options.IsInvalid, "Cannot allocate font subset");
        hb_subset_input_set_flags(options, 1); // NO_HINTING
        hb_set_clear(hb_subset_input_set(options, 6)); // LAYOUT_FEATURE_TAG
        var ids = hb_subset_input_set(options, 4);
        hb_set_clear(ids);
        foreach (uint id in new uint[] { 0, 1, 2, 3, 4, 5, 6, 13, 14 }) hb_set_add(ids, id);
        var unicode = hb_subset_input_set(options, 1);
        foreach (int code in codes) hb_set_add(unicode, (uint)code);
        using var result = hb_subset_or_fail(face, options);
        Require(!result.IsInvalid, "Font subsetting failed");
        using var blob = hb_face_reference_blob(result);
        var ptr = hb_blob_get_data(blob, out uint length);
        Require(ptr != 0 && length is > 0 and < 16_000_000, "Invalid subset");
        var data = new byte[length];
        Marshal.Copy(ptr, data, 0, data.Length);
        GC.KeepAlive(blob);
        string target = Combine(Root, "src", "Browser", "wwwroot", "fonts", name + ".otf");
        Atomic(target, Rename(data, "AwaConnect " + name, name == "Mono" ? "Noto Sans Mono CJK SC" : "Noto Sans CJK SC"));
    }

    // HarfBuzz's name-override API is experimental and missing from some
    // distributions. Preserve the original copyright, license and version.
    private static byte[] Names(ReadOnlySpan<byte> table, string family, string original)
    {
        int count = ReadUInt16BigEndian(table[2..]), offset = ReadUInt16BigEndian(table[4..]);
        Require(ReadUInt16BigEndian(table) == 0, "Unknown name table format");
        using var names = new MemoryStream();
        byte[] header = table[..offset].ToArray();
        bool matched = false;
        for (int i = 0; i < count; i++)
        {
            Span<byte> entry = header.AsSpan(6 + 12 * i, 12);
            int id = ReadUInt16BigEndian(entry[6..]);
            byte[] old = table.Slice(offset + ReadUInt16BigEndian(entry[10..]), ReadUInt16BigEndian(entry[8..])).ToArray();
            Require(ReadUInt16BigEndian(entry) is 0 or 3, "Unexpected font name encoding");
            if (id == 1 && Encoding.BigEndianUnicode.GetString(old) == original) matched = true;
            byte[] value = id switch
            {
                1 => Encoding.BigEndianUnicode.GetBytes(family),
                3 or 4 => Encoding.BigEndianUnicode.GetBytes(family + " Regular"),
                6 => Encoding.BigEndianUnicode.GetBytes(family.Replace(" ", "") + "-Regular"),
                _ => old
            };
            WriteUInt16BigEndian(entry[8..], checked((ushort)value.Length));
            WriteUInt16BigEndian(entry[10..], checked((ushort)names.Length));
            names.Write(value);
        }
        Require(matched, "Unexpected Noto collection face");
        return [.. header, .. names.ToArray()];
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i += 4) sum = unchecked(sum + ReadUInt32BigEndian(data[i..]));
        return sum;
    }
    private static byte[] Rename(byte[] font, string family, string original)
    {
        int count = ReadUInt16BigEndian(font.AsSpan(4)), head = 0;
        byte[] header = font[..(12 + count * 16)];
        using var output = new MemoryStream();
        output.Write(header);
        for (int i = 0; i < count; i++)
        {
            var row = header.AsSpan(12 + i * 16, 16);
            var tag = Encoding.ASCII.GetString(row[..4]);
            var table = font.AsSpan((int)ReadUInt32BigEndian(row[8..]), (int)ReadUInt32BigEndian(row[12..]));
            if (tag == "name") table = Names(table, family, original);
            if (tag == "head") { head = (int)output.Position; table.Slice(8, 4).Clear(); }
            int length = table.Length;
            var padded = new byte[(length + 3) & ~3];
            table.CopyTo(padded);
            WriteUInt32BigEndian(row[4..], Checksum(padded));
            WriteUInt32BigEndian(row[8..], (uint)output.Position);
            WriteUInt32BigEndian(row[12..], (uint)length);
            output.Write(padded);
        }
        Require(head > 0, "No font header");
        output.Position = 0;
        output.Write(header);
        byte[] result = output.ToArray();
        WriteUInt32BigEndian(result.AsSpan(head + 8), unchecked(0xb1b0afba - Checksum(result)));
        return result;
    }
}
