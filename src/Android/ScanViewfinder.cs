using Android.Animation;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Path = Android.Graphics.Path;

namespace AwaConnect.Mobile;

// The preview and bezel stay separate from the small moving view. Android
// can translate the cached sweep without redrawing the mask or camera feed.
internal sealed class ScanViewfinder : FrameLayout
{
    private readonly Sweep beam;
    private readonly TextView hint;
    private readonly float density;
    private ObjectAnimator? sweep;
    private bool scanning;
    private float travel;
    private int Dp(float value) => (int)Math.Round(value * density);

    internal ScanViewfinder(Activity activity, TextureView preview) : base(activity)
    {
        density = Resources?.DisplayMetrics?.Density ?? 1;
        SetBackgroundColor(Color.Rgb(9, 16, 26));
        AddView(preview, new LayoutParams(-1, -1));
        AddView(new Bezel(activity, density), new LayoutParams(-1, -1));
        beam = new Sweep(activity, density);
        AddView(beam, new LayoutParams(-1, Dp(48), GravityFlags.Center));

        TextView Label(string text, float size, Color color)
        {
            var label = new TextView(activity) { Text = text, TextSize = size, Gravity = GravityFlags.Center };
            label.SetTextColor(color);
            label.SetShadowLayer(Dp(4), 0, Dp(1), Color.Argb(150, 0, 0, 0));
            return label;
        }

        var title = Label("扫描二维码", 19, Color.White);
        title.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        AddView(title, new LayoutParams(-1, Dp(48), GravityFlags.Top) { TopMargin = Dp(48) });
        var cancel = Label("×", 26, Color.White);
        cancel.ContentDescription = "取消扫码";
        cancel.Focusable = true;
        cancel.SetPadding(0, 0, 0, Dp(3));
        var background = new GradientDrawable();
        background.SetColor(Color.Argb(130, 27, 44, 60));
        background.SetStroke(Dp(1), Color.Argb(54, 215, 238, 255));
        background.SetCornerRadius(Dp(24));
        cancel.Background = background;
        cancel.Click += (_, _) => activity.Finish();
        AddView(cancel, new LayoutParams(Dp(46), Dp(46), GravityFlags.Top | GravityFlags.Left)
            { TopMargin = Dp(49), LeftMargin = Dp(19) });

        hint = Label("将二维码对准框内，即可自动识别", 15, Color.White);
        var shade = new GradientDrawable();
        shade.SetColor(Color.Argb(187, 13, 27, 42));
        shade.SetCornerRadius(Dp(24));
        hint.Background = shade;
        hint.SetPadding(Dp(17), Dp(9), Dp(17), Dp(9));
        AddView(hint, new LayoutParams(-2, -2, GravityFlags.Center));
        var privacy = Label("仅在本机识别  ·  不保存照片", 13, Color.Rgb(193, 212, 225));
        AddView(privacy, new LayoutParams(-1, -2, GravityFlags.Bottom) { BottomMargin = Dp(55) });
    }

    internal bool Scanning
    {
        set
        {
            if (scanning == value) return;
            scanning = value;
            AnimateSweep();
        }
    }

    private static float Side(int w, int h, float dp) => Math.Min(Math.Min(.79f * w, .54f * h), 440 * dp);

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        float side = Side(w, h, density);
        beam.Inset = (w - side) / 2 + Dp(11);
        beam.Invalidate();
        travel = Math.Max(0, side / 2 - Dp(24));
        hint.TranslationY = side / 2 + Dp(38);
        AnimateSweep();
    }

    private void AnimateSweep()
    {
        sweep?.Cancel();
        sweep?.Dispose();
        sweep = null;
        beam.Visibility = ViewStates.Invisible;
        if (!scanning || travel == 0 || !ValueAnimator.AreAnimatorsEnabled()) return;
        beam.Visibility = ViewStates.Visible;
        sweep = ObjectAnimator.OfFloat(beam, "translationY", -travel, travel)!;
        sweep.RepeatMode = ValueAnimatorRepeatMode.Reverse;
        sweep.RepeatCount = ValueAnimator.Infinite;
        sweep.SetDuration(1650);
        sweep.Start();
    }

    private sealed class Bezel(Context context, float dp) : View(context)
    {
        private readonly Paint ink = new(PaintFlags.AntiAlias);
        private readonly Paint fade = new();
        private readonly Path mask = new();
        private readonly Path corner = new();
        private float left, top, right, bottom;

        protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
        {
            base.OnSizeChanged(w, h, oldw, oldh);
            float side = Side(w, h, dp), radius = 18 * dp;
            left = (w - side) / 2;
            top = (h - side) / 2;
            right = left + side;
            bottom = top + side;
            using var gradient = new LinearGradient(0, top * .62f, 0, Math.Max(1, top),
                Color.Rgb(7, 17, 30), Color.Argb(0, 7, 17, 30), Shader.TileMode.Clamp!);
            fade.SetShader(gradient);
            mask.Reset();
            mask.SetFillType(Path.FillType.EvenOdd!);
            mask.AddRect(0, 0, w, h, Path.Direction.Cw!);
            mask.AddRoundRect(left, top, right, bottom, radius, radius, Path.Direction.Cw!);
            corner.Reset();
            corner.MoveTo(left, top + 38 * dp);
            corner.ArcTo(left, top, left + 2 * radius, top + 2 * radius, 180, 90, false);
            corner.LineTo(left + 38 * dp, top);
        }

        protected override void OnDraw(Canvas canvas)
        {
            ink.SetStyle(Paint.Style.Fill);
            ink.Color = Color.Argb(181, 6, 15, 26);
            canvas.DrawPath(mask, ink);
            canvas.DrawRect(0, 0, Width, top, fade);
            canvas.Save();
            canvas.Scale(1, -1, 0, Height / 2f);
            canvas.DrawRect(0, 0, Width, top, fade);
            canvas.Restore();
            ink.SetStyle(Paint.Style.Stroke);
            ink.StrokeCap = Paint.Cap.Round;
            ink.StrokeWidth = dp;
            ink.Color = Color.Argb(145, 151, 244, 234);
            canvas.DrawRoundRect(left, top, right, bottom, 18 * dp, 18 * dp, ink);
            float cx = (left + right) / 2, cy = (top + bottom) / 2;
            canvas.Save();
            for (int i = 0; i < 4; ++i)
            {
                ink.Color = Color.Argb(48, 62, 249, 208);
                ink.StrokeWidth = 8 * dp;
                canvas.DrawPath(corner, ink);
                ink.Color = Color.Rgb(91, 245, 211);
                ink.StrokeWidth = 3.5f * dp;
                canvas.DrawPath(corner, ink);
                ink.StrokeWidth = 1.2f * dp;
                for (int tick = -2; tick <= 2; ++tick)
                {
                    float x = cx + tick * 7 * dp;
                    ink.Alpha = tick == 0 ? 230 : 110;
                    canvas.DrawLine(x, top - 5 * dp, x, top - (tick == 0 ? 12 : 8) * dp, ink);
                }
                canvas.Rotate(90, cx, cy);
            }
            canvas.Restore();
        }
    }

    private sealed class Sweep(Context context, float dp) : View(context)
    {
        internal float Inset { get; set; }
        private readonly Paint glow = new(PaintFlags.AntiAlias);
        private readonly Paint line = new(PaintFlags.AntiAlias) { Color = Color.Rgb(128, 255, 225) };

        protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
        {
            base.OnSizeChanged(w, h, oldw, oldh);
            if (h == 0) return;
            using var fade = new LinearGradient(0, 0, 0, h / 2f, Color.Argb(0, 41, 248, 203),
                Color.Argb(83, 41, 248, 203), Shader.TileMode.Mirror!);
            glow.SetShader(fade);
        }

        protected override void OnDraw(Canvas canvas)
        {
            float y = Height / 2f;
            canvas.DrawRect(Inset, 0, Width - Inset, Height, glow);
            canvas.DrawRoundRect(Inset, y - dp, Width - Inset, y + dp, dp, dp, line);
            canvas.DrawCircle(Inset, y, 2.2f * dp, line);
            canvas.DrawCircle(Width - Inset, y, 2.2f * dp, line);
        }
    }
}
