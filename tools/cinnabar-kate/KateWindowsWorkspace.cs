// Real daemon configuration UI, invoked from Kate's Cinnabar workspace action.
// No separate build process, manifest parser or guessed target selection.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class KateWindowsWorkspace : Form
{
    private readonly string document;
    private readonly Label status=new Label { AutoSize=true,MaximumSize=new Size(460,0) };
    private readonly ComboBox target=new ComboBox {DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    private readonly ComboBox profile=new ComboBox {DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    private readonly ComboBox platform=new ComboBox {DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    private readonly Button apply=new Button {Text="Apply",AutoSize=true};
    private readonly Button refresh=new Button {Text="Refresh",AutoSize=true};
    private bool ready,busy;
    private KateWindowsWorkspace(string doc)
    {
        document=doc;Text="Cinnabar Workspace";StartPosition=FormStartPosition.CenterScreen;
        AutoSize=true;AutoSizeMode=AutoSizeMode.GrowAndShrink;MinimumSize=new Size(480,240);
        FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;MinimizeBox=false;
        var grid=new TableLayoutPanel{AutoSize=true,ColumnCount=2,RowCount=6,Padding=new Padding(12),Dock=DockStyle.Fill};
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var heading=new Label{Text="Selected Cinnabar configuration",AutoSize=true,Font=new Font(Font,FontStyle.Bold)};
        grid.Controls.Add(heading,0,0);grid.SetColumnSpan(heading,2);
        grid.Controls.Add(status,0,1);grid.SetColumnSpan(status,2);
        Row(grid,"Target",target,2);Row(grid,"Profile",profile,3);Row(grid,"Platform",platform,4);
        var buttons=new FlowLayoutPanel{AutoSize=true,FlowDirection=FlowDirection.RightToLeft,Dock=DockStyle.Fill};
        var close=new Button {Text="Close",AutoSize=true};close.Click+=(s,e)=>Close();
        buttons.Controls.Add(close);buttons.Controls.Add(apply);buttons.Controls.Add(refresh);
        grid.Controls.Add(buttons,0,5);grid.SetColumnSpan(buttons,2);Controls.Add(grid);
        apply.Click+=async(s,e)=>await Update(true);refresh.Click+=async(s,e)=>await Update(false);
        Shown+=async(s,e)=>await Update(false);
        SetControls();
    }
    private static void Row(TableLayoutPanel grid,string text,Control value,int row)
    {
        grid.Controls.Add(new Label{Text=text,AutoSize=true,Anchor=AnchorStyles.Left},0,row);
        grid.Controls.Add(value,1,row);
    }
    private void SetControls()
    {
        target.Enabled=profile.Enabled=platform.Enabled=ready&&!busy;
        apply.Enabled=ready&&!busy;refresh.Enabled=!busy;
    }
    private static void SetCombo(ComboBox combo,Dictionary<string,object> configuration,string field)
    {
        combo.Items.Clear();object choices;
        if(!configuration.TryGetValue(field+"s",out choices) || !(choices is object[]))
            throw new InvalidOperationException("Crucible omitted available "+field+"s");
        foreach(var choice in (object[])choices)if(choice is string)combo.Items.Add(choice);
        combo.SelectedItem=CinnabarKateWindows.Text(configuration,field);
        if(combo.SelectedIndex<0)throw new InvalidOperationException("Crucible omitted the selected "+field);
    }
    private async Task Update(bool change)
    {
        if(busy)return;
        Dictionary<string,object> request=null;
        if(change)
            request=WindowsLspMux.Object("target",target.SelectedItem,"profile",profile.SelectedItem,"platform",platform.SelectedItem);
        busy=true;status.Text=change?"Applying…":"Connecting to the current Kate workspace…";SetControls();
        try
        {
            var configuration=await Task.Run(()=>KateWindowsRunControl.WorkspaceConfiguration(document,request));
            if(IsDisposed)return;
            SetCombo(target,configuration,"target");SetCombo(profile,configuration,"profile");SetCombo(platform,configuration,"platform");
            var error=CinnabarKateWindows.Text(configuration,"error");ready=String.IsNullOrEmpty(error);
            object runnable;
            status.Text=!ready?error:"Connected to Crucible — "+
                (configuration.TryGetValue("launchRunnable",out runnable) && Object.Equals(runnable,true)?"selected target is runnable.":"selected target is not an executable.");
        }
        catch(Exception e)
        {
            if(IsDisposed)return;
            ready=false;status.Text=e.Message+"\nIf needed, restart the server from Kate's LSP Client menu, then Refresh.";
        }
        finally{busy=false;if(!IsDisposed)SetControls();}
    }
    internal static int Show(string doc)
    {
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        using(var form=new KateWindowsWorkspace(doc))Application.Run(form);return 0;
    }
}
