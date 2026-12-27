using System.Diagnostics;
using System.Security.Cryptography;

namespace AwaConnect.Server;

// The age executable is an operator-installed dependency of the offline CLI.
// No network endpoint can select an executable, an identity or an argument.
internal static class Age
{
    internal const int EnvelopeLimit = 33 * 1024 * 1024;

    public static async Task<byte[]> TransformAsync(string tool, string key, byte[] input, bool decrypt)
    {
        if (!Path.IsPathFullyQualified(tool) || !File.Exists(tool))
            throw new InvalidOperationException("请安装 age 或用 --age 指定受信任程序的绝对路径");
        if (decrypt)
        {
            key = Path.GetFullPath(key);
            PrivateFiles.CheckFile(key);
        }
        else if (!key.StartsWith("age1", StringComparison.Ordinal) || key.Length > 8192 ||
                 key.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c)))
            throw new InvalidOperationException("请指定 age-keygen 生成的公开接收方");

        using var discard = File.OpenNullHandle();
        var start = new ProcessStartInfo(tool)
        {
            ArgumentList = { decrypt ? "--decrypt" : "--encrypt", decrypt ? "--identity" : "--recipient", key },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardErrorHandle = discard,
            InheritedHandles = [],
            StartDetached = true
        };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
            start.KillOnParentExit = true;
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var finished = process.SafeHandle.WaitForExitOrKillOnCancellationAsync(timeout.Token);
        using var payload = new MemoryStream();
        var buffer = new byte[64 * 1024];

        async Task SendAsync()
        {
            try
            {
                await using var writer = process.StandardInput.BaseStream;
                await writer.WriteAsync(input, timeout.Token);
            }
            catch { await timeout.CancelAsync(); throw; }
        }

        async Task ReceiveAsync()
        {
            try
            {
                var reader = process.StandardOutput.BaseStream;
                while (true)
                {
                    var count = await reader.ReadAsync(buffer, timeout.Token);
                    if (count == 0) break;
                    if (payload.Length + count > EnvelopeLimit) throw new InvalidDataException();
                    payload.Write(buffer, 0, count);
                }
            }
            catch { await timeout.CancelAsync(); throw; }
        }

        try
        {
            await Task.WhenAll(ReceiveAsync(), SendAsync(), finished);
            var status = await finished;
            if (status.Canceled || status.ExitCode != 0 || payload.Length == 0 ||
                !decrypt && !payload.GetBuffer().AsSpan(0, (int)payload.Length).StartsWith("age-encryption.org/v1\n"u8))
                throw new InvalidDataException();
            return payload.ToArray();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or OperationCanceledException)
        {
            throw new InvalidOperationException("age 处理失败，请确认接收方、身份文件与备份完整性", e);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            CryptographicOperations.ZeroMemory(payload.GetBuffer());
        }
    }
}
