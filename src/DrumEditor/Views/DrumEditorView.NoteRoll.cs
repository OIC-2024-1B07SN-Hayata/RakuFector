using System.Windows.Controls;
using DrumEditor.Domain;

namespace DrumEditor.Views;

public partial class DrumEditorView
{
    Guid? contextNoteId;

    void AddNoteRollMenu(ContextMenu menu)
    {
        DrumGrid.ContextNote += note =>
        {
            contextNoteId=note?.Id;
            if(note!=null)
            {
                if(!selectedNotes.Contains(note.Id))SetSelected(note.Id);
                P.SelectedInstrument=note.Instrument;
                Refresh();
            }
        };
        var rolls=new MenuItem { Header="このマスの中で連打（16分音符1個分）" };
        foreach(int division in new[]{1,2,4,8,16})
        {
            int value=division;
            var item=new MenuItem { Header=$"1/{division}", ToolTip=$"この16分マスの中に{division}音を配置" };
            item.Click+=(_,_)=>Safe(()=>ApplyNoteRoll(value));
            rolls.Items.Add(item);
        }
        menu.Items.Insert(0,rolls);
        menu.Opened+=(_,_)=>rolls.IsEnabled=!busy&&!IsPlaying&&contextNoteId.HasValue&&
            ReferenceEquals(menu.PlacementTarget,DrumGrid);
    }

    void ApplyNoteRoll(int division)
    {
        if(IsPlaying||busy)return;
        var note=P.Notes.FirstOrDefault(n=>n.Id==contextNoteId);
        if(note==null)return;
        Guid[] ids = [];
        Change(p => ids = RollOperations.ApplyCell(p,note,division));
        if(ids.Length == 0) return;
        selectedNotes.Clear();selectedNotes.UnionWith(ids);
        DrumGrid.Selected=VelocityGrid.Selected=ids.Length==1?ids[0]:null;
        Refresh();
        Hint.Text=$"{ids.Length}音の連打を配置しました。Ctrl＋Zで戻せます。";
    }
}
