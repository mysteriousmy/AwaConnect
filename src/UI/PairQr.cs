using System.Buffers.Text;
using System.IO.Compression;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using FormatException = System.FormatException;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace AwaConnect.UI;

// A QR code is just a reversible carrier. Never parse or reserialize the signed
// JSON here. The agent still verifies the original awapair1 bytes and signature.
internal static class PairQr
{
    private const string FilePrefix = "awapair1.";
    private const string CodePrefix = "awaqr1.";
    private const string SharePrefix = "awashare1.";
    private const int MaxBody = 12 * 1024;
    internal const int MaxText = 16 * 1024;
    internal const int MaxCode = 2953; // QR version 40, byte mode, L
    internal const int MaxImageBytes = 8 * 1024 * 1024;
    private const int MaxPixels = 12_800_000;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    private static int Separator(string text, int start)
    {
        int dot = text.LastIndexOf('.');
        if (dot <= start || dot == text.Length - 1 || text.Length - dot > 129 ||
            text.AsSpan(start, dot - start).IndexOfAnyExcept(Alphabet) >= 0 ||
            text.AsSpan(dot + 1).IndexOfAnyExcept(Alphabet) >= 0)
            throw new FormatException();
        return dot;
    }

    internal static string Pack(string document)
    {
        if (document.Length > MaxText || !document.StartsWith(FilePrefix, StringComparison.Ordinal))
            throw new FormatException();
        int dot = Separator(document, FilePrefix.Length);
        var encoded = document.AsSpan(FilePrefix.Length, dot - FilePrefix.Length);
        byte[] json = Base64Url.DecodeFromChars(encoded);
        if (!encoded.SequenceEqual(Base64Url.EncodeToString(json))) throw new FormatException();
        string text = string.Concat(CodePrefix, Deflate(json), document.AsSpan(dot));
        if (text.Length > MaxCode) throw new InvalidDataException();
        return text;
    }

    private static string Deflate(byte[] json)
    {
        using var compressed = new MemoryStream(json.Length);
        using (var encoder = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            encoder.Write(json);
        return Base64Url.EncodeToString(compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
    }

    // A preset can have multiple mappings. Compress the existing payload,
    // including every revision and route, without reserializing any JSON.
    internal static string PackShare(string raw)
    {
        if (raw.Length is <=5 or >8192 || !(raw.StartsWith("awa1.",StringComparison.Ordinal) ||
            raw.StartsWith("awa2.",StringComparison.Ordinal))) throw new FormatException();
        var json=Base64Url.DecodeFromChars(raw.AsSpan(5));
        if (!raw.AsSpan(5).SequenceEqual(Base64Url.EncodeToString(json)))throw new FormatException();
        if (raw.Length<=640)return raw;
        return SharePrefix+raw[3]+"."+Deflate(json);
    }

    internal static string UnpackShare(string text)
    {
        int start=SharePrefix.Length;
        if(text.Length>MaxCode || text.Length<=start+2 || !text.StartsWith(SharePrefix,StringComparison.Ordinal) ||
           text[start] is not ('1' or '2') || text[start+1]!='.')throw new FormatException();
        var raw="awa"+text[start]+"."+Inflate(text.AsSpan(start+2),6144);
        if(raw.Length>8192)throw new FormatException();
        return raw;
    }

    internal static string Unpack(string text)
    {
        if (text.Length > MaxText) throw new FormatException();
        if (text.StartsWith(FilePrefix, StringComparison.Ordinal))
        {
            Separator(text, FilePrefix.Length);
            return text;
        }
        if (text.Length > MaxCode || !text.StartsWith(CodePrefix, StringComparison.Ordinal))
            throw new FormatException();
        int dot = Separator(text, CodePrefix.Length);
        string document = string.Concat(FilePrefix, Inflate(text.AsSpan(CodePrefix.Length, dot - CodePrefix.Length),MaxBody), text.AsSpan(dot));
        if (document.Length > MaxText) throw new FormatException();
        return document;
    }

    private static string Inflate(ReadOnlySpan<char> encoded,int limit)
    {
        byte[] compressed = Base64Url.DecodeFromChars(encoded);
        if (!encoded.SequenceEqual(Base64Url.EncodeToString(compressed))) throw new FormatException();
        // One bounded frame only. Reject incomplete streams, expansion past
        // the agent's cap and any trailing bytes, including a second frame.
        using var input = new FrameInput(compressed);
        var json = new byte[limit + 1];
        int size;
        try
        {
            using var decoder = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
            size = decoder.ReadAtLeast(json, json.Length, throwOnEndOfStream: false);
        }
        catch (InvalidDataException) { throw new FormatException(); }
        if (size==0 || size>limit || input.Position != input.Length) throw new FormatException();
        return Base64Url.EncodeToString(json.AsSpan(0, size));
    }

    // DeflateStream may read ahead and may treat an unexpected EOF as
    // success. Supply the last checksum byte separately and reject any
    // request for more input. A trailing suffix leaves that last byte unread.
    private sealed class FrameInput(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            int left = (int)(Length - Position);
            if (left == 0) throw new InvalidDataException();
            return base.Read(buffer, offset, Math.Min(count, Math.Max(1, left - 1)));
        }
    }

    internal static BitMatrix Encode(string document) => EncodeText(Pack(document));

    internal static BitMatrix EncodeText(string text)
    {
        if (text.Length is 0 or >MaxCode || text.Any(c=>c is <'!' or >'~'))throw new InvalidDataException();
        return new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.MARGIN] = 4,
            [EncodeHintType.ERROR_CORRECTION] = text.Length <= 2331 ? ErrorCorrectionLevel.M : ErrorCorrectionLevel.L
        });
    }

    // Keep four white modules all around, even in dark mode. Saved images
    // use whole, opaque pixels and are independent of the screen's DPI.
    internal static Bitmap Render(BitMatrix code, int scale)
    {
        var image = new Bitmap(new PixelSize(code.Width * scale, code.Height * scale));
        for (int y = 0; y < code.Height; ++y)
        {
            var row = image.GetRow(y * scale);
            row.Fill(255);
            for (int x = 0; x < code.Width; ++x)
                if (code[x, y])
                    for (int n = 0; n < scale; ++n)
                        row.Slice((x * scale + n) * 4, 3).Clear();
            for (int n = 1; n < scale; ++n) row.CopyTo(image.GetRow(y * scale + n));
        }
        image.Invalidate();
        return image;
    }

    internal static string ReadImage(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxImageBytes ||
            ImageDecoder.DetectFormat(bytes) is not (ImageFormat.Png or ImageFormat.Jpeg))
            throw new InvalidDataException();
        using var image = ImageDecoder.Decode(bytes, MaxPixels);
        return ReadImage(image);
    }

    internal static string ReadImage(Bitmap image)
    {
        int w = image.Width, h = image.Height;
        if (w < 48 || h < 48 || (long)w * h > MaxPixels || Math.Max(w, h) > 8192)
            throw new InvalidDataException();
        var luma = new byte[w * h];
        bool bgra = image.Format == PixelFormat.Bgra8888;
        for (int y = 0; y < h; y++)
        {
            var row = image.GetRow(y);
            for (int x = 0; x < w; x++)
            {
                int i = 4 * x;
                // Composite premultiplied pixels onto white.
                int r = row[i + (bgra ? 2 : 0)], g = row[i + 1], b = row[i + (bgra ? 0 : 2)];
                luma[y * w + x] = (byte)Math.Min(255, 255 - row[i + 3] + ((77 * r + 150 * g + 29 * b) >> 8));
            }
        }
        return ReadFrame(luma, w, h, true) ?? throw new FormatException();
    }

    private static readonly Dictionary<DecodeHintType,object> Thorough = new() { [DecodeHintType.TRY_HARDER] = true };

    // One reader per camera worker. Copy the Y plane at native resolution
    // before returning the camera slot. The square also leaves room for the
    // quiet zone outside the viewfinder. Periodically search the whole frame
    // for large or off-centre codes. Never treat row padding as image data.
    internal sealed class CameraReader
    {
        // PlanarYUVLuminanceSource allocates a second width × height plane.
        // ZXing only needs the greyscale bytes we already own. In contrast,
        // each binarizer must be new as it caches the last frame's bit matrix.
        private sealed class Plane(int width, int height) : LuminanceSource(width, height)
        {
            public override byte[] Matrix { get; } = new byte[width * height];
            public override byte[] getRow(int y, byte[]? row)
            {
                if (row == null || row.Length < Width) row = new byte[Width];
                Matrix.AsSpan(y * Width, Width).CopyTo(row);
                return row;
            }
        }

        private readonly QRCodeReader reader = new();
        private Plane? center, full, current;
        private int phase;

        internal bool Capture(ReadOnlySpan<byte> pixels, int w, int h, int stride)
        {
            current = null;
            if (w < 48 || h < 48 || w > 1920 || h > 1920 || stride < w || stride > 4096 ||
                (long)(h - 1) * stride + w > pixels.Length) return false;
            phase = (phase + 1) & 3;
            int side = Math.Max(48, Math.Min(w,h) * 9 / 10);
            int width = phase == 0 ? w : side;
            int height = phase == 0 ? h : side;
            ref var plane = ref (phase == 0 ? ref full : ref center);
            if (plane == null || plane.Width != width || plane.Height != height) plane = new Plane(width, height);
            current = plane;
            byte[] target = plane.Matrix;
            int first = ((h - height) / 2) * stride + (w - width) / 2;
            if (width == stride) pixels[..target.Length].CopyTo(target);
            else
                for (int row = 0; row < height; ++row)
                    pixels.Slice(first + row * stride, width).CopyTo(target.AsSpan(row * width, width));
            return true;
        }

        internal string? Decode()
        {
            if (current == null) return null;
            var bitmap = new BinaryBitmap(new HybridBinarizer(current));
            return reader.decode(bitmap, phase is 0 or 2 ? Thorough : null)?.Text;
        }
    }

    internal static string? ReadFrame(byte[] luma, int w, int h, bool screenshot)
    {
        if (w < 48 || h < 48 || (long)w * h > Math.Min(luma.Length, MaxPixels)) return null;
        var source = new PlanarYUVLuminanceSource(luma, w, h, 0, 0, w, h, false);
        var bitmap = new BinaryBitmap(new HybridBinarizer(source));
        var reader = new QRCodeReader();
        Result? result = null;
        if (screenshot && w == h)
            result = reader.decode(bitmap, new Dictionary<DecodeHintType, object> { [DecodeHintType.PURE_BARCODE] = true });
        if (screenshot && result == null)
            result = ReadPanel(luma,w,h,reader);
        result ??= reader.decode(bitmap, Thorough);
        return result?.Text;
    }

    // A high-version QR on a full desktop screenshot can have many false
    // finder patterns. Try the square underneath a horizontal white margin
    // before looking for arbitrarily oriented codes. Only the QR decoder
    // decides if a candidate is valid. Bound both the scan and retries.
    private static Result? ReadPanel(byte[] pixels,int w,int h,QRCodeReader reader)
    {
        const int min = 80, pad = 3;
        int attempts = 0;
        for (int y = pad; y <= h-min-pad; ++y)
        {
            var above = pixels.AsSpan((y-1)*w,w);
            var row = pixels.AsSpan(y*w,w);
            int x = 0;
            while (x <= w-min)
            {
                int skip = above[x..].IndexOfAnyInRange((byte)210,byte.MaxValue);
                if (skip < 0) break;
                int start = x+skip;
                int span = above[start..].IndexOfAnyInRange((byte)0,(byte)209);
                if (span < 0) span = w-start;
                x = start+span;
                if (span < min) continue;
                var edge = row.Slice(start,span);
                int left = edge.IndexOfAnyInRange((byte)0,(byte)72);
                int right = edge.LastIndexOfAnyInRange((byte)0,(byte)72);
                int side = right-left+1;
                if (left < pad || right >= span-pad || side < min || y+side+pad > h) continue;
                left += start;
                // Check the three outer corners and the lower quiet zone.
                if (pixels[(y+side-1)*w+left] > 72 || pixels[(y+side+1)*w+left] < 210) continue;
                int size = side+pad*2;
                var crop = new PlanarYUVLuminanceSource(pixels,w,h,left-pad,y-pad,size,size,false);
                var result = reader.decode(new BinaryBitmap(new HybridBinarizer(crop)),
                    new Dictionary<DecodeHintType, object> { [DecodeHintType.PURE_BARCODE] = true });
                if (result != null || ++attempts >= 4) return result;
            }
        }
        return null;
    }
}
