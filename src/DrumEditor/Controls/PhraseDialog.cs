using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DrumEditor.Domain;

namespace DrumEditor.Controls;

public sealed class PhraseDialog : Window
{
    readonly List<Phrase> phrases;
    readonly StackPanel rows = new();
    readonly TextBlock summary = new();
    readonly List<TextBlock> rangeLabels = [];
    readonly Func<int, int, string, Phrase> capture;
    readonly Pattern source;
    public List<Phrase> Phrases => phrases.Select(p => p.Copy()).ToList();

    public PhraseDialog(Pattern pattern, Func<int, int, string, Phrase> capturePhrase, string captureDescription, int first = 1, int last = 0)
    {
        source = pattern;
        capture = capturePhrase;
        phrases = pattern.Phrases.Select(p => p.Copy()).ToList();
        Title = "フレーズの範囲と反復回数";
        Width = 960; Height = 600; MinWidth = 900; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        DialogTheme.Apply(this);
        var root = new DockPanel { Margin = new Thickness(16) };
        Content = root;
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "① 反復する小節範囲を指定　② 回数を設定　③ 適用", Margin = new Thickness(0,0,0,6) });
        header.Children.Add(new TextBlock { Text = captureDescription, Foreground = Brushes.LightGray, Margin = new Thickness(0,0,0,8) });
        var range = new StackPanel { Orientation = Orientation.Horizontal };
        range.Children.Add(new TextBlock { Text="追加元の開始小節", VerticalAlignment=VerticalAlignment.Center });
        var start = new TextBox { Text=first.ToString(), Width=55, Margin=new Thickness(8,0,12,0) };
        range.Children.Add(start);
        range.Children.Add(new TextBlock { Text="終了小節", VerticalAlignment=VerticalAlignment.Center });
        var end = new TextBox { Text=(last>0?last:pattern.Bars).ToString(), Width=55, Margin=new Thickness(8,0,0,0) };
        range.Children.Add(end);
        header.Children.Add(range);
        var add = new Button { Content = "この範囲に反復を設定", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12,6,12,6) };
        add.Click += (_,_) => Run(() => { if(!int.TryParse(start.Text,out int firstBar) || !int.TryParse(end.Text,out int lastBar))
                throw new InvalidDataException("開始・終了小節を整数で指定してください。");
                        var phrase=capture(firstBar,lastBar,$"第{firstBar}～{lastBar}小節");
            var existing=phrases.FirstOrDefault(p=>p.StartBar==firstBar && p.Bars==phrase.Bars);
            if(existing==null)
            {
                if(phrases.Any(p=>firstBar<p.StartBar+p.Bars && lastBar>=p.StartBar))
                    throw new InvalidDataException("反復範囲が重なっています。既存の設定を解除してから設定してください。");
                phrases.Add(phrase);
            }
            phrases.Sort((a,b)=>a.StartBar.CompareTo(b.StartBar));RefreshRows(); });
        var addActions=new StackPanel { Orientation=Orientation.Horizontal };
        addActions.Children.Add(add);
        var clear=new Button { Content="反復設定をすべて解除", Padding=new Thickness(12,6,12,6) };
        clear.Click+=(_,_)=>{phrases.Clear();RefreshRows();};
        addActions.Children.Add(clear);
        header.Children.Add(addActions);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var footer = new StackPanel { Margin = new Thickness(0,12,0,0) };
        footer.Children.Add(summary);
        footer.Children.Add(new TextBlock { Text = "回数は再生時の反復回数です。未設定の小節もそのまま保持して、順に1回ずつ再生します。", Margin = new Thickness(0,6,0,6) });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var apply = new Button { Content = "フレーズを設定", IsDefault = true, Padding = new Thickness(14,7,14,7) };
        apply.Click += (_,_) => Run(() => { PhraseArrangement.Compile(source, phrases); DialogResult = true; });
        actions.Children.Add(apply);
        actions.Children.Add(new Button { Content = "キャンセル", IsCancel = true, Padding = new Thickness(14,7,14,7) });
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        RefreshRows();
    }

    void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
        { MessageBox.Show(this,ex.Message,"フレーズを確認してください"); }
    }

    void RefreshRows()
    {
        rows.Children.Clear();
        rangeLabels.Clear();

        for (int index = 0; index < phrases.Count; index++)
        {
            int position = index;
            var phrase = phrases[index];
            var row = new Grid { Margin = new Thickness(0,8,0,0), Background = new SolidColorBrush(Color.FromRgb(26,33,40)) };
            foreach (double width in new[] { 36d, 170, 1, 135, 176 })
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 1 ? new GridLength(1,GridUnitType.Star) : new GridLength(width) });
            void Put(UIElement element, int column) { Grid.SetColumn(element,column); row.Children.Add(element); }
            Put(new TextBlock { Text = (index+1).ToString(), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10,0,0,0) },0);
            var name = new TextBox { Text = phrase.Name, Margin = new Thickness(4,8,4,8), MaxLength = 80 };
            name.TextChanged += (_,_) => phrase.Name = name.Text;
            var namePanel=new StackPanel();
            name.Margin=new Thickness(4,5,4,3);
            namePanel.Children.Add(name);
            var rangeLabel=new TextBlock {
                Text=$"第{phrase.StartBar}～{phrase.StartBar+phrase.Bars-1}小節 · {phrase.Notes.Count}音/回",
                FontSize=11,Foreground=Brushes.LightGray,Margin=new Thickness(6,0,0,6) };
            rangeLabels.Add(rangeLabel);
            namePanel.Children.Add(rangeLabel);
            Put(namePanel,1);

            var icons = new WrapPanel { Margin = new Thickness(5), VerticalAlignment = VerticalAlignment.Center };
            foreach (var instrument in phrase.Notes.Select(n => n.Instrument).Distinct().Order())
            {
                var icon = new InstrumentIcon { Instrument = instrument, ToolTip = InstrumentCatalog.Get(instrument).Name, Margin = new Thickness(2) };
                icons.Children.Add(icon);
            }
            if (icons.Children.Count == 0) icons.Children.Add(new TextBlock { Text = "休符", Margin = new Thickness(4) });
            Put(icons,2);
            var repetitions = new StackPanel { Margin = new Thickness(4,6,4,6) };
            repetitions.Children.Add(new TextBlock { Text = $"{phrase.Bars}小節 × 回数", FontSize = 11 });
            var repeat = new TextBox { Text = phrase.Repeats.ToString(), Margin = new Thickness(0,3,0,0), MaxLength = 3 };
            repeat.TextChanged += (_,_) =>
            {
                phrase.Repeats = int.TryParse(repeat.Text, out int value) ? value : 0;
                UpdateTotal();
            };
            var countRow=new StackPanel { Orientation=Orientation.Horizontal };
            Button Counter(string text,int delta)
            {
                var button=new Button {Content=text,Width=26,MinWidth=0,Padding=new Thickness(0),Margin=new Thickness(2,3,2,0)};
                button.Click+=(_,_)=>{repeat.Text=Math.Clamp(phrase.Repeats+delta,1,250).ToString();};
                return button;
            }
            repeat.Width=48;
            countRow.Children.Add(Counter("−",-1));
            countRow.Children.Add(repeat);
            countRow.Children.Add(Counter("＋",1));
            repetitions.Children.Add(countRow); Put(repetitions,3);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            void Button(string text, Action action, bool enabled = true)
            {
                var button = new Button { Content = text, IsEnabled = enabled, MinWidth = 0, Width = text.Length == 1 ? 28 : 48, Margin = new Thickness(2), Padding = new Thickness(0), ToolTip = text };
                button.Click += (_,_) => Run(action); buttons.Children.Add(button);
            }
            Button("解除", () => { phrases.RemoveAt(position); RefreshRows(); });
            Put(buttons,4); rows.Children.Add(row);
        }
        if(phrases.Count==0) rows.Children.Add(new TextBlock {
            Text="フレーズはありません。上の小節範囲を指定して追加してください。",
            Foreground=Brushes.Gray,Margin=new Thickness(6,24,6,24)});
        UpdateTotal();
    }
    void UpdateTotal()
    {
        int start=1;
        for(int i=0;i<rangeLabels.Count;i++)
        {
            var phrase=phrases[i];
            int length=phrase.Bars;
            rangeLabels[i].Text=$"第{phrase.StartBar}～{phrase.StartBar+phrase.Bars-1}小節 · {phrase.Notes.Count}音/回";
            start+=length;
        }
        long total = source.Bars + phrases.Sum(p => (long)p.Bars*(p.Repeats-1));
        int gridBars=source.Bars;
        summary.Text = $"{phrases.Count}フレーズ · グリッド {gridBars}/250小節 · 再生時 {total}小節分";
        summary.Foreground = gridBars > 250 ? Brushes.OrangeRed : Brushes.LightGray;
    }
}
