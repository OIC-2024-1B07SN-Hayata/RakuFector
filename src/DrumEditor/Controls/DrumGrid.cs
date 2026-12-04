using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DrumEditor.Domain;
namespace DrumEditor.Controls;

public enum GridPart { Notes, Ruler, Velocity }

public sealed class DrumGrid : FrameworkElement
{
    public GridPart Part { get; set; }
    public Pattern Pattern { get; set; } = new();
    public enum EditTool { Input, RangeSelection, Delete }
    public EditTool Tool { get; set; }
    public event Action<Guid>? DeleteNote;
    public Guid? Selected;
    public HashSet<Guid> SelectedIds { get; set; } = [];
    public IReadOnlyCollection<int> SelectedBars { get; set; } = [];
    public int CursorTick;
    public event Action<int,ModifierKeys>? BarSelect;
    public event Action<Guid,bool>? MultiSelect;
    public event Action<HashSet<Guid>>? BoxSelect;
    public event Action<int>? MoveGroup;
    public event Action<int,int>? MoveAcross;
    public event Action<int>? CursorPosition;
    public event Action? PlainClick;
    int ghostRow;
    Point? boxOrigin; Rect? box;
    public event Action<Note?>? ContextNote;
    public event Action<int>? Seek;
    bool seeking;
    public double PlayTick;
    public bool Playing;
    public double Step { get; set; } = 30;
    public const double Row = 48, RulerHeight = 72, VelocityHeight = 174;
    public double RowHeight { get; set; } = Row;
    public double VelocityDisplayHeight { get; set; } = VelocityHeight;
    public Instrument[] Rows => InstrumentCatalog.All.Select(d => d.Id).ToArray();
    public event Action<Instrument, int>? Add;
    public event Action<Guid, int>? Move;
    public event Action<Guid, int>? Velocity;
    public event Action<Guid>? Select;
    Guid? drag;
    double originX, originY;
    int originalValue;
    int? ghost;
    bool committing;
    readonly Dictionary<Guid,int> noteWidths=[];
    double NotePixels(Note note)=>noteWidths.GetValueOrDefault(note.Id,GridTiming.Step(Pattern.GridDivision))/240d*Step;
    Note? HitNote(Point position)
    {
        int row=(int)(position.Y/RowHeight);
        if(row<0||row>=Rows.Length)return null;
        return Pattern.Notes.Where(n=>(int)n.Instrument==row)
            .Where(n=>position.X>=n.Tick/240d*Step-2 && position.X<n.Tick/240d*Step+NotePixels(n))
            .OrderBy(n=>Math.Abs(position.X-(n.Tick/240d*Step+NotePixels(n)/2))).FirstOrDefault();
    }
    public void Refresh()
    {
        noteWidths.Clear();
        foreach(var group in Pattern.Notes.GroupBy(n=>n.Instrument))
        {
            var notes=group.OrderBy(n=>n.Tick).ToArray();
            for(int i=0;i<notes.Length;i++)
                noteWidths[notes[i].Id]=Math.Min(Math.Min(240-notes[i].Tick%240,GridTiming.Step(Pattern.GridDivision)),
                    i+1<notes.Length?notes[i+1].Tick-notes[i].Tick:240);
        }
        Width = Pattern.Length / 240d * Step;
        Height = Part == GridPart.Ruler ? RulerHeight : Part == GridPart.Velocity ? VelocityDisplayHeight : Rows.Length * RowHeight;
        InvalidateVisual();
    }
    static Brush ColorBrush(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
    static readonly Brush Accent = ColorBrush("#3CD3A3"), NoteColor = ColorBrush("#35B38D"), Muted = ColorBrush("#7D8692"), White = ColorBrush("#CDD2DA"), Background = ColorBrush("#101216"), RowDark = ColorBrush("#0D1013"), RowLight = ColorBrush("#14181E");
    static readonly Pen ThinLine = new(ColorBrush("#252B33"), 1), BeatLine = new(ColorBrush("#363D46"), 1), BarLine = new(ColorBrush("#68717D"), 1), HorizontalLine = new(ColorBrush("#2A2F37"), 1);
    void Text(DrawingContext dc, string text, double x, double y, Brush brush) => dc.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 14, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x, y));
    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Background, null, new Rect(0, 0, Width, Height));
        var rows = Rows;
        if (Part == GridPart.Notes)
            for (int row = 0; row < rows.Length; row++)
            {
                dc.DrawRectangle(row % 2 == 0 ? RowLight : RowDark, null, new Rect(0, row * RowHeight, Width, RowHeight));
                dc.DrawLine(HorizontalLine, new Point(0, (row + 1) * RowHeight), new Point(Width, (row + 1) * RowHeight));
            }
        if(SelectedBars.Count > 0)
        {
            double selectionBarWidth = Pattern.BeatsPerBar * 4 * Step;
            var fill = new SolidColorBrush(Color.FromArgb(55,60,211,163));
            foreach(int bar in SelectedBars)
                dc.DrawRectangle(fill, null, new Rect((bar - 1) * selectionBarWidth, 0, selectionBarWidth, Height));
        }
        var scroll = FindScrollViewer();
        double offset = scroll?.HorizontalOffset ?? 0, visible = scroll?.ViewportWidth ?? Width;
        double gridTop = Part == GridPart.Ruler ? 42 : 0;
        double pixelsPerTick = Step / 240;
        double beatWidth = 960 * pixelsPerTick;
        int barTicks = Pattern.BeatsPerBar * 960;
        double barWidth = barTicks * pixelsPerTick;
        int barStride = 1;
        while (barWidth * barStride < 56) barStride *= 2;

        void DrawTicks(int spacing, Action<int, double> draw)
        {
            int first = Math.Max(0, (int)Math.Floor(offset / pixelsPerTick / spacing)) * spacing;
            int last = Math.Min(Pattern.Length, (int)Math.Ceiling((offset + visible) / pixelsPerTick));
            for (int tick = first; tick <= last; tick += spacing) draw(tick, tick * pixelsPerTick);
        }

        if (barWidth >= 8)
            DrawTicks(barTicks, (tick, x) => dc.DrawLine(BarLine, new Point(x, gridTop), new Point(x, Height)));
        else
            DrawTicks(barTicks * barStride, (tick, x) => dc.DrawLine(BarLine, new Point(x, gridTop), new Point(x, Height)));
        if (beatWidth >= 14)
            DrawTicks(960, (tick, x) =>
            {
                if (tick % barTicks != 0) dc.DrawLine(BeatLine, new Point(x, gridTop), new Point(x, Height));
            });
        int subdivision = GridTiming.Step(Pattern.GridDivision);
        if (subdivision * pixelsPerTick >= 8)
            DrawTicks(subdivision, (tick, x) =>
            {
                if (tick % 960 != 0) dc.DrawLine(ThinLine, new Point(x, gridTop), new Point(x, Height));
            });
        if (Part == GridPart.Ruler)
        {
            DrawTicks(barTicks * barStride, (tick, x) =>
            {
                if (tick < Pattern.Length) Text(dc, $"{tick / barTicks + 1}", x + 4, 48, White);
            });
            if (beatWidth >= 44)
                DrawTicks(960, (tick, x) =>
                {
                    if (tick % barTicks != 0) Text(dc, $"{tick / barTicks + 1}.{tick % barTicks / 960 + 1}", x + 4, 48, Muted);
                });
        }


        if (Part != GridPart.Ruler)
            foreach (var note in Pattern.Notes)
            {
                double x = (Part == GridPart.Notes && drag == note.Id && ghost.HasValue ? ghost.Value : note.Tick) / 240d * Step;
                if (x + Step < offset || x > offset + visible) continue;
                bool selected = SelectedIds.Contains(note.Id) || note.Id == Selected;
                if(Part==GridPart.Notes && drag.HasValue && ghost.HasValue && SelectedIds.Count>1 && SelectedIds.Contains(note.Id)) x=(note.Tick+ghost.Value-originalValue)/240d*Step;
                if (Part == GridPart.Notes)
                {
                    int row = Array.IndexOf(rows, note.Instrument);
                    if(Part==GridPart.Notes && drag.HasValue && SelectedIds.Contains(note.Id))row+=ghostRow;
                    if (row < 0 || row>=rows.Length) continue;
                    if(note.TimingOffsetTick!=0){double actual=Timing.EffectiveTick(Pattern,note)/240d*Step;dc.DrawLine(new Pen(White,1),new Point(actual,row*RowHeight+3),new Point(actual,(row+1)*RowHeight-3));}
                    dc.DrawRoundedRectangle(note.Instrument == Pattern.SelectedInstrument ? Accent : NoteColor, selected ? new Pen(White, Math.Min(2,NotePixels(note)*.15)) : null, new Rect(x + Math.Min(2,NotePixels(note)*.1), row * RowHeight + 6, Math.Max(.5,NotePixels(note)*.8), RowHeight - 12), 2, 2);
                }
                else if (note.Instrument == Pattern.SelectedInstrument)
                {
                    int velocity = drag == note.Id && ghost.HasValue ? ghost.Value : note.Velocity;
                    double y = Height - 10 - velocity / 127d * (Height - 25), cx = x + NotePixels(note) / 2;
                    dc.DrawRectangle(Accent, null, new Rect(cx - Math.Min(6,NotePixels(note)*.32), y, Math.Min(12,NotePixels(note)*.64), Height - 10 - y));
                    dc.DrawEllipse(Background, new Pen(selected ? White : Accent, 2.5), new Point(cx, y), Math.Clamp(NotePixels(note)*.4,2,12), Math.Clamp(NotePixels(note)*.4,2,12));
                }
            }
        if(Part==GridPart.Notes)dc.DrawLine(new Pen(White,1){DashStyle=DashStyles.Dash},new Point(CursorTick/240d*Step,0),new Point(CursorTick/240d*Step,Height));
        if(box is {} area)dc.DrawRectangle(null,new Pen(Accent,1.5),area);
        // The start line remains visible while stopped, matching the design.
        double playX = PlayTick / 240d * Step;
        if(Part==GridPart.Ruler)
        {
            var rail = new LinearGradientBrush(
                Color.FromRgb(29,35,43), Color.FromRgb(19,24,31), 90);
            dc.DrawRectangle(rail,null,new Rect(0,0,Width,42));
            dc.DrawLine(new Pen(ColorBrush("#38434F"),1),new Point(0,.5),new Point(Width,.5));
            dc.DrawLine(new Pen(ColorBrush("#35414A"),1),new Point(0,41.5),new Point(Width,41.5));
            var barMark = new Pen(ColorBrush("#65717C"), 1);
            var beatMark = new Pen(ColorBrush("#3C4853"), 1);
            DrawTicks(barTicks * (barWidth >= 8 ? 1 : barStride),
                (tick, x) => dc.DrawLine(barMark, new Point(x, 29), new Point(x, 41)));
            if (beatWidth >= 14)
                DrawTicks(960, (tick, x) =>
                {
                    if (tick % barTicks != 0) dc.DrawLine(beatMark, new Point(x, 35), new Point(x, 41));
                });
            double filled=Math.Clamp(playX,0,Width);
            if(filled>0)
            {
                dc.DrawRectangle(ColorBrush("#1B322E"),null,new Rect(0,1,filled,40));
                dc.DrawLine(new Pen(ColorBrush("#387B68"),2),new Point(0,40),new Point(filled,40));
            }
            double handleX=Math.Clamp(playX,offset+7,Math.Max(offset+7,Math.Min(Width,offset+visible)-7));
            if(playX>=offset && playX<=offset+visible)
            {
                dc.DrawLine(new Pen(ColorBrush("#244D42"),6),new Point(playX,15),new Point(playX,41));
                var marker=new StreamGeometry();
                using(var context=marker.Open())
                {
                    context.BeginFigure(new Point(handleX-6,5),true,true);
                    context.LineTo(new Point(handleX+6,5),true,false);
                    context.LineTo(new Point(handleX+6,14),true,false);
                    context.LineTo(new Point(handleX,20),true,false);
                    context.LineTo(new Point(handleX-6,14),true,false);
                }
                dc.DrawGeometry(Accent,new Pen(ColorBrush("#A3E7CE"),.7),marker);
                dc.DrawLine(new Pen(ColorBrush("#153F32"),1),new Point(handleX-3,9),new Point(handleX+3,9));
                int currentBar=(int)PlayTick/(Pattern.BeatsPerBar*960)+1;
                int beat=(int)PlayTick/960%Pattern.BeatsPerBar+1;
                string position=$"{currentBar:00} . {beat}";
                var label=new FormattedText(position,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,
                    new Typeface("Segoe UI Semibold"),11,ColorBrush("#DFEAE5"),VisualTreeHelper.GetDpi(this).PixelsPerDip);
                double labelX=handleX+14;
                if(labelX+label.Width+12>offset+visible)labelX=handleX-label.Width-20;
                if(labelX>=offset)
                {
                    dc.DrawRoundedRectangle(ColorBrush("#242F38"),new Pen(ColorBrush("#45564F"),.7),
                        new Rect(labelX-6,6,label.Width+12,21),3,3);
                    dc.DrawText(label,new Point(labelX,8));
                }
            }
        }
        if (playX >= offset && playX <= offset + visible) dc.DrawLine(new Pen(Accent, 2), new Point(playX, 0), new Point(playX, Height));
    }
    System.Windows.Controls.ScrollViewer? FindScrollViewer()
    {
        DependencyObject? parent = this;
        while (parent != null) { if (parent is System.Windows.Controls.ScrollViewer scroll) return scroll; parent = VisualTreeHelper.GetParent(parent); }
        return null;
    }
    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        if(Part==GridPart.Notes){var position=e.GetPosition(this);int step=GridTiming.Step(Pattern.GridDivision);CursorTick=Math.Clamp((int)(position.X/Step*240)/step*step,0,Pattern.Length-GridTiming.Unit);CursorPosition?.Invoke(CursorTick);var note=HitNote(position);ContextNote?.Invoke(note);Focus();InvalidateVisual();}
        base.OnMouseRightButtonDown(e);
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Part == GridPart.Ruler)
        {
            Focus();
            var rulerPosition = e.GetPosition(this);
            if(rulerPosition.Y < 42)
            {
                seeking = true;
                CaptureMouse();
                SeekAt(rulerPosition.X);
            }
            else
                SelectRulerPosition(rulerPosition.X, e.ClickCount, Keyboard.Modifiers);
            e.Handled = true;
            return;
        }
        Focus(); var position = e.GetPosition(this);
        if (position.X < 0 || position.X >= Width || position.Y < 0 || position.Y >= Height) return;
        if(Keyboard.Modifiers == ModifierKeys.None) PlainClick?.Invoke();
        if (Part == GridPart.Notes && Tool == EditTool.Delete)
        {
            int row = (int)(position.Y / RowHeight);
            int tick = (int)(position.X / Step) * 240;
            var target = HitNote(position);
            if (target != null) DeleteNote?.Invoke(target.Id);
            e.Handled = true;
            return;
        }
        if(Part==GridPart.Notes && ((Keyboard.Modifiers&ModifierKeys.Shift)!=0 || (Tool == EditTool.RangeSelection && (Keyboard.Modifiers&ModifierKeys.Control)==0))){boxOrigin=position;box=new Rect(position,position);CaptureMouse();e.Handled=true;return;}
        Note? note;
        if (Part == GridPart.Velocity)
        {
            note = Pattern.Notes.Where(n => n.Instrument == Pattern.SelectedInstrument &&
                Math.Abs(n.Tick/240d*Step+NotePixels(n)/2-position.X)<Math.Clamp(NotePixels(n)*.45,3,14) &&
                Math.Abs(Height-10-n.Velocity/127d*(Height-25)-position.Y)<16)
                .OrderBy(n=>Math.Abs(n.Tick/240d*Step+NotePixels(n)/2-position.X)).FirstOrDefault();
            if (note == null) return;
            originalValue = note.Velocity;
        }
        else
        {
            int row = (int)(position.Y / RowHeight), cell = (int)(position.X / Step) * 240;
            if (row >= Rows.Length) return;
            var instrument = Rows[row];
            CursorTick=GridTiming.Snap((int)(position.X/Step*240),Pattern.GridDivision);CursorPosition?.Invoke(CursorTick);
            note = HitNote(position);
            if (note == null)
            {
                if (Tool != EditTool.Input) return;
                int tick = (int)(position.X / Step * 240) / (GridTiming.Step(Pattern.GridDivision)) * (GridTiming.Step(Pattern.GridDivision));
                var existing = Pattern.Notes.FirstOrDefault(n => n.Instrument == instrument && n.Tick == tick);
                if (existing != null) Select?.Invoke(existing.Id); else Add?.Invoke(instrument, tick);
                return;
            }
            originalValue = note.Tick;
        }
        ghostRow=0; drag = note.Id; originX = position.X; originY = position.Y;
        if(Part==GridPart.Notes)MultiSelect?.Invoke(note.Id,(Keyboard.Modifiers&ModifierKeys.Control)!=0);else Select?.Invoke(note.Id);
        if(Part==GridPart.Notes && (Keyboard.Modifiers&ModifierKeys.Control)!=0){drag=null;e.Handled=true;return;} CaptureMouse(); e.Handled = true;
    }
    void SelectRulerPosition(double x, int clickCount, ModifierKeys modifiers)
    {
        if(x < 0 || x >= Width) return;
        int tick = Math.Min(Pattern.Length - 1, (int)(x / Step * 240));
        bool extend = (modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0;
        if(extend || clickCount == 2)
            BarSelect?.Invoke(tick / (Pattern.BeatsPerBar * 960) + 1, modifiers);
        else
        {
            if(modifiers == ModifierKeys.None) PlainClick?.Invoke();
            CursorPosition?.Invoke(GridTiming.Snap(tick, Pattern.GridDivision));
        }
    }

    void SeekAt(double x)
    {
        int step=GridTiming.Step(Pattern.GridDivision);
        int tick=Math.Clamp((int)Math.Round(x/Step*240/step)*step,0,Pattern.Length-GridTiming.Unit);
        Seek?.Invoke(tick);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if(Part==GridPart.Ruler)Cursor=e.GetPosition(this).Y<42?Cursors.Hand:Cursors.Arrow;
        if(seeking){Cursor=Cursors.SizeWE;SeekAt(e.GetPosition(this).X);e.Handled=true;return;}
        if(boxOrigin is {} from){box=new Rect(from,e.GetPosition(this));InvalidateVisual();return;}
        if (drag == null) return;
        var position = e.GetPosition(this);
        if(Part==GridPart.Notes)ghostRow=(int)Math.Floor(position.Y/RowHeight)-(int)Math.Floor(originY/RowHeight);
        ghost = Part == GridPart.Velocity ? Math.Clamp(originalValue + (int)Math.Round((originY - position.Y) * 127 / (Height - 25)), 1, 127) : originalValue + (int)Math.Round((position.X-originX)/Step*240/(GridTiming.Step(Pattern.GridDivision)),MidpointRounding.AwayFromZero)*(GridTiming.Step(Pattern.GridDivision));
        InvalidateVisual();
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if(seeking){SeekAt(e.GetPosition(this).X);Cancel();e.Handled=true;return;}
        if (box is { } area)
        {
            var end = e.GetPosition(this);
            if (boxOrigin is { } start && (end - start).Length < 4)
            {
                int row = (int)(start.Y / RowHeight);
                int tick = (int)(start.X / Step) * 240;
                var note = HitNote(start);
                BoxSelect?.Invoke(note == null ? [] : [note.Id]);
            }
            else
            {
                area = boxOrigin is { } origin ? new Rect(origin, end) : area;
                BoxSelect?.Invoke(Pattern.Notes.Where(n =>
                    area.Contains(new Point(n.Tick / 240d * Step + NotePixels(n)/2, ((int)n.Instrument + .5) * RowHeight)))
                    .Select(n => n.Id).ToHashSet());
            }
            Cancel();
            e.Handled = true;
            return;
        }
        committing = true;
        try { if (drag is { } id && ghost is { } value) { if (Part == GridPart.Velocity) Velocity?.Invoke(id, value); else if(MoveAcross!=null)MoveAcross.Invoke(value-originalValue,ghostRow);else if(SelectedIds.Count>1)MoveGroup?.Invoke(value-originalValue);else if (value >= 0 && value < Pattern.Length) Move?.Invoke(id, value); } }
        finally { committing = false; Cancel(); }
    }
    protected override void OnLostMouseCapture(MouseEventArgs e) { if (!committing) Cancel(); }
    public void Cancel() { seeking=false;boxOrigin=null;box=null; drag = null; ghost = null; ghostRow=0; if (IsMouseCaptured) ReleaseMouseCapture(); InvalidateVisual(); }
}