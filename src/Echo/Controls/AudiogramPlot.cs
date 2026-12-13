// src/Echo/Controls/AudiogramPlot.cs
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Echo.Core.Audiometry;
using Echo.Core.ViewModels;

namespace Echo.Controls;

/// <summary>
/// Draws an audiogram: the left ear (blue, X markers) and right ear (red, O
/// markers) threshold curves over the fixed audiogram frequencies, log-spaced
/// on the x axis, dB HL from −10 (top) to 120 (bottom) on the y axis. An
/// optional reference series (the normal-hearing audiogram) is drawn as a
/// dashed grey line behind the curves. The extended frequencies (125 Hz,
/// 3 kHz) are drawn only when ShowExtended is set — hidden ones are excluded
/// from the axis entirely so the visible bands keep a familiar spread.
/// Redraws live: it observes the bound collection and every row's
/// LeftDb/RightDb property.
/// </summary>
public sealed class AudiogramPlot : Control
{
    public static readonly StyledProperty<IEnumerable?> RowsProperty =
        AvaloniaProperty.Register<AudiogramPlot, IEnumerable?>(nameof(Rows));

    public static readonly StyledProperty<IEnumerable?> ReferenceProperty =
        AvaloniaProperty.Register<AudiogramPlot, IEnumerable?>(nameof(Reference));

    public static readonly StyledProperty<bool> ShowExtendedProperty =
        AvaloniaProperty.Register<AudiogramPlot, bool>(nameof(ShowExtended));

    static AudiogramPlot()
    {
        AffectsRender<AudiogramPlot>(RowsProperty, ReferenceProperty, ShowExtendedProperty);
    }

    /// <summary>ItemsSource of AudiogramRowViewModel (or anything with Hz, LeftDb, RightDb).</summary>
    public IEnumerable? Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    /// <summary>ItemsSource of FrequencyThresholds drawn as the dashed reference.</summary>
    public IEnumerable? Reference
    {
        get => GetValue(ReferenceProperty);
        set => SetValue(ReferenceProperty, value);
    }

    /// <summary>Whether the extended frequencies (125 Hz / 3 kHz) get their own
    /// axis slot, grid lines, labels and curve points.</summary>
    public bool ShowExtended
    {
        get => GetValue(ShowExtendedProperty);
        set => SetValue(ShowExtendedProperty, value);
    }

    private INotifyCollectionChanged? _observedCollection;
    private readonly List<INotifyPropertyChanged> _observedRows = [];

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RowsProperty)
        {
            ObserveRows(change.NewValue as IEnumerable);
        }

        if (change.Property == RowsProperty || change.Property == ReferenceProperty)
        {
            InvalidateVisual();
        }
    }

    private void ObserveRows(IEnumerable? rows)
    {
        foreach (INotifyPropertyChanged row in _observedRows)
        {
            row.PropertyChanged -= OnRowChanged;
        }

        _observedRows.Clear();

        if (_observedCollection is not null)
        {
            _observedCollection.CollectionChanged -= OnCollectionChanged;
        }

        _observedCollection = rows as INotifyCollectionChanged;
        if (_observedCollection is not null)
        {
            _observedCollection.CollectionChanged += OnCollectionChanged;
        }

        if (rows is not null)
        {
            foreach (INotifyPropertyChanged row in rows.OfType<INotifyPropertyChanged>())
            {
                row.PropertyChanged += OnRowChanged;
                _observedRows.Add(row);
            }
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ObserveRows(Rows);
        InvalidateVisual();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        const double padLeft = 34, padTop = 12, padRight = 10, padBottom = 22;
        double plotW = Bounds.Width - padLeft - padRight;
        double plotH = Bounds.Height - padTop - padBottom;
        if (plotW <= 20 || plotH <= 20)
        {
            return;
        }

        IReadOnlyList<int> frequencies = Audiogram.VisibleFrequencies(ShowExtended);
        double logMin = Math.Log10(frequencies[0]);
        double logMax = Math.Log10(frequencies[^1]);
        double dbSpan = Audiogram.MaxDb - Audiogram.MinDb;

        double X(int hz) => padLeft + (Math.Log10(hz) - logMin) / (logMax - logMin) * plotW;
        double Y(double db) => padTop + (db - Audiogram.MinDb) / dbSpan * plotH;

        var frameBrush = new SolidColorBrush(Color.FromUInt32(0x33000000));
        var gridBrush = new SolidColorBrush(Color.FromUInt32(0x1E000000));
        var minorGridBrush = new SolidColorBrush(Color.FromUInt32(0x10000000));
        var labelBrush = new SolidColorBrush(Color.FromUInt32(0x99000000));
        var referenceBrush = new SolidColorBrush(Color.FromUInt32(0x8A808080));
        var leftBrush = new SolidColorBrush(Color.FromUInt32(0xFF1565C0));   // blue, left ear
        var rightBrush = new SolidColorBrush(Color.FromUInt32(0xFFC62828));  // red, right ear

        // Horizontal grid: light lines every 10 dB, stronger lines + labels every 20 dB.
        for (int db = Audiogram.MinDb; db <= Audiogram.MaxDb; db += 10)
        {
            double y = Y(db);
            bool major = db % 20 == 0;
            context.DrawLine(new Pen(major ? gridBrush : minorGridBrush),
                new Point(padLeft, y), new Point(padLeft + plotW, y));
            if (major)
            {
                // Invariant: dB axis numbers stay Western digits on every device locale.
                var ft = Text(db.ToString(CultureInfo.InvariantCulture), labelBrush);
                context.DrawText(ft, new Point(padLeft - 5 - ft.Width, y - ft.Height / 2));
            }
        }

        // Vertical grid + frequency labels (extended ones only when shown).
        foreach (int hz in frequencies)
        {
            double x = X(hz);
            context.DrawLine(new Pen(gridBrush), new Point(x, padTop), new Point(x, padTop + plotH));
            var ft = Text(Audiogram.Label(hz), labelBrush);
            context.DrawText(ft, new Point(x - ft.Width / 2, padTop + plotH + 4));
        }

        context.DrawLine(new Pen(frameBrush), new Point(padLeft, padTop), new Point(padLeft + plotW, padTop));
        context.DrawLine(new Pen(frameBrush), new Point(padLeft + plotW, padTop), new Point(padLeft + plotW, padTop + plotH));

        // Curves + markers, clipped to the plot area.
        var clip = context.PushClip(new Rect(padLeft, padTop, plotW, plotH));

        if (Reference is not null)
        {
            Point[] pts = Reference.OfType<FrequencyThresholds>()
                .Where(r => frequencies.Contains(r.Hz))
                .OrderBy(r => r.Hz)
                .Select(r => new Point(X(r.Hz), Y((r.LeftDb + r.RightDb) / 2.0)))
                .ToArray();
            DrawCurve(context, pts, new Pen(referenceBrush, 1.5, new DashStyle([4, 3], 0)), null, referenceBrush);
        }

        List<AudiogramRowViewModel> rows = Rows?.OfType<AudiogramRowViewModel>()
            .Where(r => frequencies.Contains(r.Hz))
            .OrderBy(r => r.Hz).ToList() ?? [];
        DrawCurve(context,
            rows.Select(r => new Point(X(r.Hz), Y(r.LeftDb))).ToArray(),
            new Pen(leftBrush, 2, null, PenLineCap.Round, PenLineJoin.Round), 'X', leftBrush);
        DrawCurve(context,
            rows.Select(r => new Point(X(r.Hz), Y(r.RightDb))).ToArray(),
            new Pen(rightBrush, 2, null, PenLineCap.Round, PenLineJoin.Round), 'O', rightBrush);

        clip.Dispose();

        // Compact legend, top-right.
        double lx = padLeft + plotW - 108, ly = padTop + 8;
        DrawMarker(context, new Point(lx, ly), 'X', leftBrush);
        DrawMarker(context, new Point(lx + 44, ly), 'O', rightBrush);
        var leftLabel = Text("left", leftBrush);
        var rightLabel = Text("right", rightBrush);
        context.DrawText(leftLabel, new Point(lx + 7, ly - leftLabel.Height / 2));
        context.DrawText(rightLabel, new Point(lx + 51, ly - rightLabel.Height / 2));
    }

    private static void DrawCurve(DrawingContext context, Point[] pts, Pen linePen, char? marker, IBrush markerBrush)
    {
        for (int i = 0; i + 1 < pts.Length; i++)
        {
            context.DrawLine(linePen, pts[i], pts[i + 1]);
        }

        if (marker is not null)
        {
            foreach (Point p in pts)
            {
                DrawMarker(context, p, marker.Value, markerBrush);
            }
        }
    }

    private static void DrawMarker(DrawingContext context, Point p, char kind, IBrush color)
    {
        if (kind == 'X')
        {
            context.DrawLine(new Pen(color, 2, null, PenLineCap.Round),
                new Point(p.X - 4, p.Y - 4), new Point(p.X + 4, p.Y + 4));
            context.DrawLine(new Pen(color, 2, null, PenLineCap.Round),
                new Point(p.X - 4, p.Y + 4), new Point(p.X + 4, p.Y - 4));
        }
        else
        {
            context.DrawEllipse(null, new Pen(color, 2), new Rect(p.X - 4, p.Y - 4, 8, 8));
        }
    }

    private static FormattedText Text(string value, IBrush foreground) =>
        new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 10, foreground);
}
