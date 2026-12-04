using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DrumEditor.Domain;

namespace DrumEditor.Views;

public partial class DrumEditorView
{
    int playheadTick;
    bool followPlayback = true, followPaused;
    Button? followButton;
    double? fittedStep;

    void InitializePlaybackFollow(Panel toolbar)
    {
        followButton = new Button { Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
        followButton.Click += (_, _) => TogglePlaybackFollow();
        toolbar.Children.Add(followButton);
        UpdateFollowButton();
        Scroller.AddHandler(ScrollBar.ScrollEvent, new ScrollEventHandler((sender, e) =>
        {
            if (e.OriginalSource is ScrollBar { Orientation: Orientation.Horizontal }) PausePlaybackFollow();
        }), true);
        RollArea.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler((sender, e) =>
        {
            if (DrumGrid.IsMouseCaptured || VelocityGrid.IsMouseCaptured) PausePlaybackFollow();
        }), true);
    }

    void UpdateFollowButton()
    {
        if (followButton == null) return;
        followButton.Content = followPlayback ? followPaused ? "追従 一時停止" : "追従 ON" : "追従 OFF";
        followButton.ToolTip = "再生位置の自動追従 (A)・再生位置を表示 (J)";
    }

    void TogglePlaybackFollow()
    {
        followPlayback = !followPlayback;
        ResumePlaybackFollow();
        TrackPlaybackPosition();
    }

    void PausePlaybackFollow()
    {
        if (!IsPlaying || !followPlayback || followPaused) return;
        followPaused = true;
        UpdateFollowButton();
    }

    void ResumePlaybackFollow()
    {
        followPaused = false;
        UpdateFollowButton();
    }

    void TrackPlaybackPosition()
    {
        if (!IsVisible || !IsPlaying || requestedPlay || !followPlayback || followPaused ||
            audio?.CountInBeat != 0 || Scroller.ScrollableWidth <= 0 || Scroller.ViewportWidth <= 0) return;
        double offset = Scroller.HorizontalOffset;
        double target = PlaybackFollowOffset(TickPosition(playheadTick), offset,
            Scroller.ViewportWidth, Scroller.ScrollableWidth);
        if (Math.Abs(target - offset) >= .5) Scroller.ScrollToHorizontalOffset(target);
    }

    static double PlaybackFollowOffset(double playhead, double offset, double width, double maximum)
    {
        double relative = playhead - offset;
        return relative < 0 || relative >= width * .85
            ? Math.Clamp(playhead - width * .15, 0, maximum)
            : offset;
    }

    double TickPosition(int tick) => tick / 240d * DrumGrid.Step;

    void RevealTick(int tick, double viewportFraction) =>
        Scroller.ScrollToHorizontalOffset(Math.Clamp(TickPosition(tick) - Scroller.ViewportWidth * viewportFraction,
            0, Scroller.ScrollableWidth));

    void RevealPlayhead()
    {
        ResumePlaybackFollow();
        RevealTick(playheadTick, .15);
    }

    void MoveEditCursorByBar(int direction)
    {
        int barTicks = P.BeatsPerBar * 960;
        int bar = Math.Min(P.Bars - 1, editCursorTick / barTicks);
        editCursorTick = DrumGrid.CursorTick = Math.Clamp(bar + direction, 0, P.Bars - 1) * barTicks;
        if (TickPosition(editCursorTick) < Scroller.HorizontalOffset ||
            TickPosition(editCursorTick) >= Scroller.HorizontalOffset + Scroller.ViewportWidth)
        {
            PausePlaybackFollow();
            RevealTick(editCursorTick, .15);
        }
        DrumGrid.InvalidateVisual();
    }

    void ZoomToSelection()
    {
        var notes = P.Notes.Where(note => selectedNotes.Contains(note.Id)).ToArray();
        if (selectedBars.Count == 0 && notes.Length == 0)
        {
            Hint.Text = "拡大する小節または音符を選択してください。";
            return;
        }
        int barTicks = P.BeatsPerBar * 960;
        int first = selectedBars.Count > 0 ? firstBar - 1 : notes.Min(note => note.Tick) / barTicks;
        int last = selectedBars.Count > 0 ? lastBar : notes.Max(note => note.Tick) / barTicks + 1;
        if (Scroller.ViewportWidth <= 0) return;
        PausePlaybackFollow();
        fittedStep = Scroller.ViewportWidth * .9 * 240 / ((last - first) * barTicks);
        UpdateLayoutWidths();
        Scroller.UpdateLayout();
        RevealTick(first * barTicks, .05);
        UpdatePolishStatus();
    }

    void DuplicateSelectedNotes()
    {
        if (IsPlaying) throw new InvalidDataException("音符を複製する前に停止してください。");
        var clipboard = EditingOperations.CopyNotes(P, selectedNotes);
        int first = P.Notes.Where(note => selectedNotes.Contains(note.Id)).Min(note => note.Tick);
        int barTicks = P.BeatsPerBar * 960;
        int barCount = (first + clipboard[^1].Tick) / barTicks - first / barTicks + 1;
        Guid[] ids = [];
        Change(pattern => ids = EditingOperations.PasteNotes(pattern, clipboard, first + barCount * barTicks));
        if (ids.Length == 0) return;
        selectedNotes.Clear();
        selectedNotes.UnionWith(ids);
        DrumGrid.Selected = VelocityGrid.Selected = ids.Length == 1 ? ids[0] : null;
        Refresh();
    }

    void ClearEditSelection()
    {
        if (DrumGrid.IsMouseCaptured || VelocityGrid.IsMouseCaptured || BeatRuler.IsMouseCaptured) return;
        SetSelected(null);
        // The active loop can keep playing independently of the highlighted bars.
        selectedBars.Clear();
        barAnchor = 0;
        UpdateTransport();
    }
    int ClampPlayhead(int tick)
    {
        int first=rangeLoop?(loopFirst-1)*P.BeatsPerBar*960:0;
        int last=rangeLoop?loopLast*P.BeatsPerBar*960:P.Length;
        return Math.Clamp(tick,first,last-1);
    }
    void SeekPlayhead(int tick)
    {
        if(busy||preparingAudio)return;
        if(IsPlaying) Stop();
        playheadTick=ClampPlayhead(tick);
        foreach(var grid in Grids()){grid.PlayTick=playheadTick;grid.InvalidateVisual();}
        StartBarBox.Text=(playheadTick/(P.BeatsPerBar*960)+1).ToString();
        Hint.Text=$"再生位置：第{playheadTick/(P.BeatsPerBar*960)+1}小節 {playheadTick/960%P.BeatsPerBar+1}拍";
    }
    void MovePlayheadByBar(int direction)
    {
        if(busy || preparingAudio) return;
        if(IsPlaying) Stop();
        int barTicks = P.BeatsPerBar * 960;
        int bar = playheadTick / barTicks;
        int first = rangeLoop ? loopFirst - 1 : 0;
        int last = rangeLoop ? loopLast - 1 : P.Bars - 1;
        SeekPlayheadAndReveal(Math.Clamp(bar + direction, first, last) * barTicks);
    }

    void SeekPlayheadAndReveal(int tick)
    {
        if(busy || preparingAudio) return;
        SeekPlayhead(tick);
        double x = playheadTick / 240d * DrumGrid.Step;
        if(x < Scroller.HorizontalOffset || x >= Scroller.HorizontalOffset + Scroller.ViewportWidth)
            Scroller.ScrollToHorizontalOffset(x);
    }

    void JumpToBar(object sender,RoutedEventArgs e)
    {
        if(int.TryParse(StartBarBox.Text,out int bar)&&bar>=1&&bar<=P.Bars)
            SeekPlayhead((bar-1)*P.BeatsPerBar*960);
        else
        {
            Hint.Text=$"再生位置は1～{P.Bars}小節で指定してください。";
            StartBarBox.Text=(ClampPlayhead(playheadTick)/(P.BeatsPerBar*960)+1).ToString();
        }
    }
    void StartBarKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter){JumpToBar(sender,e);e.Handled=true;Keyboard.ClearFocus();}
    }
    void ReturnToStart(object sender, RoutedEventArgs e) => ReturnToSongStart();

    void ReturnToSongStart()
    {
        if(busy || preparingAudio) return;
        if(IsPlaying) Stop();
        if(rangeLoop && loopFirst > 1)
        {
            rangeLoop = false;
            ApplyLoopToAudio();
            audio?.Publish(P);
            UpdateTransport();
        }
        SeekPlayheadAndReveal(0);
    }
}
