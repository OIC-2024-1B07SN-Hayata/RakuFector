
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace FXForge.Controls;

public sealed class Knob : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(
            nameof(Value),
            typeof(double),
            typeof(Knob),
            new FrameworkPropertyMetadata(
                0.0,
                FrameworkPropertyMetadataOptions.AffectsRender |
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(
            nameof(Minimum),
            typeof(double),
            typeof(Knob),
            new FrameworkPropertyMetadata(
                0.0,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(
            nameof(Maximum),
            typeof(double),
            typeof(Knob),
            new FrameworkPropertyMetadata(
                100.0,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentProperty =
        DependencyProperty.Register(
            nameof(Accent),
            typeof(Brush),
            typeof(Knob),
            new FrameworkPropertyMetadata(
                Brushes.Goldenrod,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StepProperty =
        DependencyProperty.Register(
            nameof(Step),
            typeof(double),
            typeof(Knob),
            new PropertyMetadata(0.0));

    public static readonly DependencyProperty DisplayTextProperty =
        DependencyProperty.Register(
            nameof(DisplayText),
            typeof(string),
            typeof(Knob),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetCurrentValue(ValueProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public double Step
    {
        get => (double)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    public string? DisplayText
    {
        get => (string?)GetValue(DisplayTextProperty);
        set => SetValue(DisplayTextProperty, value);
    }

    // 通常操作の変更量は従来どおり。
    private double Increment =>
        Step > 0
            ? Step
            : (Maximum - Minimum) / 100;

    // 通常の数値は1ずつ。
    // 離散選択のノブは既存の選択刻みを使用する。
    private double FineIncrement =>
        Step > 0 ? Step : 1.0;

    // Shiftドラッグ時の操作感。
    // 大きくすると、よりゆっくり値が変わる。
    private const double FineDragPixelsPerStep = 6.0;

    private static bool ShiftPressed =>
        (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

    private Point _start;
    private Point _lastPosition;
    private double _initial;
    private double _fineRemainder;
    private bool _dragging;
    private bool _fineDrag;

    public Knob()
    {
        Cursor = Cursors.SizeNS;
        Focusable = true;
    }

    private void Change(double value)
    {
        if (!double.IsFinite(value) ||
            !double.IsFinite(Minimum) ||
            !double.IsFinite(Maximum) ||
            Maximum <= Minimum)
        {
            return;
        }

        if (Step > 0)
        {
            value =
                Math.Round(
                    value / Step,
                    MidpointRounding.AwayFromZero) * Step;
        }

        // SetCurrentValueを使うValueプロパティを通して、
        // 既存のバインディングを維持する。
        Value = Math.Clamp(value, Minimum, Maximum);
    }

    protected override void OnMouseLeftButtonDown(
        MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        Focus();

        RebaseDrag(
            e.GetPosition(this),
            ShiftPressed);

        _dragging = CaptureMouse();

        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (!_dragging || !IsMouseCaptured)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            ReleaseMouseCapture();
            return;
        }

        ApplyDrag(
            e.GetPosition(this),
            ShiftPressed);

        e.Handled = true;
    }

    private void RebaseDrag(
        Point position,
        bool fine)
    {
        _start = position;
        _lastPosition = position;
        _initial = Value;
        _fineRemainder = 0;
        _fineDrag = fine;
    }

    private void ApplyDrag(
        Point position,
        bool fine)
    {
        if (_fineDrag != fine)
        {
            // ドラッグ途中でShiftを押したり離したりした場合は、
            // 現在値を基準にし直して値の飛びを防ぐ。
            RebaseDrag(_lastPosition, fine);
        }

        if (fine)
        {
            // 上方向がプラス、下方向がマイナス。
            _fineRemainder +=
                _lastPosition.Y - position.Y;

            double steps = Math.Truncate(
                _fineRemainder / FineDragPixelsPerStep);

            if (steps != 0)
            {
                Change(
                    Value + steps * FineIncrement);

                _fineRemainder -=
                    steps * FineDragPixelsPerStep;
            }

            // 上限・下限の外へ動かした距離を貯めない。
            // 反対へ動かしたときにすぐ操作を再開できる。
            if ((Value >= Maximum && _fineRemainder > 0) ||
                (Value <= Minimum && _fineRemainder < 0))
            {
                _fineRemainder = 0;
            }
        }
        else
        {
            // 通常ドラッグは従来の感度を維持。
            Change(
                _initial +
                (_start.Y - position.Y) *
                (Maximum - Minimum) / 180);
        }

        _lastPosition = position;
    }

    protected override void OnMouseLeftButtonUp(
        MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        _dragging = false;
        _fineRemainder = 0;

        e.Handled = true;
    }

    protected override void OnLostMouseCapture(
        MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);

        _dragging = false;
        _fineRemainder = 0;
    }

    protected override void OnMouseWheel(
        MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);

        if (e.Delta == 0)
        {
            return;
        }

        double increment = ShiftPressed
            ? FineIncrement
            : Increment;

        Change(
            Value + Math.Sign(e.Delta) * increment);

        if (_dragging && IsMouseCaptured)
        {
            RebaseDrag(
                e.GetPosition(this),
                ShiftPressed);
        }

        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        double increment = ShiftPressed
            ? FineIncrement
            : Increment;

        if (e.Key is Key.Up or Key.Right)
        {
            Change(Value + increment);
        }
        else if (e.Key is Key.Down or Key.Left)
        {
            Change(Value - increment);
        }
        else
        {
            return;
        }

        if (_dragging && IsMouseCaptured)
        {
            RebaseDrag(
                Mouse.GetPosition(this),
                ShiftPressed);
        }

        e.Handled = true;
    }

    private static Geometry Arc(
        Point center,
        double radius,
        double sweep)
    {
        double angle = 135 * Math.PI / 180;
        double end = (135 + sweep) * Math.PI / 180;

        var path = new StreamGeometry();

        using (var context = path.Open())
        {
            context.BeginFigure(
                new Point(
                    center.X + radius * Math.Cos(angle),
                    center.Y + radius * Math.Sin(angle)),
                false,
                false);

            context.ArcTo(
                new Point(
                    center.X + radius * Math.Cos(end),
                    center.Y + radius * Math.Sin(end)),
                new Size(radius, radius),
                0,
                sweep > 180,
                SweepDirection.Clockwise,
                true,
                false);
        }

        path.Freeze();

        return path;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        dc.DrawRectangle(
            Brushes.Transparent,
            null,
            new Rect(RenderSize));

        double diameter =
            Math.Min(ActualWidth, ActualHeight) - 20;

        double radius =
            Math.Max(1, diameter / 2);

        var center = new Point(
            ActualWidth / 2,
            ActualHeight / 2);

        // 背景円弧
        var basePen = new Pen(
            new SolidColorBrush(
                Color.FromRgb(62, 69, 77)),
            12)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };

        // 進捗円弧
        var accentPen = new Pen(Accent, 12)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };

        dc.DrawGeometry(
            null,
            basePen,
            Arc(center, radius, 270));

        // 現在値の割合を算出
        double ratio = Math.Clamp(
            (Value - Minimum) /
            Math.Max(1e-6, Maximum - Minimum),
            0,
            1);

        if (ratio > .001)
        {
            dc.DrawGeometry(
                null,
                accentPen,
                Arc(center, radius, 270 * ratio));
        }

        // =====================================
        // 白い○印の描画処理（今回追加）
        // =====================================

        // 現在値に対応する角度を算出
        double markerAngle =
            (135 + 270 * ratio) * Math.PI / 180;

        // 円弧上の現在位置を算出
        var markerPosition = new Point(
            center.X + radius * Math.Cos(markerAngle),
            center.Y + radius * Math.Sin(markerAngle));

        // ○印の内側の色
        var markerFill = new SolidColorBrush(
            Color.FromRgb(17, 24, 33));

        // 白い枠線の太さ：5
        var markerPen = new Pen(Brushes.White, 5);

        // ○印の半径：9
        dc.DrawEllipse(
            markerFill,
            markerPen,
            markerPosition,
            9,
            9);

        // =====================================
        // 中央の数値表示
        // =====================================

        string label =
            DisplayText ??
            Value.ToString(
                "0",
                CultureInfo.CurrentCulture);

        double fontSize =
            Math.Clamp(diameter * .29, 24, 58);

        if (DisplayText is not null)
        {
            fontSize = Math.Min(
                fontSize,
                diameter * .8 /
                Math.Max(1, label.Length));
        }

        var text = new FormattedText(
            label,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI Semibold"),
            fontSize,
            Brushes.White,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

        dc.DrawText(
            text,
            new Point(
                center.X - text.Width / 2,
                center.Y - text.Height / 2));
    }
}
