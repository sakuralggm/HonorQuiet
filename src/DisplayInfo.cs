using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace HonorQuiet {
    internal static class DisplayInfo {
        [DllImport("user32.dll")] static extern IntPtr GetThreadDpiAwarenessContext();
        [DllImport("user32.dll")] static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);
        public static object Read(Form form) {
            bool buttonsFit = true; int actionCount = 0;
            foreach (var row in form.Controls.Find("ActionButtons", true)) foreach (Control button in row.Controls) {
                actionCount++;
                buttonsFit &= row.ClientRectangle.Contains(button.Bounds);
            }
            bool presetFits=true,presetOneRow=true,presetHeightMatches=true,presetAligned=true;
            int presetCount=0,presetLeft=int.MaxValue,presetRight=int.MinValue,actionLeft=int.MaxValue,actionRight=int.MinValue,actionHeight=0,presetTop=-1;
            foreach(var row in form.Controls.Find("ActionButtons",true)) foreach(Control button in row.Controls) {
                int left=row.Left+button.Left,right=row.Left+button.Right;
                actionLeft=Math.Min(actionLeft,left);actionRight=Math.Max(actionRight,right);actionHeight=button.Height;
            }
            foreach(var row in form.Controls.Find("PresetButtons",true)) foreach(Control button in row.Controls) {
                presetCount++;presetFits &= row.ClientRectangle.Contains(button.Bounds);
                if(presetTop<0)presetTop=button.Top;else presetOneRow &= button.Top==presetTop;
                presetHeightMatches &= button.Height==actionHeight;
                presetLeft=Math.Min(presetLeft,row.Left+button.Left);presetRight=Math.Max(presetRight,row.Left+button.Right);
            }
            presetAligned=presetCount==9 && Math.Abs(presetLeft-actionLeft)<=2 && Math.Abs(presetRight-actionRight)<=2;
            var main = form as MainForm;
            Control[] layouts = form.Controls.Find("ContentLayout", true);
            Control layout = layouts.Length > 0 ? layouts[0] : null;
            var viewport = layout == null ? null : layout.Parent as ScrollableControl;
            bool parameterTextSeparated=true;int checkedFields=0;bool inputWidthsFit=true;
            foreach(var grid in form.Controls.Find("ParameterGrid",true)) foreach(Control cell in grid.Controls) {
                if(cell is NumericUpDown) { inputWidthsFit &= cell.Width>=cell.MinimumSize.Width && cell.Right<=grid.ClientSize.Width;continue; }
                var titles=cell.Controls.Find("FieldTitle",false);var hints=cell.Controls.Find("FieldHint",false);
                if(titles.Length==1&&hints.Length==1) { checkedFields++;parameterTextSeparated &= titles[0].Bottom<=hints[0].Top && hints[0].Bottom<=cell.ClientSize.Height; }
            }
            var workArea = main != null ? main.FittedWorkArea : Screen.FromControl(form).WorkingArea;
            return new {
                WindowDpi = GetDpiForWindow(form.Handle),
                PerMonitorV2 = AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), new IntPtr(-4)),
                AutoScaleMode = form.AutoScaleMode.ToString(),
                Font = form.Font.Name,
                FontPoints = form.Font.SizeInPoints,
                Width = form.Width, Height = form.Height,
                ActionButtons = actionCount, ActionButtonsFit = buttonsFit,
                PresetButtons=presetCount,PresetButtonsFit=presetFits,PresetButtonsOneRow=presetOneRow,PresetButtonHeightMatches=presetHeightMatches,PresetButtonsAligned=presetAligned,
                OfflineDemoRemoved=form.Controls.Find("OfflineDemo",true).Length==0,
                WorkArea = new { X=workArea.X, Y=workArea.Y, Width=workArea.Width, Height=workArea.Height },
                FitsWorkArea = workArea.Contains(form.Bounds)
                ,ContentWidth = layout == null ? 0 : layout.Width, ViewportWidth = viewport == null ? 0 : viewport.ClientSize.Width,
                HorizontalScroll = viewport != null && viewport.HorizontalScroll.Visible, VerticalScroll = viewport != null && viewport.VerticalScroll.Visible
                ,CheckedParameterFields=checkedFields, ParameterTextSeparated=parameterTextSeparated, ParameterInputsFit=inputWidthsFit
            };
        }
    }
}
