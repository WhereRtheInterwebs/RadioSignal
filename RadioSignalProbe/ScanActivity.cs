using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Media;
using Android.OS;
using Android.Views;
using RadioSignal.Remote;
using static RadioSignalProbe.Ui;
using Size = Android.Util.Size;

namespace RadioSignalProbe;

/// <summary>
/// Scans the desktop's pairing QR code: the back camera's preview, with each frame read by <see cref="QrFrameDecoder"/>
/// on this phone (nothing is saved or sent). Returns the pairing link in <see cref="ExtraText"/>, or cancels with the
/// reason in <see cref="ExtraError"/> (absent when the user just backed out). Other QR codes are ignored.
/// </summary>
[Activity(Label = "Scan QR code", Exported = false, ScreenOrientation = ScreenOrientation.Portrait,
    Theme = "@android:style/Theme.Material.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
public sealed class ScanActivity : Activity
{
    public const string ExtraText = "text";
    public const string ExtraError = "error";

    private const int CameraRequest = 1;
    private const string PermissionAskedKey = "permission_asked";

    // Every camera streams a preview and YUV frames together at up to 1080p; 720p is plenty for a code on a monitor
    private const int TargetPixels = 1280 * 720;
    private const int MaxPixels = 1920 * 1080;

    private TextureView _preview = null!;
    private TextView _hint = null!;
    private bool _permissionAsked;
    private bool _done;

    // The camera, between OnResume and OnPause. Its callbacks run on the UI thread; only frames use _frames.
    private HandlerThread? _frames;
    private ImageReader? _reader;
    private CameraDevice? _camera;
    private Surface? _previewSurface;
    private Size? _size;
    private bool _resumed;
    private int _session; // counts opens, so a late callback from a closed camera is recognized

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _permissionAsked = savedInstanceState?.GetBoolean(PermissionAskedKey) ?? false;
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

        var root = new FrameLayout(this);
        root.SetBackgroundColor(Color.Black);
        _preview = new TextureView(this) { SurfaceTextureListener = new PreviewListener(this) };
        root.AddView(_preview, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        var panel = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical };
        panel.SetBackgroundColor(WithAlpha(Page, 0.85f));
        int pad = Dp(this, 20);
        panel.SetPadding(pad, pad, pad, Dp(this, 48)); // clear of the navigation bar
        _hint = Label(this, "Point the camera at the QR code on the desktop's Probes page.", 15f, Strong);
        _hint.Gravity = GravityFlags.Center;
        panel.AddView(_hint);
        panel.AddView(Ui.Button(this, "Cancel", ButtonKind.Outline, Finish), Stacked(this, 14));
        root.AddView(panel, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom));
        SetContentView(root);
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutBoolean(PermissionAskedKey, _permissionAsked);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        if (CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted)
        {
            OpenCamera();
        }
        else if (!_permissionAsked)
        {
            // The prompt pauses this screen; the answer arrives below, and OnResume runs again after it
            _permissionAsked = true;
            RequestPermissions(new[] { Android.Manifest.Permission.Camera }, CameraRequest);
        }
    }

    protected override void OnPause()
    {
        _resumed = false;
        CloseCamera();
        base.OnPause();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != CameraRequest)
            return;
        if (grantResults.Length > 0 && grantResults[0] == Permission.Granted)
            OpenCamera();
        else
            Fail("The camera isn't allowed. Allow it in Settings › Apps › Radio Signal Probe › Permissions, or type the desktop's address and code.");
    }

    /// <summary>Opens the back camera once the screen is showing, allowed to, and the preview has its surface.</summary>
    private void OpenCamera()
    {
        if (!_resumed || _done || _frames != null || !_preview.IsAvailable ||
            CheckSelfPermission(Android.Manifest.Permission.Camera) != Permission.Granted)
            return;
        try
        {
            var manager = (CameraManager)GetSystemService(CameraService)!;
            if (FindCamera(manager) is not { } found)
            {
                Fail("This phone has no camera to scan with. Type the desktop's address and code.");
                return;
            }
            _size = found.Size;
            FitPreview();

            _frames = new HandlerThread("QR frames");
            _frames.Start();
            _reader = ImageReader.NewInstance(_size.Width, _size.Height, ImageFormatType.Yuv420888, 2);
            _reader.SetOnImageAvailableListener(new FrameListener(this), new Handler(_frames.Looper!));
            manager.OpenCamera(found.Id, new CameraCallback(this, ++_session), new Handler(Looper.MainLooper!));
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.RuntimeException)
        {
            Fail($"The camera didn't open: {ex.Message}");
        }
    }

    /// <summary>The back camera (any camera when there's none) and the frame size to use.</summary>
    private static (string Id, Size Size)? FindCamera(CameraManager manager)
    {
        (string, Size)? any = null;
        foreach (string id in manager.GetCameraIdList())
        {
            var info = manager.GetCameraCharacteristics(id);
            var map = info.Get(CameraCharacteristics.ScalerStreamConfigurationMap!) as Android.Hardware.Camera2.Params.StreamConfigurationMap;
            var frames = map?.GetOutputSizes((int)ImageFormatType.Yuv420888);
            var previews = map?.GetOutputSizes(Java.Lang.Class.FromType(typeof(SurfaceTexture)));
            if (frames == null || previews == null)
                continue;
            // The same size for both, so the preview shows exactly what is searched
            var size = frames
                .Where(f => f.Width * f.Height <= MaxPixels && previews.Any(p => p.Width == f.Width && p.Height == f.Height))
                .MinBy(f => Math.Abs(f.Width * f.Height - TargetPixels));
            if (size == null)
                continue;
            if (info.Get(CameraCharacteristics.LensFacing!) is Java.Lang.Integer facing && facing.IntValue() == (int)LensFacing.Back)
                return (id, size);
            any ??= (id, size);
        }
        return any;
    }

    /// <summary>
    /// Fills the screen with the preview, cropping instead of stretching it. The texture arrives upright in portrait,
    /// so the frame's (landscape) width runs down the screen.
    /// </summary>
    private void FitPreview()
    {
        if (_size == null || _preview.Width == 0 || _preview.Height == 0)
            return;
        float width = _preview.Width, height = _preview.Height;
        float cover = Math.Max(width / _size.Height, height / _size.Width);
        var matrix = new Matrix();
        matrix.SetScale(_size.Height * cover / width, _size.Width * cover / height, width / 2, height / 2);
        _preview.SetTransform(matrix);
    }

    private void OnCameraOpened(CameraDevice camera, int session)
    {
        if (session != _session || !_resumed || _reader == null || _size == null || _preview.SurfaceTexture is not { } texture)
        {
            camera.Close();
            return;
        }
        _camera = camera;
        try
        {
            texture.SetDefaultBufferSize(_size.Width, _size.Height);
            _previewSurface = new Surface(texture);
#pragma warning disable CA1422 // The replacement needs API 28; this one works on every version
            camera.CreateCaptureSession(new List<Surface> { _previewSurface, _reader.Surface! },
                new SessionCallback(this, session), new Handler(Looper.MainLooper!));
#pragma warning restore CA1422
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.RuntimeException)
        {
            Fail($"The camera didn't start: {ex.Message}");
        }
    }

    private void OnSessionReady(CameraCaptureSession capture, int session)
    {
        if (session != _session || _camera == null || _previewSurface == null || _reader == null)
            return;
        try
        {
            var request = _camera.CreateCaptureRequest(CameraTemplate.Preview)!;
            request.AddTarget(_previewSurface);
            request.AddTarget(_reader.Surface!);
            // Cameras with fixed focus ignore this
            request.Set(CaptureRequest.ControlAfMode!, Java.Lang.Integer.ValueOf((int)ControlAFMode.ContinuousPicture));
            capture.SetRepeatingRequest(request.Build(), null, null);
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.RuntimeException)
        {
            Fail($"The camera didn't start: {ex.Message}");
        }
    }

    private void OnCameraFailed(string reason, int session)
    {
        if (session == _session)
            Fail(reason);
    }

    private void CloseCamera()
    {
        _session++;
        _camera?.Close(); // ends its capture session too
        _camera = null;
        // Wait out the frame being read before its buffers go
        _frames?.QuitSafely();
        _frames?.Join();
        _frames = null;
        _reader?.Close();
        _reader = null;
        _previewSurface?.Release();
        _previewSurface = null;
    }

    /// <summary>A QR code was read (UI thread).</summary>
    private void OnCode(string text)
    {
        if (_done || !_resumed)
            return;
        if (!ProbeInvite.TryParse(text, out _))
        {
            _hint.Text = "That isn't a RadioSignal pairing code. On the desktop, open Probes > Pair a phone.";
            return;
        }
        _done = true;
        SetResult(Result.Ok, new Intent().PutExtra(ExtraText, text));
        Finish();
    }

    private void Fail(string reason)
    {
        if (_done)
            return;
        _done = true;
        SetResult(Result.Canceled, new Intent().PutExtra(ExtraError, reason));
        Finish();
    }

    /// <summary>Reads the newest frame on the frames thread; frames that arrive meanwhile are dropped.</summary>
    private sealed class FrameListener : Java.Lang.Object, ImageReader.IOnImageAvailableListener
    {
        private readonly ScanActivity _activity;
        private readonly QrFrameDecoder _decoder = new();
        private byte[] _luminance = Array.Empty<byte>();
        private string? _last;

        public FrameListener(ScanActivity activity) => _activity = activity;

        public void OnImageAvailable(ImageReader? reader)
        {
            string? text;
            try
            {
                using var image = reader?.AcquireLatestImage();
                if (image?.GetPlanes()?[0] is not { Buffer: { } buffer } plane)
                    return;
                int stride = plane.RowStride, width = image.Width, height = image.Height;
                if (_luminance.Length != stride * height)
                    _luminance = new byte[stride * height];
                // The last row may stop at the image's width instead of the full stride
                buffer.Get(_luminance, 0, Math.Min(buffer.Remaining(), _luminance.Length));
                image.Close();
                text = _decoder.Decode(_luminance, stride, width, height);
            }
            catch (Java.Lang.IllegalStateException)
            {
                return; // the camera closed under this frame
            }
            if (text == null || text == _last)
                return;
            _last = text; // a wrong code in view reports once, not on every frame
            _activity.RunOnUiThread(() => _activity.OnCode(text));
        }
    }

    private sealed class PreviewListener : Java.Lang.Object, TextureView.ISurfaceTextureListener
    {
        private readonly ScanActivity _activity;

        public PreviewListener(ScanActivity activity) => _activity = activity;

        public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height) => _activity.OpenCamera();

        public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height) => _activity.FitPreview();

        public bool OnSurfaceTextureDestroyed(SurfaceTexture surface) => true;

        public void OnSurfaceTextureUpdated(SurfaceTexture surface) { }
    }

    private sealed class CameraCallback : CameraDevice.StateCallback
    {
        private readonly ScanActivity _activity;
        private readonly int _session;

        public CameraCallback(ScanActivity activity, int session) => (_activity, _session) = (activity, session);

        public override void OnOpened(CameraDevice camera) => _activity.OnCameraOpened(camera, _session);

        public override void OnDisconnected(CameraDevice camera)
        {
            camera.Close();
            _activity.OnCameraFailed("Another app took the camera.", _session);
        }

        public override void OnError(CameraDevice camera, CameraError error)
        {
            camera.Close();
            _activity.OnCameraFailed($"The camera didn't open ({error}).", _session);
        }
    }

    private sealed class SessionCallback : CameraCaptureSession.StateCallback
    {
        private readonly ScanActivity _activity;
        private readonly int _session;

        public SessionCallback(ScanActivity activity, int session) => (_activity, _session) = (activity, session);

        public override void OnConfigured(CameraCaptureSession session) => _activity.OnSessionReady(session, _session);

        public override void OnConfigureFailed(CameraCaptureSession session) =>
            _activity.OnCameraFailed("The camera didn't start.", _session);
    }
}
