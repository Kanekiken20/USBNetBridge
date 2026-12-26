using System.Globalization;
using System.Windows;
using System.Windows.Media;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace USBNetBridge.UI.Controls;

/// <summary>
/// High-performance native WPF 60-second dual-series Download/Upload throughput sparkline.
/// Uses direct DrawingContext rendering for crisp DPI-aware lines and gradient fills.
/// </summary>
public sealed class SpeedSparklineControl : FrameworkElement
{
    private const int MaxSamples = 60;

    private readonly double[] _downloadSamples = new double[MaxSamples];
    private readonly double[] _uploadSamples = new double[MaxSamples];
    private int _sampleCount;
    private int _writeIndex;

    private static readonly WpfColor DownloadColor = WpfColor.FromRgb(0x38, 0xBD, 0xF8);
    private static readonly WpfColor UploadColor = WpfColor.FromRgb(0xA7, 0x8B, 0xFA);
    private static readonly WpfBrush GridBrush = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x28, 0x94, 0xA3, 0xB8)));
    private static readonly WpfBrush AxisTextBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x94, 0xA3, 0xB8)));
    private static readonly WpfBrush EmptyTextBrush = Freeze(new SolidColorBrush(WpfColor.FromRgb(0x64, 0x74, 0x8B)));
    private static readonly WpfBrush DownloadLegendBrush = Freeze(new SolidColorBrush(DownloadColor));
    private static readonly WpfBrush UploadLegendBrush = Freeze(new SolidColorBrush(UploadColor));
    private static readonly WpfPen GridPen = Freeze(new WpfPen(GridBrush, 1.0) { DashStyle = DashStyles.Dash });
    private static readonly WpfPen DownloadPen = Freeze(new WpfPen(DownloadLegendBrush, 2.0) { LineJoin = PenLineJoin.Round });
    private static readonly WpfPen UploadPen = Freeze(new WpfPen(UploadLegendBrush, 1.5) { LineJoin = PenLineJoin.Round });
    private static readonly Typeface LabelTypeface = new(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public SpeedSparklineControl()
    {
        SnapsToDevicePixels = true;
        ClipToBounds = true;
    }

    public void AddSample(double downloadMbps, double uploadMbps)
    {
        _downloadSamples[_writeIndex] = Math.Max(0.0, downloadMbps);
        _uploadSamples[_writeIndex] = Math.Max(0.0, uploadMbps);
        _writeIndex = (_writeIndex + 1) % MaxSamples;
        if (_sampleCount < MaxSamples)
        {
            _sampleCount++;
        }

        InvalidateVisual();
    }

    public void Reset()
    {
        Array.Clear(_downloadSamples, 0, _downloadSamples.Length);
        Array.Clear(_uploadSamples, 0, _uploadSamples.Length);
        _sampleCount = 0;
        _writeIndex = 0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 40 || height < 40)
        {
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        const double topPad = 24;
        const double bottomPad = 14;
        const double leftPad = 6;
        const double rightPad = 6;

        double plotWidth = Math.Max(1, width - leftPad - rightPad);
        double plotHeight = Math.Max(1, height - topPad - bottomPad);

        // Compute ordered samples and dynamic ceiling
        double[] dl = new double[MaxSamples];
        double[] ul = new double[MaxSamples];
        double maxVal = 0.0;

        int start = _sampleCount < MaxSamples ? 0 : _writeIndex;
        int offset = MaxSamples - _sampleCount;
        for (int i = 0; i < _sampleCount; i++)
        {
            int src = (start + i) % MaxSamples;
            double d = _downloadSamples[src];
            double u = _uploadSamples[src];
            dl[offset + i] = d;
            ul[offset + i] = u;
            if (d > maxVal) maxVal = d;
            if (u > maxVal) maxVal = u;
        }

        double ceiling = ComputeCeiling(maxVal);

        // Draw horizontal gridlines (0%, 50%, 100%)
        for (int i = 0; i <= 2; i++)
        {
            double y = topPad + (plotHeight * i / 2.0);
            dc.DrawLine(GridPen, new WpfPoint(leftPad, y), new WpfPoint(leftPad + plotWidth, y));
        }

        // Draw legend top-left
        dc.DrawEllipse(DownloadLegendBrush, null, new WpfPoint(leftPad + 4, 10), 3.5, 3.5);
        var dlLegend = CreateText("Download", 11, AxisTextBrush, dpi);
        dc.DrawText(dlLegend, new WpfPoint(leftPad + 12, 3));

        double ulLegendX = leftPad + 12 + dlLegend.Width + 14;
        dc.DrawEllipse(UploadLegendBrush, null, new WpfPoint(ulLegendX, 10), 3.5, 3.5);
        var ulLegend = CreateText("Upload", 11, AxisTextBrush, dpi);
        dc.DrawText(ulLegend, new WpfPoint(ulLegendX + 8, 3));

        // Draw scale ceiling top-right
        var maxLabel = CreateText($"Scale: {ceiling:0} Mbps  •  60s", 11, AxisTextBrush, dpi);
        dc.DrawText(maxLabel, new WpfPoint(Math.Max(ulLegendX + 60, width - rightPad - maxLabel.Width), 3));

        if (maxVal <= 0.001)
        {
            var emptyText = CreateText("Live tunnel throughput chart — waiting for traffic", 12, EmptyTextBrush, dpi);
            dc.DrawText(
                emptyText,
                new WpfPoint(
                    leftPad + (plotWidth - emptyText.Width) / 2.0,
                    topPad + (plotHeight - emptyText.Height) / 2.0));
            return;
        }

        // Draw Upload series first (behind Download)
        DrawSeries(dc, ul, ceiling, leftPad, topPad, plotWidth, plotHeight, UploadColor, UploadPen, fillTopAlpha: 0x30);

        // Draw Download series on top
        DrawSeries(dc, dl, ceiling, leftPad, topPad, plotWidth, plotHeight, DownloadColor, DownloadPen, fillTopAlpha: 0x55);
    }

    private static void DrawSeries(
        DrawingContext dc,
        double[] values,
        double ceiling,
        double left,
        double top,
        double plotWidth,
        double plotHeight,
        WpfColor baseColor,
        WpfPen strokePen,
        byte fillTopAlpha)
    {
        double bottom = top + plotHeight;
        double stepX = plotWidth / (MaxSamples - 1);

        var lineGeo = new StreamGeometry();
        var areaGeo = new StreamGeometry();

        using (StreamGeometryContext lctx = lineGeo.Open())
        using (StreamGeometryContext actx = areaGeo.Open())
        {
            for (int i = 0; i < MaxSamples; i++)
            {
                double clamped = Math.Clamp(values[i] / ceiling, 0.0, 1.0);
                double x = left + i * stepX;
                double y = bottom - (clamped * plotHeight);

                if (i == 0)
                {
                    lctx.BeginFigure(new WpfPoint(x, y), isFilled: false, isClosed: false);
                    actx.BeginFigure(new WpfPoint(x, bottom), isFilled: true, isClosed: true);
                    actx.LineTo(new WpfPoint(x, y), isStroked: false, isSmoothJoin: false);
                }
                else
                {
                    lctx.LineTo(new WpfPoint(x, y), isStroked: true, isSmoothJoin: true);
                    actx.LineTo(new WpfPoint(x, y), isStroked: false, isSmoothJoin: true);
                }
            }

            actx.LineTo(new WpfPoint(left + plotWidth, bottom), isStroked: false, isSmoothJoin: false);
        }

        lineGeo.Freeze();
        areaGeo.Freeze();

        var fillBrush = new LinearGradientBrush(
            WpfColor.FromArgb(fillTopAlpha, baseColor.R, baseColor.G, baseColor.B),
            WpfColor.FromArgb(0x05, baseColor.R, baseColor.G, baseColor.B),
            new WpfPoint(0, 0),
            new WpfPoint(0, 1));
        fillBrush.Freeze();

        dc.DrawGeometry(fillBrush, null, areaGeo);
        dc.DrawGeometry(null, strokePen, lineGeo);
    }

    private static double ComputeCeiling(double maxVal)
    {
        if (maxVal <= 8) return 10;
        if (maxVal <= 20) return 25;
        if (maxVal <= 45) return 50;
        if (maxVal <= 95) return 100;
        if (maxVal <= 220) return 250;
        if (maxVal <= 450) return 500;
        return 1000;
    }

    private static FormattedText CreateText(string text, double size, WpfBrush brush, double pixelsPerDip)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            System.Windows.FlowDirection.LeftToRight,
            LabelTypeface,
            size,
            brush,
            pixelsPerDip);
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
