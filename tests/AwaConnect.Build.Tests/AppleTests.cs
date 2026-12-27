namespace AwaConnect.Build.Tests;

public sealed class AppleTests
{
    static void Header(byte[] data, uint type, uint end, params string[] names)
    {
        uint length = (uint)(72 + names.Length * 80);
        Words(data, 0, 0xfeedfacf, Apple.X64, 3, type, type == 1 ? 2u : 4u, end - 32);
        Words(data, 32, 0x19, length);
        "__TEXT"u8.CopyTo(data.AsSpan(40));
        U32(data, 96, (uint)names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            int p = 104 + i * 80;
            Encoding.ASCII.GetBytes(names[i]).CopyTo(data, p);
            "__TEXT"u8.CopyTo(data.AsSpan(p + 16));
            U64(data, p + 32, 0x1000);
            U64(data, p + 40, type == 1 ? 48ul : 1ul);
            Words(data, p + 48, end + (uint)i, 3);
        }
    }
    const int Start = 208, Rel = Start + 48, Sym = Rel + 32;
    static byte[] Object(string name = "lreloc_anchor0", uint tag = 0x5c000001, uint addend = 0)
    {
        var text = Encoding.ASCII.GetBytes("\0lsection0\0" + name + "\0");
        var data = new byte[Sym + 32 + text.Length];
        Header(data, 1, Start, "__eh_frame");
        Words(data, 104 + 56, Rel, 4);
        Words(data, 184, 2, 24, Sym, 2, Sym + 32, (uint)text.Length);
        U32(data, Start, 12); U32(data, Start + 16, 12);
        Words(data, Start + 32, 12, 8, addend, unchecked((uint)-4));
        Words(data, Rel, 44, tag, 44, 0x0c000000, 40, tag, 40, 0x0c000000);
        Words(data, Sym, 1, 0x10e, 0x1000, 0, 11, 0x10e, 0x1028, 0);
        text.CopyTo(data, Sym + 32);
        return data;
    }
    static byte[] App(uint index, string unbox = "__unbox")
    {
        const int start = 624;
        byte[] data = new byte[start + 40];
        Header(data, 2, start, "__managedcode", unbox, ".dotnet_eh_table", "__eh_frame", "__unwind_info");
        Words(data, 504, 2, 24, start + 8, 1, start + 24, 1);
        Words(data, 528, 11, 80);
        Words(data, 584, start + 28, 1);
        Words(data, 608, 0x1d, 16, start + 32, 8);
        U32(data, start + 28, index);
        return data;
    }
    [Fact]
    public void AnchorAlignmentPreservesAllTargetsAndNeverMutatesItsSource()
    {
        var data = Object();
        var expected = Object();
        Words(expected, Start + 40, unchecked((uint)-8), unchecked((uint)-12));
        U64(expected, Sym + 24, 0x1020);
        var result = Apple.Align(data);
        Assert.Equal(expected, result);
        Assert.Equal(Object(), data);
        Assert.Equal(result, Apple.Align(result));
    }
    [Fact]
    public void OnlyKnownIntelAnchorLayoutsAreConverted()
    {
        foreach (byte[] broken in new[] { Object("published_symbol"), Object(tag: 0x1c000001), Object(addend: 1), Object()[..^5] })
            Reject(() => Apple.Align(broken));
    }
    [Fact]
    public void DistributionRejectsMissingSectionsSignatureAndBadIndirectIndices()
    {
        Apple.Verify(App(0), "osx-x64");
        Apple.Verify(App(0x80000000), "osx-x64");
        foreach (uint index in new uint[] { 1, 23400512, 0xffffffff })
            Assert.Contains("indirect symbol", Assert.Throws<InvalidDataException>(() => Apple.Verify(App(index), "osx-x64")).Message);
        Reject(() => Apple.Verify(App(0), "osx-arm64"));
        Reject(() => Apple.Verify(App(0, "__other"), "osx-x64"));
        Reject(() => Apple.Verify(App(0)[..^1], "osx-x64"));
    }
}
