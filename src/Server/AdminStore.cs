using System.Security.Cryptography;
using System.Text;

namespace AwaConnect.Server;

internal sealed record DeviceLabel(string Id, string Group, string Note);
internal sealed record OwnerChange(string Title, string Account, string Password, string Proof, bool UseCode);

internal static class Owner
{
    private const int Rounds = 600_000;
    private const string Format = "pbkdf2-sha256$600000$";

    internal static void ValidateTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || title != title.Trim() || title.Length > 48 ||
            title.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new ArgumentException("站点标题格式不正确");
    }

    internal static void Validate(string title, string account)
    {
        ValidateTitle(title);
        if (account is not { Length: >= 3 and <= 48 } || !char.IsAsciiLetterOrDigit(account[0]) ||
            account.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("管理员账号格式不正确");
    }

    internal static string Protect(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.EnumerateRunes().Count() is < 15 or > 128 ||
            password.Any(char.IsControl))
            throw new ArgumentException("密码长度须为 15 至 128 个字符");
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Rounds, HashAlgorithmName.SHA256, 32);
        try { return Format + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash); }
        finally { CryptographicOperations.ZeroMemory(hash); }
    }

    internal static bool Verify(string? password, string encoded)
    {
        if (password is not { Length: >= 1 and <= 256 } || !encoded.StartsWith(Format, StringComparison.Ordinal))
            return false;
        var parts = encoded[Format.Length..].Split('$');
        Span<byte> salt = stackalloc byte[16], expected = stackalloc byte[32], actual = stackalloc byte[32];
        if (parts.Length != 2 || !Convert.TryFromBase64String(parts[0], salt, out int s) || s != 16 ||
            !Convert.TryFromBase64String(parts[1], expected, out int n) || n != 32) return false;
        Rfc2898DeriveBytes.Pbkdf2(password.AsSpan(), salt, actual, Rounds, HashAlgorithmName.SHA256);
        bool valid = CryptographicOperations.FixedTimeEquals(actual, expected);
        CryptographicOperations.ZeroMemory(expected);
        CryptographicOperations.ZeroMemory(actual);
        return valid;
    }
}

internal sealed partial class Registry
{
    internal void ResetAdmin(bool enabled) => database.Write(db =>
    {
        db.Delete<AccessRow>().Where(a => a.Slot == 1).ExecuteAffrows();
        if (enabled) db.Insert(new AccessRow());
    });

    internal string AdminCode()
    {
        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        database.Write(db =>
        {
            if (db.Update<AccessRow>().Set(a => a.Code, Hash(code)).Set(a => a.Until, Wire.Now + 90)
                .Where(a => a.Slot == 1).ExecuteAffrows() != 1)
                throw new InvalidOperationException("请先启动中心管理后台");
            db.Audit("admin_code");
        });
        return code;
    }

    private static bool ValidCode(AccessRow access, string? code) =>
        Wire.IsHex(code, 32) && access.Until > Wire.Now && access.Until <= Wire.Now + 90 && access.Code == Hash(code!);

    private static bool ValidToken(AccessRow? access, string? token) =>
        access != null && Wire.IsHex(token, 64) && access.Expires > Wire.Now &&
        access.Expires <= Wire.Now + 1800 && access.Session == Hash(token!);

    internal AdminSession? Login(string? code) => Wire.IsHex(code, 32) ? StartSession(code, null) : null;

    internal AdminSession? LoginPassword(string? account, string? password)
    {
        var site = Site;
        // Verify before comparing the account, outside the database write lock.
        if (!Owner.Verify(password, site.Credential) || site.Account != account) return null;
        return StartSession(null, site);
    }

    private AdminSession? StartSession(string? code, SiteRow? verified) => database.Write<AdminSession?>(db =>
    {
        var access = db.Select<AccessRow>().Where(a => a.Slot == 1).First();
        if (access == null) return null;
        if (verified == null)
        {
            if (!ValidCode(access, code)) return null;
        }
        else
        {
            var site = db.Select<SiteRow>().Where(x => x.Slot == 1).First();
            if (site.Credential != verified.Credential || site.Account != verified.Account) return null;
        }
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        long expires = Wire.Now + 1800;
        db.Update<AccessRow>().Set(a => a.Code, "").Set(a => a.Until, 0L)
            .Set(a => a.Session, Hash(token)).Set(a => a.Expires, expires).Where(a => a.Slot == 1).ExecuteAffrows();
        db.Audit("admin_login");
        return new(token, expires);
    });

    internal bool Authorized(string? token) => Wire.IsHex(token, 64) &&
        ValidToken(database.Read(db => db.Select<AccessRow>().Where(a => a.Slot == 1).First()), token);

    internal void LockAdmin(string? token = null) => database.Write(db =>
    {
        var access = db.Select<AccessRow>().Where(a => a.Slot == 1).First();
        if (access == null || token != null && !ValidToken(access, token)) return;
        Clear(db, token == null);
        db.Audit(token == null ? "admin_lock" : "admin_logout");
    });

    private static void Clear(CenterDatabase.Changes db, bool codes)
    {
        var update = db.Update<AccessRow>().Set(a => a.Session, "").Set(a => a.Expires, 0L);
        if (codes) update.Set(a => a.Code, "").Set(a => a.Until, 0L);
        update.Where(a => a.Slot == 1).ExecuteAffrows();
    }

    internal bool ChangeOwner(OwnerChange request, string? token)
    {
        Owner.Validate(request.Title, request.Account);
        if (PersonalAccount is { } personal && (string.Equals(personal.Login, request.Account, StringComparison.OrdinalIgnoreCase) ||
            request.Password.Length > 0 && Owner.Verify(request.Password, personal.Credential))) return false;
        var site = Site;
        if (site.Credential.Length != 0 && !request.UseCode && !Owner.Verify(request.Proof, site.Credential))
            return false;
        string credential = request.Password.Length == 0 && site.Credential.Length != 0
            ? site.Credential : Owner.Protect(request.Password);
        return database.Write(db =>
        {
            var access = db.Select<AccessRow>().Where(a => a.Slot == 1).First();
            if (!ValidToken(access, token) || request.UseCode && !ValidCode(access!, request.Proof)) return false;
            var current = db.Select<SiteRow>().Where(s => s.Slot == 1).First();
            if (current.Credential != site.Credential || current.Account != site.Account) return false;
            db.Update<SiteRow>().Set(s => s.Title, request.Title).Set(s => s.Account, request.Account)
                .Set(s => s.Credential, credential).Where(s => s.Slot == 1).ExecuteAffrows();
            Clear(db, true);
            db.Audit("owner_change");
            return true;
        });
    }

    internal void Record(string action, string id = "") => database.Write(db => db.Audit(action, id));

    internal int InvitationCount()
    {
        long now = Wire.Now;
        return checked((int)database.Read(db => db.Select<InviteRow>().Where(i => i.Expires > now).Count()));
    }

    internal DeviceLabel[] Labels() => database.Read(db => db.Select<LabelRow>().OrderBy(l => l.Id).ToList())
        .Select(l => new DeviceLabel(l.Id, l.Category, l.Note)).ToArray();

    private static bool PutLabel(CenterDatabase.Changes db, DeviceLabel label)
    {
        static bool Valid(string? value, int max) =>
            value != null && value.Length <= max && value.All(c => !char.IsControl(c) &&
                char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format);
        string id = label.Id;
        if (!Wire.IsHex(id, 64) || !Valid(label.Group, 32) || !Valid(label.Note, 120) ||
            !db.Select<DeviceRow>().Where(d => d.Id == id).Any()) return false;
        var row = new LabelRow { Id = id, Category = label.Group.Trim(), Note = label.Note.Trim() };
        if (db.Select<LabelRow>().Where(l => l.Id == id).Any()) db.Update<LabelRow>().SetSource(row).ExecuteAffrows();
        else db.Insert(row);
        return true;
    }

    internal bool Annotate(DeviceLabel label) => database.Write(db =>
    {
        if (!PutLabel(db, label)) return false;
        db.Audit("annotate", label.Id);
        return true;
    });
}
