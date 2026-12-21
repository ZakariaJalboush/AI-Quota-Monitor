using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AiQuotaMonitor.Presentation;

public sealed class PixelWordmark : FrameworkElement
{
    public const int BaseSteps = 8;
    public const int LockGap = 3;

    private static readonly char[] Pool =
        ['A', 'C', 'D', 'E', 'H', 'J', 'K', 'L', 'N', 'O', 'P', 'R', 'S', 'T', 'U', 'X', 'Z'];

    private static readonly Dictionary<char, string[]> Glyphs = new()
    {
        ['A'] = ["1111", "1221", "1111", "1221", "1221"],
        ['C'] = ["1111", "1222", "1222", "1222", "1111"],
        ['D'] = ["1112", "1221", "1221", "1221", "1112"],
        ['E'] = ["1111", "1222", "1112", "1222", "1111"],
        ['H'] = ["1221", "1221", "1111", "1221", "1221"],
        ['J'] = ["2221", "2221", "2221", "1221", "1111"],
        ['K'] = ["1221", "1212", "1122", "1212", "1221"],
        ['L'] = ["1222", "1222", "1222", "1222", "1111"],
        ['N'] = ["1111", "1221", "1221", "1221", "1221"],
        ['O'] = ["1111", "1221", "1221", "1221", "1111"],
        ['P'] = ["1111", "1221", "1111", "1222", "1222"],
        ['R'] = ["1111", "1221", "1112", "1212", "1221"],
        ['S'] = ["1111", "1222", "1111", "2221", "1111"],
        ['T'] = ["1111", "2112", "2112", "2112", "2112"],
        ['U'] = ["1221", "1221", "1221", "1221", "1111"],
        ['X'] = ["1221", "2112", "2112", "2112", "1221"],
        ['Z'] = ["1111", "2221", "2112", "1222", "1111"],
    };

    private static readonly Brush AccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC)));
    private static readonly Brush LightBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0xF2, 0xFF)));
    private static readonly Brush ScrambleBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x35, 0x50, 0x78)));
    private static readonly Brush ShadowBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x13, 0x23, 0x3E)));
    private static readonly Brush OuterGlowBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x18, 0x38, 0xBD, 0xF8)));
    private static readonly Brush InnerGlowBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x28, 0x38, 0xBD, 0xF8)));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(PixelWordmark),
        new FrameworkPropertyMetadata("ZACKCODE",
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SplitIndexProperty = DependencyProperty.Register(
        nameof(SplitIndex), typeof(int), typeof(PixelWordmark),
        new FrameworkPropertyMetadata(4, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CellSizeProperty = DependencyProperty.Register(
        nameof(CellSize), typeof(double), typeof(PixelWordmark),
        new FrameworkPropertyMetadata(6d,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LetterGapProperty = DependencyProperty.Register(
        nameof(LetterGap), typeof(double), typeof(PixelWordmark),
        new FrameworkPropertyMetadata(8d,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly DispatcherTimer _timer;
    private int _step;
    private bool _animating;

    public PixelWordmark()
    {
        SnapsToDevicePixels = true;
        Cursor = Cursors.Hand;
        Focusable = true;
        AutomationProperties.SetName(this, "ZackCode");

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(65) };
        _timer.Tick += OnTick;

        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false) Stop();
        };
        Unloaded += (_, _) => Stop();
    }

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public int SplitIndex { get => (int)GetValue(SplitIndexProperty); set => SetValue(SplitIndexProperty, value); }
    public double CellSize { get => (double)GetValue(CellSizeProperty); set => SetValue(CellSizeProperty, value); }
    public double LetterGap { get => (double)GetValue(LetterGapProperty); set => SetValue(LetterGapProperty, value); }
    public bool IsAnimating => _animating;

    public static string[] GlyphFor(char c) =>
        Glyphs.TryGetValue(char.ToUpperInvariant(c), out var rows) ? rows : Glyphs['O'];

    public static int TotalSteps(string text) =>
        string.IsNullOrEmpty(text) ? 0 : BaseSteps + (text.Length - 1) * LockGap;

    public static (char Glyph, bool Locked, double VerticalOffset) ResolveGlyph(string text, int index, int step)
    {
        if (string.IsNullOrEmpty(text) || index < 0 || index >= text.Length)
            return ('O', true, 0);

        char target = char.ToUpperInvariant(text[index]);
        int lockAt = BaseSteps + index * LockGap;
        if (step >= lockAt)
            return (target, true, 0);

        int raw = (Pool.Length * 8 - step - index * 3) % Pool.Length;
        if (raw < 0) raw += Pool.Length;
        double offset = (step + index) % 2 == 0 ? -3.0 : -1.0;
        return (Pool[raw], false, offset);
    }

    public void Play()
    {
        if (string.IsNullOrEmpty(Text)) return;
        _timer.Stop();
        _step = 0;
        _animating = true;
        InvalidateVisual();
        _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        if (!_animating) return;
        _animating = false;
        _step = TotalSteps(Text);
        InvalidateVisual();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _step++;
        if (_step >= TotalSteps(Text))
        {
            _timer.Stop();
            _animating = false;
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        Play();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Enter or Key.Space)
        {
            Play();
            e.Handled = true;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        string word = Text ?? string.Empty;
        if (word.Length == 0) return Size.Empty;
        double cell = Math.Max(2, CellSize);
        double gap = Math.Max(0, LetterGap);
        double pad = 6;
        double width = word.Length * (4 * cell) + Math.Max(0, word.Length - 1) * gap + pad * 2;
        double height = 5 * cell + pad * 2;
        return new Size(width, height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        string word = Text ?? string.Empty;
        if (word.Length == 0) return;

        double cell = Math.Max(2, CellSize);
        double gap = Math.Max(0, LetterGap);
        double glyphW = 4 * cell;
        double glyphH = 5 * cell;
        double totalW = word.Length * glyphW + Math.Max(0, word.Length - 1) * gap;
        double startX = Math.Round((ActualWidth - totalW) / 2);
        double startY = Math.Round((ActualHeight - glyphH) / 2);

        // Transparent hit-test fill so clicking anywhere on the wordmark replays smoothly.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

        int effectiveStep = _animating ? _step : TotalSteps(word);
        for (int i = 0; i < word.Length; i++)
        {
            var (glyphChar, locked, dy) = ResolveGlyph(word, i, effectiveStep);
            string[] rows = GlyphFor(glyphChar);
            double gx = startX + i * (glyphW + gap);
            double gy = startY + dy;

            bool isAccent = i < SplitIndex;
            Brush mainBrush = locked ? (isAccent ? AccentBrush : LightBrush) : ScrambleBrush;

            // Soft baby-blue neon halo behind locked accent letters ("ZACK").
            if (locked && isAccent)
            {
                for (int r = 0; r < 5; r++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        if (rows[r][c] != '1') continue;
                        double rx = gx + c * cell;
                        double ry = gy + r * cell;
                        dc.DrawRoundedRectangle(OuterGlowBrush, null,
                            new Rect(rx - 3.5, ry - 3.5, cell + 7, cell + 7), 3, 3);
                        dc.DrawRoundedRectangle(InnerGlowBrush, null,
                            new Rect(rx - 1.5, ry - 1.5, cell + 3, cell + 3), 1.5, 1.5);
                    }
                }
            }

            // Crisp recessed shadow and solid pixel blocks.
            for (int r = 0; r < 5; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    char v = rows[r][c];
                    if (v != '1' && v != '2') continue;
                    var rect = new Rect(gx + c * cell, gy + r * cell, cell, cell);
                    dc.DrawRectangle(v == '1' ? mainBrush : ShadowBrush, null, rect);
                }
            }
        }
    }

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
