using System.Windows;
using System.Windows.Input;

namespace DrumEditor.Views;

public partial class DrumEditorView
{
    int playheadTick;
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
