using System.Buffers.Text;
using System.IO.Compression;
using System.Text;
using AwaConnect.UI;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using Xunit;

namespace AwaConnect.Tests;

public sealed class PairQrTests
{
    // Opaque bytes only. Signature checking still belongs to the agent.
    private static string Document(int bytes)
    {
        byte[] body=new byte[bytes],signature=new byte[64];
        var random=new Random(42);
        random.NextBytes(body);
        random.NextBytes(signature);
        return $"awapair1.{Base64Url.EncodeToString(body)}.{Base64Url.EncodeToString(signature)}";
    }

    private static string Encode(string text)=>Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));

    private static ScanPayload ReadImage(string text)
    {
        using var bmp=PairQr.Render(PairQr.EncodeText(text),4);
        return ScanPayload.Read(PairQr.ReadImage(PngCodec.Encode(bmp))!);
    }

    [Fact]
    public void CenterAndInvitationKeepTheOriginalFieldsAndNoPassword()
    {
        const string address="https://home.example:7443";
        string card=Encode("""{"endpoint":"https://home.example:7443","root":"YWJj"}""");
        Assert.Equal(new ScanPayload(ScanKind.Center,address),ScanPayload.Read(address));
        Assert.Equal(new ScanPayload(ScanKind.Center,"awacenter1."+card,"home_1"),
            ReadImage("awalogin1."+Encode("home_1")+"."+card));
        string ticket=$$"""{"version":1,"endpoint":"{{address}}","root":"YWJj","token":"{{new string('b',64)}}","expires":1893456000}""";
        var scanned=ReadImage("awainvite1."+Encode(ticket));
        Assert.Equal(ScanKind.Invitation,scanned.Kind);
        Assert.Equal(address,Invitation.Preview(scanned.Value).Ticket.Endpoint);
        Assert.Equal(ticket,scanned.Value);
        Assert.Throws<FormatException>(()=>ScanPayload.Read("awalogin1."+Encode("home\nother")+"."+card));
        Assert.Throws<FormatException>(()=>ScanPayload.Read("awalogin1."+Encode("home")+"."+card+".secret"));
    }

    [Fact]
    public void CodesKeepFullInstanceDeviceAndLeadingZeroes()
    {
        string center=new('c',64),device=new('d',64);
        string suffix="."+center+"."+device;
        Assert.Equal(new ScanPayload(ScanKind.Verification,"",Center:center,Device:device),
            ReadImage("awaverify1"+suffix));
        foreach(var (prefix,kind) in new[]{("awaapprove1",ScanKind.Approval),("awatransfer1",ScanKind.Transfer)})
        {
            Assert.Equal(new ScanPayload(kind,"00123456",Center:center,Device:device),
                ReadImage(prefix+suffix+".00123456"));
            Assert.Throws<FormatException>(()=>ScanPayload.Read(prefix+suffix+".0012345"));
            Assert.Throws<FormatException>(()=>ScanPayload.Read(prefix+suffix+".００１２３４５６"));
            Assert.Throws<FormatException>(()=>ScanPayload.Read(prefix+suffix[..^1]+".00123456"));
        }
        string helper="awahelp1."+Encode("helper");
        Assert.Equal(new ScanPayload(ScanKind.Helper,helper),ReadImage(helper));
    }

    [Fact]
    public void CompressedBundlesPreserveAllMappingsAndBoundExpansion()
    {
        string small="awa1."+Encode("单个映射");
        Assert.Equal(new ScanPayload(ScanKind.Share,small),ReadImage(PairQr.PackShare(small)));
        string payload=string.Join(",",Enumerable.Range(0,7).Select(i=>i+new string('a',420)));
        string bundle="awa2."+Encode(payload);
        Assert.True(bundle.Length>PairQr.MaxCode);
        string packed=PairQr.PackShare(bundle);
        Assert.StartsWith("awashare1.2.",packed);
        Assert.Equal(new ScanPayload(ScanKind.Share,bundle),ReadImage(packed));
        Assert.Throws<FormatException>(()=>ScanPayload.Read(packed.Replace("awashare1.2.","awashare1.3.")));
        Assert.Throws<FormatException>(()=>ScanPayload.Read(packed[..^2]));
        using var compressed=new MemoryStream();
        using(var stream=new ZLibStream(compressed,CompressionLevel.Fastest,true))
            stream.Write(new byte[6145]);
        Assert.Throws<FormatException>(()=>ScanPayload.Read("awashare1.2."+Base64Url.EncodeToString(compressed.ToArray())));
    }

    [Theory]
    [InlineData("https://home.example/login?token=abc")]
    [InlineData("https://owner:password@home.example")]
    [InlineData("javascript:alert(1)")]
    [InlineData("awaverify1.1234.abcd")]
    [InlineData("awainvite1.??")]
    [InlineData("awalogin1.YWJj.")]
    public void UnknownOrUnscopedInputCannotDispatch(string text)
    {
        Assert.Throws<FormatException>(()=>ScanPayload.Read(text));
        Assert.Throws<FormatException>(()=>ScanPayload.Read("awa1."+new string('a',PairQr.MaxCode)));
    }

    [Theory]
    [InlineData(380,2)]
    [InlineData(1350,5)]
    [InlineData(1900,3)]
    public void QrPreservesExactDocumentAcrossImageSizes(int size,int scale)
    {
        string doc=Document(size);
        Assert.Equal(doc,PairQr.Unpack(doc));
        var code=PairQr.Encode(doc);
        using var image=PairQr.Render(code,scale);
        var text=PairQr.ReadImage(PngCodec.Encode(image));
        Assert.StartsWith("awaqr1.",text);
        Assert.Equal(doc,PairQr.Unpack(text));
        // Place the code away from the center of a dark screenshot.
        using var screenshot=new Bitmap(new PixelSize(image.Width+320,image.Height+184));
        for(int y=0;y<screenshot.Height;y++)
        {
            var row=screenshot.GetRow(y);
            row.Clear();
            for(int x=3;x<row.Length;x+=4)row[x]=255;
            if(y>=100 && y<100+image.Height) image.GetRow(y-100).CopyTo(row[(71*4)..]);
        }
        Assert.Equal(text,PairQr.ReadImage(screenshot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CameraReadsRotatedDenseCodeWithPaddedRowsAndClearsOldResults(bool offCenter)
    {
        var expected=PairQr.Pack(Document(1100));
        var code=PairQr.EncodeText(expected);
        const int w=1920,h=1080,stride=1984,scale=4;
        int side=code.Width*scale,left=offCenter?8:(w-side)/2,top=(h-side)/2;
        var y=new byte[stride*(h-1)+w];
        Array.Fill(y,(byte)120);
        for(int row=0;row<side;row++)
            for(int x=0;x<side;x++)
                y[(top+row)*stride+left+x]=code[(side-row-1)/scale,x/scale]?(byte)14:(byte)236;
        var decoder=new PairQr.CameraReader();
        for(int frame=1;frame<=4;frame++)
        {
            Assert.True(decoder.Capture(y,w,h,stride));
            Assert.Equal(offCenter&&frame<4?null:expected,decoder.Decode());
        }
        Array.Clear(y);
        Assert.True(decoder.Capture(y,w,h,stride));
        Assert.Null(decoder.Decode());
        Assert.False(decoder.Capture(y.AsSpan(1),w,h,stride));
        Assert.False(decoder.Capture(y,w,h,w-1));
        Assert.Null(decoder.Decode());
    }

    [Fact]
    public void CameraReadsLumaAndRefusesTruncatedFrames()
    {
        var doc=Document(540);
        using var bmp=PairQr.Render(PairQr.Encode(doc),5);
        var pixels=new byte[bmp.Width*bmp.Height];
        for(int y=0;y<bmp.Height;y++)
        {
            var row=bmp.GetRow(y);
            for(int x=0;x<bmp.Width;x++)pixels[y*bmp.Width+x]=row[x*4];
        }
        Assert.Equal(PairQr.Pack(doc),PairQr.ReadFrame(pixels,bmp.Width,bmp.Height,false));
        Assert.Null(PairQr.ReadFrame(pixels,bmp.Width,bmp.Height+1,false));
    }

    [Fact]
    public void RejectsIncompleteAndTrailingDataAndExcessiveExpansion()
    {
        var parts=PairQr.Pack(Document(200)).Split('.');
        byte[] frame=Base64Url.DecodeFromChars(parts[1]);
        void Reject(byte[] bytes) => Assert.Throws<FormatException>(() =>
            PairQr.Unpack($"awaqr1.{Base64Url.EncodeToString(bytes)}.{parts[2]}"));
        Reject(frame[..^1]);
        Reject([..frame,1]);
        Reject([..frame,..frame]);
        frame[^1]^=1;
        Reject(frame);
        using var compressed=new MemoryStream();
        using(var stream=new ZLibStream(compressed,CompressionLevel.Fastest,true))
            stream.Write(new byte[128*1024]);
        Reject(compressed.ToArray());
    }

    [Fact]
    public void RefusesNonPairInputAndKeepsFileFallbackForLargeDocuments()
    {
        Assert.Throws<FormatException>(()=>PairQr.Unpack("https://example.org/"));
        Assert.Throws<FormatException>(()=>PairQr.Unpack("awaqr1.invalid.??"));
        Assert.Throws<FormatException>(()=>PairQr.Unpack("awapair1."+new string('a',PairQr.MaxText)+".sig"));
        Assert.Throws<InvalidDataException>(()=>PairQr.ReadImage(new byte[]{1,2,3}));
        Assert.Throws<InvalidDataException>(()=>PairQr.ReadImage(new byte[PairQr.MaxImageBytes+1]));
        string doc=Document(3800);
        Assert.Throws<InvalidDataException>(()=>PairQr.Pack(doc));
        Assert.Equal(doc,PairQr.Unpack(doc));
    }
}
