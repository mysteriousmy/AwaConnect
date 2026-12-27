using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace AwaConnect.Agent;

internal static partial class AgentRuntime
{
    private sealed class RunHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public RunHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle()
        {
            Free(handle);
            return true;
        }
    }

    [LibraryImport("awaconnect_core", EntryPoint = "awa_create_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial RunHandle Create();

    [LibraryImport("awaconnect_core", EntryPoint = "awa_run_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int Run(RunHandle handle, byte* args, nuint length);

    [LibraryImport("awaconnect_core", EntryPoint = "awa_stop_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void Stop(RunHandle handle);

    [LibraryImport("awaconnect_core", EntryPoint = "awa_free_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void Free(nint handle);

#if ANDROID
    [LibraryImport("awaconnect_core",EntryPoint="awa_android_vpn_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int SetVpnFactory(RunHandle handle, delegate* unmanaged[Cdecl]<nint,int> open, nint cookie);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EstablishVpn(nint cookie)
    {
        try { return ((Func<int>)GCHandle.FromIntPtr(cookie).Target!)(); }
        catch { return -1; } // Never unwind a managed exception across the native boundary.
    }
#endif
    public static unsafe int Execute(string[] args, CancellationToken cancellation
#if ANDROID
        ,Func<int>? establishVpn=null
#endif
    )
    {
#if ANDROID
        GCHandle callback=default;
#endif
        var data = JsonSerializer.SerializeToUtf8Bytes(args, AgentJson.Default.StringArray);
        try
        {
            using var handle = Create();
            if (handle.IsInvalid) return 1;
#if ANDROID
            if(establishVpn!=null)
            {
                callback=GCHandle.Alloc(establishVpn);
                if(SetVpnFactory(handle,&EstablishVpn,GCHandle.ToIntPtr(callback))!=0)return 1;
            }
#endif
            using var stop = cancellation.Register(static state => Stop((RunHandle)state!), handle);
            fixed (byte* input = data) return Run(handle, input, (nuint)data.Length);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine("找不到传输核心。请使用 dotnet publish 生成完整的 NativeAOT 程序。");
            return 1;
        }
        finally
        {
#if ANDROID
            if(callback.IsAllocated)callback.Free();
#endif
            CryptographicOperations.ZeroMemory(data);
        }
    }
}

[JsonSerializable(typeof(string[]))]
internal partial class AgentJson : JsonSerializerContext;
