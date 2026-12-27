namespace AwaConnect.Lab;

internal static partial class Lab
{
    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int signal);
    [LibraryImport("libc", EntryPoint = "geteuid")]
    internal static partial uint Euid();

    internal static void Signal(Process proc, int signal)
    {
        Check(!proc.HasExited && Kill(proc.Id, signal) == 0, "Cannot signal child process");
    }

    internal static void Terminate(Process? child)
    {
        if (child == null || child.HasExited) return;
        Kill(child.Id, 15);
        if (child.WaitForExit(4000)) return;
        child.Kill(entireProcessTree: true);
        Check(child.WaitForExit(3000), "Child could not be stopped");
    }

    internal static ProcessStartInfo StartInfo(string[] command, string? cwd = null,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        var info = new ProcessStartInfo(command[0])
        {
            WorkingDirectory = cwd ?? Directory.GetCurrentDirectory(),
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true
        };
        foreach (var value in command.Skip(1)) info.ArgumentList.Add(value);
        if (env != null)
            foreach (var (key, value) in env)
                if (value == null) info.Environment.Remove(key);
                else info.Environment[key] = value;
        return info;
    }

    internal sealed record Result(int Code, byte[] Bytes, string Error)
    {
        internal string Text => Encoding.UTF8.GetString(Bytes);
        internal JsonNode Json => Parse(Bytes.Length > 0 ? Text : Error);
        internal string Value => Text.Trim();
    }

    internal static Result Command(string[] args, string? input = null, double timeout = 18, bool ok = true,
        string? cwd = null, IReadOnlyDictionary<string, string?>? env = null, byte[]? binary = null)
    {
        using var child = Process.Start(StartInfo(args, cwd, env))!;
        using var data = new MemoryStream();
        var output = child.StandardOutput.BaseStream.CopyToAsync(data);
        var error = child.StandardError.ReadToEndAsync();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        try
        {
            using (var stdin = child.StandardInput)
            {
                if (binary != null) stdin.BaseStream.WriteAsync(binary, cancel.Token).AsTask().GetAwaiter().GetResult();
                else if (input != null) stdin.WriteAsync(input.AsMemory(), cancel.Token).GetAwaiter().GetResult();
            }
            Task.WhenAll(child.WaitForExitAsync(cancel.Token), output, error).WaitAsync(cancel.Token).GetAwaiter().GetResult();
            if (ok && child.ExitCode != 0)
                throw new LabError($"{GetFileName(args[0])} returned {child.ExitCode}. Child output withheld");
            return new(child.ExitCode, data.ToArray(), error.GetAwaiter().GetResult());
        }
        catch (OperationCanceledException) { throw new LabError(GetFileName(args[0]) + " timed out"); }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
    }

    internal static string Run(params string[] command) => Command(command).Value;
}

// Stop the process first. Only then remove the scratch profile used by the child.
internal sealed class Child : IDisposable
{
    private readonly Task stdout, stderr;
    private readonly Stream log;
    internal Process Process { get; }
    internal int Pid => Process.Id;
    private bool disposed;
    internal Child(string[] args, string? output = null, string? cwd = null, IReadOnlyDictionary<string, string?>? env = null)
    {
        log = output == null ? Stream.Null : Stream.Synchronized(new FileStream(
            output, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1));
        try
        {
            Process = Process.Start(StartInfo(args, cwd, env))!;
            Process.StandardInput.Close();
            stdout = Process.StandardOutput.BaseStream.CopyToAsync(log);
            stderr = Process.StandardError.BaseStream.CopyToAsync(log);
        }
        catch { log.Dispose(); throw; }
    }
    internal void Alive()
    {
        if (Process.HasExited) throw new LabError("Fixture exited with code " + Process.ExitCode);
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            Terminate(Process);
            Check(Task.WaitAll([stdout, stderr], 3000), "Child did not release its log");
        }
        finally
        {
            Process.Dispose();
            log.Dispose();
        }
    }
}
