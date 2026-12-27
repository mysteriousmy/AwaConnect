using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using ImageReader = Android.Media.ImageReader;
using Android.OS;
using Android.Runtime;
using Android.Views;
using AwaConnect.UI;
using CameraResult = Android.App.Result;

namespace AwaConnect.Mobile;

// This private, foreground-only activity receives no documents or credentials.
// Only a decoded string crosses back to the normal, untrusted import path.
[Activity(Name = "org.awaconnect.mobile.PairCameraActivity", Exported = false,
    ScreenOrientation = ScreenOrientation.Portrait)]
public sealed class PairCameraActivity : Activity, TextureView.ISurfaceTextureListener
{
    private const int AskCamera = 1;
    private const string PermissionName = Android.Manifest.Permission.Camera;
    private TextureView preview = null!;
    private CameraDevice? camera;
    private Surface? surface;
    private CameraCaptureSession? session;
    private ImageReader? frames;
    private ScanViewfinder viewfinder = null!;
    private HandlerThread? worker;
    private Handler? handler;
    private FrameListener? listener;
    private bool active, autofocus;
    private int generation;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.AddFlags(WindowManagerFlags.Secure);
        preview = new TextureView(this) { SurfaceTextureListener = this };
        preview.SetOpaque(false);
        viewfinder = new ScanViewfinder(this, preview);
        SetContentView(viewfinder);
        if (CheckSelfPermission(PermissionName) != Permission.Granted)
            RequestPermissions([PermissionName], AskCamera);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != AskCamera) return;
        if (grantResults is [Permission.Granted]) StartPreview();
        else Fail(CameraResult.FirstUser);
    }

    protected override void OnResume()
    {
        base.OnResume();
        active = true;
        viewfinder.Scanning = true;
        StartPreview();
    }

    protected override void OnPause()
    {
        active = false;
        viewfinder.Scanning = false;
        StopPreview();
        base.OnPause();
    }

    public void OnSurfaceTextureAvailable(SurfaceTexture texture, int width, int height) => StartPreview();
    public void OnSurfaceTextureUpdated(SurfaceTexture texture) { }
    public void OnSurfaceTextureSizeChanged(SurfaceTexture texture, int width, int height) => FitPreview();
    public bool OnSurfaceTextureDestroyed(SurfaceTexture texture)
    {
        StopPreview();
        return true;
    }

    private void FitPreview()
    {
        if (frames == null || preview.Width <= 0 || preview.Height <= 0) return;
        float aspect = (float)frames.Height / frames.Width;
        float ratio = aspect * preview.Height / preview.Width;
        using var matrix = new Matrix();
        // Don't crop away most of a 4:3 camera on a tall phone. A code the
        // sensor can already see should fit in the preview at arm's length.
        float zoom = Math.Clamp(ratio, 1f, 1.16f);
        matrix.SetScale(zoom, zoom / ratio, preview.Width * .5f, preview.Height * .5f);
        preview.SetTransform(matrix);
    }

    private void StartPreview()
    {
        if (!active || IsFinishing || frames != null || !preview.IsAvailable ||
            CheckSelfPermission(PermissionName) != Permission.Granted) return;
        try
        {
            var manager = (CameraManager)GetSystemService(CameraService)!;
            var ids = manager.GetCameraIdList();
            string? id = ids.FirstOrDefault(k =>
            {
                using var spec = manager.GetCameraCharacteristics(k);
                return spec.Get(CameraCharacteristics.LensFacing!)?.JavaCast<Java.Lang.Integer>()?.IntValue() == (int)LensFacing.Back;
            }) ?? ids.FirstOrDefault();
            if (id == null) { Fail(); return; }
            using var info = manager.GetCameraCharacteristics(id);
            using var modes = info.Get(CameraCharacteristics.ControlAfAvailableModes!);
            autofocus = modes?.ToArray<int>()?.Contains((int)ControlAFMode.ContinuousPicture) == true;
            using var map = info.Get(CameraCharacteristics.ScalerStreamConfigurationMap!)?.JavaCast<StreamConfigurationMap>();
            using var textureType = Java.Lang.Class.FromType(typeof(SurfaceTexture));
            var supported = map?.GetOutputSizes(textureType);
            var size = map?.GetOutputSizes((int)ImageFormatType.Yuv420888)?
                .Where(s => s.Width <= 1920 && s.Height <= 1080 && supported?.Any(p => p.Width == s.Width && p.Height == s.Height) == true)
                .MaxBy(s => s.Height * s.Width);
            if (size == null || preview.SurfaceTexture is not { } texture) { Fail(); return; }
            texture.SetDefaultBufferSize(size.Width, size.Height);
            surface = new Surface(texture);
            frames = ImageReader.NewInstance(size.Width, size.Height, ImageFormatType.Yuv420888, 2);
            worker = new HandlerThread("AwaQr");
            worker.Start();
            handler = new Handler(worker.Looper!);
            listener = new FrameListener(this, ++generation);
            frames.SetOnImageAvailableListener(listener, handler);
            FitPreview();
            manager.OpenCamera(id, new DeviceEvents(this, generation), null);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Fail(); }
    }

    private sealed class DeviceEvents(PairCameraActivity host, int version) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice device)
        {
            if (host.generation != version || host.IsFinishing) { device.Close(); return; }
            host.camera = device;
            try
            {
                // This overload is also available on Android 8.x (API 26/27).
#pragma warning disable CS0618, CA1422
                device.CreateCaptureSession([host.surface!, host.frames!.Surface!], new SessionEvents(host, version), null);
#pragma warning restore CS0618, CA1422
            }
            catch (Exception e) when (e is not OutOfMemoryException) { host.Fail(); }
        }
        public override void OnDisconnected(CameraDevice device)
        {
            if (host.camera != device) device.Close();
            if (host.generation == version) host.Fail();
        }
        public override void OnError(CameraDevice device, CameraError error) => OnDisconnected(device);
    }

    private sealed class SessionEvents(PairCameraActivity host, int version) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession ready)
        {
            if (host.generation != version || host.IsFinishing) { ready.Close(); return; }
            host.session = ready;
            try
            {
                using var builder = host.camera!.CreateCaptureRequest(CameraTemplate.Preview);
                if (host.autofocus)
                {
                    using var mode = Java.Lang.Integer.ValueOf((int)ControlAFMode.ContinuousPicture);
                    builder.Set(CaptureRequest.ControlAfMode!, mode);
                }
                builder.AddTarget(host.surface!);
                builder.AddTarget(host.frames!.Surface!);
                using var request = builder.Build();
                ready.SetRepeatingRequest(request, null, null);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { host.Fail(); }
        }
        public override void OnConfigureFailed(CameraCaptureSession failed)
        {
            failed.Close();
            if (host.generation == version) host.Fail();
        }
    }

    // The reader, its scratch buffers and decoder have a single owner. Always
    // drain the latest frame, and give the slot back before calling ZXing.
    private sealed class FrameListener(PairCameraActivity host, int version) :
        Java.Lang.Object, ImageReader.IOnImageAvailableListener
    {
        private readonly PairQr.CameraReader decoder = new();
        private byte[] fallback = [];
        private long nextRead;
        private bool done;

        public void OnImageAvailable(ImageReader? reader)
        {
            if (reader == null || done || Volatile.Read(ref host.generation) != version) return;
            try
            {
                using var frame = reader.AcquireLatestImage();
                if (frame == null) return;
                try
                {
                    long now = SystemClock.ElapsedRealtime();
                    if (now < nextRead) return;
                    nextRead = now + 65;
                    if (!Capture(frame)) return;
                }
                finally { frame.Close(); }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                done = true;
                host.RunOnUiThread(() => { if (host.generation == version) host.Fail(); });
                return;
            }

            string? text;
            try { text = decoder.Decode(); }
            catch (Exception e) when (e is not OutOfMemoryException) { return; }
            if (string.IsNullOrWhiteSpace(text) || text.Length > PairQr.MaxText) return;
            done = true;
            host.RunOnUiThread(() =>
            {
                if (host.generation != version || host.IsFinishing || host.IsDestroyed) return;
                using var result = new Intent();
                result.PutExtra("pair", text);
                host.SetResult(CameraResult.Ok, result);
                host.Finish();
            });
        }

        private unsafe bool Capture(Android.Media.Image frame)
        {
            var planes = frame.GetPlanes()!;
            try
            {
                var y = planes[0];
                using var buffer = y.Buffer!;
                int w = frame.Width, h = frame.Height, stride = y.RowStride;
                if (y.PixelStride != 1 || stride < w || stride > 4096 || h is < 48 or > 1080)
                    throw new InvalidDataException();
                int size = (h - 1) * stride + w;
                if (buffer.Remaining() < size) return false;
                // The direct buffer belongs to the open Image. Copy only
                // the selected rows and never let the pointer escape.
                var address = buffer.GetDirectBufferAddress();
                if (address != 0)
                {
                    var bytes = new ReadOnlySpan<byte>((byte*)address + buffer.Position(), size);
                    return decoder.Capture(bytes, w, h, stride);
                }
                if (fallback.Length < size) fallback = new byte[size];
                buffer.Get(fallback, 0, size);
                return decoder.Capture(fallback.AsSpan(0, size), w, h, stride);
            }
            finally
            {
                foreach (var plane in planes) plane.Dispose();
            }
        }
    }

    private void StopPreview()
    {
        Interlocked.Increment(ref generation);
        session?.Close();
        camera?.Close();
        var reader = frames;
        var queue = handler;
        var thread = worker;
        var callback = listener;
        reader?.SetOnImageAvailableListener(null, null);
        // Close behind any in-progress read, without blocking the UI thread
        // or racing the lifetime of the direct Y plane on pause/rotation.
        void Release()
        {
            reader?.Close();
            reader?.Dispose();
            callback?.Dispose();
            queue?.Dispose();
            thread?.QuitSafely();
        }
        if (queue == null || !queue.Post(Release)) Release();
        surface?.Release();
        worker = null;
        handler = null;
        listener = null;
        session = null;
        camera = null;
        frames = null;
        surface = null;
    }

    private void Fail(CameraResult error = (CameraResult)2)
    {
        if (IsFinishing || IsDestroyed) return;
        SetResult(error);
        Finish();
    }
}
