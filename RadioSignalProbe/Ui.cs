using Android.Animation;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Orientation = Android.Widget.Orientation;

namespace RadioSignalProbe;

/// <summary>
/// The look of the desktop's oscilloscope (RadioSignalUI Oscilloscope.razor.css) for the phone's views: slate
/// panels on a near-black page, a cyan accent, green/red run and stop buttons and tinted status badges. Views are
/// built in code, so these helpers stand in for a theme.
/// </summary>
internal static class Ui
{
    public static readonly Color Page = Color.ParseColor("#0f141c");
    public static readonly Color TopbarStart = Color.ParseColor("#161f2c");
    public static readonly Color TopbarEnd = Color.ParseColor("#1e293b");
    public static readonly Color TopbarBorder = Color.ParseColor("#334155");
    public static readonly Color Panel = Color.ParseColor("#161f2c");
    public static readonly Color PanelBorder = Color.ParseColor("#243044");
    public static readonly Color Divider = Color.ParseColor("#293548");
    public static readonly Color FieldBg = Color.ParseColor("#101725");
    public static readonly Color LogBackground = Color.ParseColor("#090d14");
    public static readonly Color Title = Color.ParseColor("#e2e8f0");
    public static readonly Color Strong = Color.ParseColor("#f1f5f9");
    public static readonly Color Text = Color.ParseColor("#cbd5e1");
    public static readonly Color Muted = Color.ParseColor("#94a3b8");
    public static readonly Color Dim = Color.ParseColor("#64748b");
    public static readonly Color Accent = Color.ParseColor("#38bdf8");
    public static readonly Color AccentDark = Color.ParseColor("#0284c7");
    public static readonly Color Green = Color.ParseColor("#10b981");
    public static readonly Color GreenDark = Color.ParseColor("#059669");
    public static readonly Color GreenText = Color.ParseColor("#34d399");
    public static readonly Color Red = Color.ParseColor("#e11d48");
    public static readonly Color RedDark = Color.ParseColor("#be123c");
    public static readonly Color RedText = Color.ParseColor("#fb7185");
    public static readonly Color Amber = Color.ParseColor("#fbbf24");
    public static readonly Color Indigo = Color.ParseColor("#818cf8");

    public static int Dp(Context context, float dp) => (int)Math.Round(dp * context.Resources!.DisplayMetrics!.Density);

    public static Color WithAlpha(Color color, float alpha) => Color.Argb((int)Math.Round(alpha * 255), color.R, color.G, color.B);

    public static GradientDrawable Rounded(Context context, Color fill, float radiusDp, Color? stroke = null, float strokeDp = 1)
    {
        var d = new GradientDrawable();
        d.SetColor(fill);
        d.SetCornerRadius(Dp(context, radiusDp));
        if (stroke is { } s)
            d.SetStroke(Math.Max(1, Dp(context, strokeDp)), s);
        return d;
    }

    // ---- Text ---------------------------------------------------------------------------------------------------

    public static TextView Label(Context context, string text = "", float sizeSp = 14f, Color? color = null, bool bold = false)
    {
        var tv = new TextView(context) { Text = text, TextSize = sizeSp };
        tv.SetTextColor(color ?? Text);
        if (bold)
            tv.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal), TypefaceStyle.Normal);
        tv.SetLineSpacing(0, 1.15f);
        return tv;
    }

    public static TextView Monospace(Context context, string text = "", float sizeSp = 13f, Color? color = null)
    {
        var tv = Label(context, text, sizeSp, color ?? Strong);
        tv.Typeface = Typeface.Monospace;
        return tv;
    }

    // ---- Buttons ------------------------------------------------------------------------------------------------

    public enum ButtonKind
    {
        /// <summary>Green, like the oscilloscope's Stream button: starts something.</summary>
        Run,
        /// <summary>Red, like its Freeze button: stops something.</summary>
        Stop,
        /// <summary>Cyan outline: a secondary action.</summary>
        Outline,
        /// <summary>Muted text only: a minor action.</summary>
        Ghost,
        /// <summary>Red text only: a destructive minor action.</summary>
        GhostDanger,
    }

    public static Button Button(Context context, string text, ButtonKind kind, Action onClick)
    {
        var b = new Button(context) { Text = text };
        b.SetAllCaps(false);
        b.StateListAnimator = null; // no Material elevation shadow
        b.SetMinHeight(0);
        b.SetMinimumHeight(0);
        b.SetMinWidth(0);
        b.SetMinimumWidth(0);
        b.TextSize = 15f;
        b.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal), TypefaceStyle.Normal);
        b.Click += (_, _) => onClick();
        Restyle(b, kind);
        return b;
    }

    public static void Restyle(Button b, ButtonKind kind)
    {
        var ctx = b.Context!;
        (Color fill, Color? stroke, Color text) = kind switch
        {
            ButtonKind.Run => (GreenDark, Green, Color.White),
            ButtonKind.Stop => (RedDark, Red, Color.White),
            ButtonKind.Outline => (WithAlpha(Accent, 0.08f), WithAlpha(Accent, 0.55f), Accent),
            ButtonKind.GhostDanger => (Color.Transparent, (Color?)null, RedText),
            _ => (Color.Transparent, (Color?)null, Muted),
        };
        bool ghost = kind is ButtonKind.Ghost or ButtonKind.GhostDanger;
        var content = Rounded(ctx, fill, 6, stroke);
        var mask = Rounded(ctx, Color.White, 6);
        b.Background = new RippleDrawable(ColorStateList.ValueOf(WithAlpha(Color.White, 0.18f)), content, mask);
        b.SetTextColor(text);
        int v = Dp(ctx, ghost ? 2 : 12), h = Dp(ctx, ghost ? 8 : 16);
        b.SetPadding(h, v, h, v);
    }

    /// <summary>Enabled state with the oscilloscope's dimmed look for disabled buttons.</summary>
    public static void SetEnabled(View v, bool enabled)
    {
        v.Enabled = enabled;
        v.Alpha = enabled ? 1f : 0.45f;
    }

    // ---- Panels -------------------------------------------------------------------------------------------------

    /// <summary>A .dso-panel: rounded slate card with a bold title over a divider. Returns the body to fill.</summary>
    public static LinearLayout Card(Context context, string title, out LinearLayout body, out TextView titleView, View? titleAccessory = null)
    {
        var card = new LinearLayout(context) { Orientation = Orientation.Vertical };
        card.Background = Rounded(context, Panel, 8, PanelBorder);
        int p = Dp(context, 14);
        card.SetPadding(p, Dp(context, 10), p, p);

        var header = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        titleView = Label(context, title.ToUpperInvariant(), 12.5f, Title, bold: true);
        titleView.LetterSpacing = 0.08f;
        header.AddView(titleView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        if (titleAccessory != null)
            header.AddView(titleAccessory);
        header.SetPadding(0, 0, 0, Dp(context, 8));
        card.AddView(header);

        var divider = new View(context);
        divider.SetBackgroundColor(Divider);
        card.AddView(divider, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(context, 1))));

        body = new LinearLayout(context) { Orientation = Orientation.Vertical };
        body.SetPadding(0, Dp(context, 10), 0, 0);
        card.AddView(body);
        return card;
    }

    public static LinearLayout.LayoutParams Stacked(Context context, float topDp = 10) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(context, topDp) };

    // ---- Inputs -------------------------------------------------------------------------------------------------

    public static EditText Field(Context context, string hint, string text, Android.Text.InputTypes input)
    {
        var e = new EditText(context) { Hint = hint, Text = text, InputType = input, TextSize = 15f };
        e.SetSingleLine(true);
        e.SetTextColor(Strong);
        e.SetHintTextColor(Dim);
        e.Background = Rounded(context, FieldBg, 6, TopbarBorder);
        int p = Dp(context, 12);
        e.SetPadding(p, Dp(context, 10), p, Dp(context, 10));
        return e;
    }

    /// <summary>A labelled switch tinted with the accent.</summary>
    public static Switch Switch(Context context, string text, bool isChecked)
    {
        var s = new Switch(context) { Text = text, Checked = isChecked, TextSize = 14f };
        s.SetTextColor(Text);
        int[][] states = { new[] { Android.Resource.Attribute.StateChecked }, Array.Empty<int>() };
        s.ThumbTintList = new ColorStateList(states, new int[] { Accent, Muted });
        s.TrackTintList = new ColorStateList(states, new int[] { WithAlpha(Accent, 0.45f), TopbarBorder });
        s.SetPadding(0, Dp(context, 6), 0, Dp(context, 6));
        return s;
    }

    // ---- Status badge -------------------------------------------------------------------------------------------

    /// <summary>A .dso-badge: a tinted pill with a status dot that can pulse.</summary>
    public sealed class Badge
    {
        private readonly View _dot;
        private readonly TextView _text;
        private readonly ObjectAnimator _pulse;
        private Color? _color;

        public Badge(Context context)
        {
            Root = new LinearLayout(context) { Orientation = Orientation.Horizontal };
            Root.SetGravity(GravityFlags.CenterVertical);
            int h = Dp(context, 10), v = Dp(context, 5);
            Root.SetPadding(h, v, h + Dp(context, 2), v);
            _dot = new View(context);
            int size = Dp(context, 8);
            Root.AddView(_dot, new LinearLayout.LayoutParams(size, size) { RightMargin = Dp(context, 7) });
            _text = Label(context, "", 12.5f, bold: true);
            _text.SetSingleLine(true);
            _text.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            Root.AddView(_text);
            _pulse = ObjectAnimator.OfFloat(_dot, "alpha", 1f, 0.2f)!;
            _pulse.SetDuration(800);
            _pulse.RepeatCount = ValueAnimator.Infinite;
            _pulse.RepeatMode = ValueAnimatorRepeatMode.Reverse;
        }

        public LinearLayout Root { get; }

        public void Set(string text, Color color, bool pulse)
        {
            var ctx = Root.Context!;
            _text.Text = text;
            if (_color != color)
            {
                _color = color;
                _text.SetTextColor(color);
                var dot = new GradientDrawable();
                dot.SetShape(ShapeType.Oval);
                dot.SetColor(color);
                _dot.Background = dot;
                Root.Background = Rounded(ctx, WithAlpha(color, 0.14f), 999, WithAlpha(color, 0.4f));
            }
            if (pulse && !_pulse.IsStarted)
                _pulse.Start();
            else if (!pulse && _pulse.IsStarted)
            {
                _pulse.Cancel();
                _dot.Alpha = 1f;
            }
        }
    }
}
