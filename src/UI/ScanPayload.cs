using System.Buffers.Text;
using System.Text;

namespace AwaConnect.UI;

internal enum ScanKind { Any, Pair, Center, Invitation, Share, Helper, Verification, Approval, Transfer }

// A QR is untrusted input. Dispatch only known, bounded types. The destination
// still validates the signature, center/peer binding and local authorization.
internal sealed record ScanPayload(ScanKind Kind,string Value,string Account="",string Center="",string Device="")
{
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static string Decode(string value)
    {
        byte[] decoded=Base64Url.DecodeFromChars(value);
        if(decoded.Length==0 || Base64Url.EncodeToString(decoded)!=value)throw new FormatException();
        return StrictUtf8.GetString(decoded);
    }

    internal static ScanPayload Read(string raw)
    {
        if(raw.Length is 0 or >PairQr.MaxCode)throw new FormatException();
        string text=raw.Trim();
        if(text.StartsWith("awaqr1.",StringComparison.Ordinal) || text.StartsWith("awapair1.",StringComparison.Ordinal))
            return new(ScanKind.Pair,text);
        if(text.StartsWith("awashare1.",StringComparison.Ordinal))
            return new(ScanKind.Share,PairQr.UnpackShare(text));
        if(text.StartsWith("awa1.",StringComparison.Ordinal) || text.StartsWith("awa2.",StringComparison.Ordinal))
            return new(ScanKind.Share,text);
        if(text.StartsWith("awahelp1.",StringComparison.Ordinal))return new(ScanKind.Helper,text);
        if(text.StartsWith("awacenter1.",StringComparison.Ordinal) || WireFormat.Origin(text)!=null)
            return new(ScanKind.Center,text);
        if(text.StartsWith("awainvite1.",StringComparison.Ordinal))
            return new(ScanKind.Invitation,Decode(text["awainvite1.".Length..]));
        string[] parts=text.Split('.',5);
        if(parts is ["awalogin1",var encoded,var card] && card.Length>0)
        {
            string account=Decode(encoded);
            if(account.Length is <3 or >48 || !char.IsAsciiLetterOrDigit(account[0]) ||
                account.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                throw new FormatException();
            return new(ScanKind.Center,"awacenter1."+card,account);
        }
        if(parts.Length is 3 or 4 && WireFormat.IsHex(parts[1],64) && WireFormat.IsHex(parts[2],64))
        {
            if(parts.Length==3 && parts[0]=="awaverify1")return new(ScanKind.Verification,"",Center:parts[1],Device:parts[2]);
            if(parts.Length==4 && parts[3].Length==8 && parts[3].All(char.IsAsciiDigit))
            {
                if(parts[0]=="awaapprove1")return new(ScanKind.Approval,parts[3],Center:parts[1],Device:parts[2]);
                if(parts[0]=="awatransfer1")return new(ScanKind.Transfer,parts[3],Center:parts[1],Device:parts[2]);
            }
        }
        throw new FormatException();
    }
}
