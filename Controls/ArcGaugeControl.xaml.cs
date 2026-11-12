using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using UserControl = System.Windows.Controls.UserControl;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace PaDDY.Controls
{
    public partial class ArcGaugeControl : UserControl
    {
        private bool _isDragging;
        private Point _dragStartPoint;
        private double _dragStartValue;

        private const double StartAngle = -110.0;
        private const double EndAngle = 110.0;
        private const double TotalAngleRange = EndAngle - StartAngle;

        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(nameof(Value), typeof(double), typeof(ArcGaugeControl),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged));

        public static readonly DependencyProperty MinimumProperty =
            DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(ArcGaugeControl),
                new PropertyMetadata(-24.0, OnMinMaxChanged));

        public static readonly DependencyProperty MaximumProperty =
            DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(ArcGaugeControl),
                new PropertyMetadata(24.0, OnMinMaxChanged));

        public static readonly DependencyProperty TitleProperty =
            DependencyProperty.Register(nameof(Title), typeof(string), typeof(ArcGaugeControl),
                new PropertyMetadata("Master Gain", OnLabelChanged));

        public static readonly DependencyProperty SubtitleProperty =
            DependencyProperty.Register(nameof(Subtitle), typeof(string), typeof(ArcGaugeControl),
                new PropertyMetadata("OUTPUT BUS", OnLabelChanged));

        public static readonly DependencyProperty UnitProperty =
            DependencyProperty.Register(nameof(Unit), typeof(string), typeof(ArcGaugeControl),
                new PropertyMetadata("dB", OnLabelChanged));

        public static readonly DependencyProperty StepProperty =
            DependencyProperty.Register(nameof(Step), typeof(double), typeof(ArcGaugeControl),
                new PropertyMetadata(0.5));

        public double Value
        {
            get => (double)GetValue(ValueProperty);
            set => SetValue(ValueProperty, value);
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

        public string Title
        {
            get => (string)GetValue(TitleProperty);
            set => SetValue(TitleProperty, value);
        }

        public string Subtitle
        {
            get => (string)GetValue(SubtitleProperty);
            set => SetValue(SubtitleProperty, value);
        }

        public string Unit
        {
            get => (string)GetValue(UnitProperty);
            set => SetValue(UnitProperty, value);
        }

        public double Step
        {
            get => (double)GetValue(StepProperty);
            set => SetValue(StepProperty, value);
        }

        private Action? _themeUnsubscribe;

        private Geometry? _cachedTrackGeometry;

        public ArcGaugeControl()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                UpdateThemeGlow();
                UpdateVisuals();
                _themeUnsubscribe?.Invoke();
                Helpers.ThemeManager.ThemeChanged += OnThemeChanged;
                _themeUnsubscribe = () => Helpers.ThemeManager.ThemeChanged -= OnThemeChanged;
            };
            Unloaded += (_, _) =>
            {
                _themeUnsubscribe?.Invoke();
                _themeUnsubscribe = null;
            };
        }

        private void OnThemeChanged()
        {
            UpdateThemeGlow();
        }

        private void UpdateThemeGlow()
        {
            try
            {
                var accentResource = TryFindResource("AccentGreenBrush");
                if (accentResource is SolidColorBrush scb && ArcGlowEffect != null)
                {
                    ArcGlowEffect.Color = scb.Color;
                }
            }
            catch { }
        }

        private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ArcGaugeControl gauge) gauge.UpdateVisuals();
        }

        private static void OnMinMaxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ArcGaugeControl gauge) gauge.UpdateVisuals();
        }

        private static void OnLabelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ArcGaugeControl gauge) gauge.UpdateVisuals();
        }

        private void UpdateVisuals()
        {
            double min = Minimum;
            double max = Maximum;
            if (max <= min) max = min + 1.0;

            double val = Math.Clamp(Value, min, max);
            double norm = (val - min) / (max - min);

            double currentAngle = StartAngle + (norm * TotalAngleRange);
            NeedleRotation.Angle = currentAngle;

            double radius = 70.0;
            Point center = new Point(85.0, 85.0);

            _cachedTrackGeometry ??= CreateArcGeometry(center, radius, StartAngle, EndAngle);
            TrackArc.Data = _cachedTrackGeometry;
            ValueArc.Data = CreateArcGeometry(center, radius, StartAngle, currentAngle);

            if (TitleText != null) TitleText.Text = Title;
            if (SubtitleText != null) SubtitleText.Text = Subtitle;

            string formattedVal;
            if (Unit == "dB")
            {
                formattedVal = val == 0.0 ? "0.0 dB" : $"{val:+0.0;-0.0} dB";
            }
            else if (Unit == "st" || Unit == "semitones")
            {
                formattedVal = $"{val:+0;-0;0} st";
            }
            else if (Unit == "x")
            {
                formattedVal = $"{val:0.00}x";
            }
            else if (Unit == "%")
            {
                formattedVal = $"{val:0}%";
            }
            else if (string.IsNullOrEmpty(Unit))
            {
                formattedVal = $"{val:0.00}";
            }
            else
            {
                formattedVal = $"{val:0.0} {Unit}";
            }

            if (GainValueText != null) GainValueText.Text = formattedVal;
            ToolTip = $"{Title}: {formattedVal}";
        }

        private static Geometry CreateArcGeometry(Point center, double radius, double startAngleDeg, double endAngleDeg)
        {
            if (Math.Abs(endAngleDeg - startAngleDeg) < 0.1)
                return Geometry.Empty;

            double startRad = (startAngleDeg - 90.0) * Math.PI / 180.0;
            double endRad = (endAngleDeg - 90.0) * Math.PI / 180.0;

            Point startPoint = new Point(
                center.X + radius * Math.Cos(startRad),
                center.Y + radius * Math.Sin(startRad));

            Point endPoint = new Point(
                center.X + radius * Math.Cos(endRad),
                center.Y + radius * Math.Sin(endRad));

            bool isLargeArc = Math.Abs(endAngleDeg - startAngleDeg) > 180.0;

            PathGeometry geom = new PathGeometry();
            PathFigure fig = new PathFigure
            {
                StartPoint = startPoint,
                IsClosed = false
            };

            fig.Segments.Add(new ArcSegment
            {
                Point = endPoint,
                Size = new Size(radius, radius),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = isLargeArc
            });

            geom.Figures.Add(fig);
            geom.Freeze();
            return geom;
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                _isDragging = true;
                _dragStartPoint = e.GetPosition(this);
                _dragStartValue = Value;
                CaptureMouse();
                Focus();
                e.Handled = true;
            }
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_isDragging)
            {
                Point currentPoint = e.GetPosition(this);
                double deltaY = _dragStartPoint.Y - currentPoint.Y;
                double deltaX = currentPoint.X - _dragStartPoint.X;

                double totalDelta = deltaY + (deltaX * 0.5);
                double range = Maximum - Minimum;
                double valChange = (totalDelta / 160.0) * range;

                double newValue = Math.Clamp(_dragStartValue + valChange, Minimum, Maximum);
                Value = Math.Round(newValue, 1);
                e.Handled = true;
            }
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_isDragging)
            {
                _isDragging = false;
                ReleaseMouseCapture();
                e.Handled = true;
            }
        }

        private void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            double change = e.Delta > 0 ? Step : -Step;
            Value = Math.Clamp(Math.Round((Value + change) / Step) * Step, Minimum, Maximum);
            e.Handled = true;
        }
    }
}
