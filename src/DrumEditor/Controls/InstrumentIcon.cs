using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DrumEditor.Domain;

namespace DrumEditor.Controls;

public sealed class InstrumentIcon : FrameworkElement
{
    public Instrument Instrument { get; init; }
    public InstrumentIcon() { Width = 28; Height = 24; ToolTip = InstrumentCatalog.Get(Instrument).Name; }
    protected override void OnRender(DrawingContext dc)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(60, 211, 163)), 1.6);
        var fill = new SolidColorBrush(Color.FromRgb(30, 63, 57));
        if (Instrument == Instrument.Kick)
        {
            dc.DrawEllipse(fill, pen, new Point(14, 12), 10, 10);
            dc.DrawEllipse(null, pen, new Point(14, 12), 6, 6);
            dc.DrawLine(pen, new Point(6,20), new Point(3,24));
            dc.DrawLine(pen, new Point(22,20), new Point(25,24));
        }
        else if (Instrument is Instrument.HiHat or Instrument.OpenHH or Instrument.Crash or Instrument.Ride or Instrument.Splash or Instrument.RideBell)
        {
            dc.DrawEllipse(fill, pen, new Point(14, 8), 12, 3);
            dc.DrawLine(pen, new Point(14,5), new Point(14,22));
            dc.DrawLine(pen, new Point(14,19), new Point(7,24));
            dc.DrawLine(pen, new Point(14,19), new Point(21,24));
        }
        else
        {
            dc.DrawRectangle(fill, pen, new Rect(3,7,22,12));
            dc.DrawEllipse(fill, pen, new Point(14,7), 11, 4);
            dc.DrawLine(pen,new Point(7,10),new Point(7,19));
            dc.DrawLine(pen,new Point(21,10),new Point(21,19));
        }
    }
}
