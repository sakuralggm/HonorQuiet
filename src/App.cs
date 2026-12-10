using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace HonorQuiet {
    public sealed class WindowPreferences { public bool CloseToTray; }
    public sealed class MainForm : Form {
        readonly CheckBox closeToTray = new CheckBox { Name="CloseToTray", Text="关闭窗口时最小化到托盘", AutoSize=true, Anchor=AnchorStyles.Right, Margin=new Padding(12,4,7,4) };
        readonly NotifyIcon trayIcon = new NotifyIcon();
        readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
        bool exitRequested, resourcesDisposed;
        SingleInstance singleInstance;
        FormWindowState windowStateBeforeTray = FormWindowState.Normal;
        readonly Label telemetry = new Label(), state = new Label(), backup = new Label(), parameters = new Label(), liveHeadline = new Label(), liveMode = new Label();
        readonly ToolTip tips = new ToolTip { AutoPopDelay = 15000, ShowAlways = true };
        readonly NumericUpDown enter = Number(0, 100, 45), leave = Number(0, 100, 55), cpu = Number(0, 100, 15);
        readonly NumericUpDown gpu = Number(0, 100, 15), charge = Number(0, 100, 5);
        readonly NumericUpDown stable = Number(3, 120, 10), duration = Number(0, decimal.MaxValue, 30, 3), cooldown = Number(0, decimal.MaxValue, 30, 3);
        readonly Button connect = Button("读取传感器信息"), simulate = Button("应用策略，仅模拟"), control = Button("开始实行策略"), stop = Button("停止策略，恢复默认风扇曲线"), restore = Button("从备份恢复…"), manualStop = Button("停转风扇");
        readonly Button[] presetButtons = new Button[9];
        readonly TextBox log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = Color.FromArgb(247, 249, 252), BorderStyle = BorderStyle.FixedSingle };
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };
        string session, lastStatus, lastRecovery;
        Process agent;
        bool closeRequested;
        bool monitoringRequested;
        DateTime nextReconnect=DateTime.MinValue;
        string pendingSequence, invalidParameters;
        int edits, sentEdits;
        Status activeStatus;
        readonly Panel contentViewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        TableLayoutPanel contentLayout;
        bool resizingContent;
        internal Rectangle FittedWorkArea;
        internal Func<bool> ConnectionPermission=delegate { return Admin; };
        internal Func<string,int,long,Process> AgentLauncher=delegate(string path,int parent,long start) {
            return Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,"--agent \""+path+"\" "+parent+" "+start) {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden});
        };
        public MainForm() {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "HonorQuiet v" + typeof(MainForm).Assembly.GetName().Version.ToString(3) + " · M1050 风扇策略实验版";
            using (var iconStream = typeof(MainForm).Assembly.GetManifestResourceStream("HonorQuiet.Icon")) {
                if (iconStream != null) using (var appIcon = new Icon(iconStream)) Icon = (Icon)appIcon.Clone();
            }
            ClientSize = new Size(980, 760); MinimumSize = new Size(720, 480);
            Font = new Font("Microsoft YaHei UI", 10); BackColor = Color.White;
            StartPosition = FormStartPosition.CenterScreen;
            var root = new TableLayoutPanel { Name = "ContentLayout", Margin = Padding.Empty, Padding = new Padding(12), ColumnCount = 1, RowCount = 7 };
            contentLayout = root;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for (int i=0;i<6;i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var header = new TableLayoutPanel { Name="WindowHeader", AutoSize=true, Dock=DockStyle.Top, ColumnCount=2, RowCount=1, Margin=new Padding(0,0,0,8) };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.Controls.Add(new Label { Text = "低负载安静策略", AutoSize = true, Margin=Padding.Empty, Font = new Font(Font.FontFamily, 19, FontStyle.Bold) },0,0);
            header.Controls.Add(closeToTray,1,0);root.Controls.Add(header);
            trayIcon.Icon=Icon ?? SystemIcons.Application;trayIcon.Text="HonorQuiet";trayIcon.ContextMenuStrip=trayMenu;
            trayMenu.Items.Add(new ToolStripMenuItem("打开窗口",null,delegate { OpenFromTray(); }) {Name="OpenWindow"});
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(new ToolStripMenuItem("退出（恢复默认风扇曲线）",null,delegate { ExitApplication(); }) {Name="ExitApplication"});
            trayIcon.DoubleClick+=delegate { OpenFromTray(); };
            var livePanel = new TableLayoutPanel { AutoSize=true, Dock = DockStyle.Top, ColumnCount = 1, RowCount = 3, Margin=new Padding(0,0,0,10), Padding = new Padding(8), BackColor = Color.FromArgb(239, 245, 251) };
            livePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for (int i=0;i<3;i++) livePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            liveHeadline.Text = "当前状态：尚未读取传感器"; liveHeadline.Font = new Font(Font.FontFamily, 13, FontStyle.Bold); liveHeadline.Dock = DockStyle.Fill;
            liveMode.Text = "点“读取传感器信息”后，这里会随每次采样自动刷新。"; liveMode.Dock = DockStyle.Fill;
            telemetry.Text = "尚无实时读数。点击“读取传感器信息”后，这里会持续更新。";
            telemetry.Dock = DockStyle.Fill; telemetry.BackColor = livePanel.BackColor; telemetry.Padding = Padding.Empty; telemetry.Font = new Font(Font.FontFamily, 10);
            foreach (var label in new[] {liveHeadline,liveMode,telemetry}) { label.AutoSize=true;label.Margin=new Padding(0,0,0,5); }
            livePanel.Controls.Add(liveHeadline); livePanel.Controls.Add(liveMode); livePanel.Controls.Add(telemetry); root.Controls.Add(livePanel);
            var grid = new TableLayoutPanel { Name="ParameterGrid", AutoSize=true, Dock = DockStyle.Top, ColumnCount = 4, RowCount = 4, Margin=new Padding(0,0,0,8) };
            for (int i = 0; i < 4; i++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30)); grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20)); grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30)); grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
            Field(grid, "进入低温停转 ≤ ℃", enter, 0, 0, "0～100℃；使用上方 EC CPU 温度"); Field(grid, "恢复默认风扇曲线 ≥ ℃", leave, 2, 0, "0～100℃；至少比进入温度高 3℃");
            Field(grid, "CPU 使用率上限 %", cpu, 0, 1, "0～100%；超过上限就使用默认曲线"); Field(grid, "GPU 使用率上限 %", gpu, 2, 1, "0～100%；超过上限就使用默认曲线");
            Field(grid, "停转前稳定等待时间（秒）", stable, 0, 2, "3～120 秒；条件要连续满足这么久"); Field(grid, "单次停转最长时间（秒）", duration, 2, 2, "≥0 秒，无额外上限；0 表示不请求停转");
            Field(grid, "自动散热休息时间（秒）", cooldown, 0, 3, "≥0 秒，无额外上限；0 表示不额外等待"); Field(grid, "电池充电功率上限 W", charge, 2, 3, "0～100W；指电池充电，不是整机功耗");
            root.Controls.Add(grid);
            var buttons = new TableLayoutPanel { Name = "ActionButtons", AutoSize=true, Dock = DockStyle.Top, ColumnCount = 3, RowCount = 2, Margin = new Padding(0,0,0,8) };
            for (int i=0;i<3;i++) buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F/3));
            for (int i=0;i<2;i++) buttons.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            foreach (var b in new[] { connect, simulate, control, manualStop, stop, restore }) { b.Dock = DockStyle.Fill; b.Margin = new Padding(0, 3, 7, 3); buttons.Controls.Add(b); }
            manualStop.ForeColor = Color.DarkRed;
            root.Controls.Add(buttons);
            var presets = new TableLayoutPanel { Name="PresetButtons", AutoSize=true, Dock=DockStyle.Top, ColumnCount=9, RowCount=1, Margin=new Padding(0,0,0,8) };
            presets.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            for(int i=0;i<9;i++) {
                presets.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100F/9));
                int curve=0xA1+i;
                var button=Button("A"+(i+1));button.Width=60;button.Name="PresetA"+(i+1);button.Tag=curve;
                button.Dock=DockStyle.Fill;button.Margin=new Padding(0,3,7,3);
                button.Click+=delegate { SelectPreset(curve); };
                tips.SetToolTip(button,"选择 A"+(i+1)+" 预设曲线；不使用上方停转策略参数。停止策略或退出软件恢复 A0。");
                presetButtons[i]=button;presets.Controls.Add(button,i,0);
            }
            root.Controls.Add(presets);
            var statusPanel = new TableLayoutPanel { AutoSize=true, Dock = DockStyle.Top, ColumnCount = 1, RowCount = 3, Margin=new Padding(0,0,0,8) };
            statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for(int i=0;i<3;i++) statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            state.Text = "当前状态：未连接，不控制风扇。"; state.Dock = DockStyle.Fill;
            parameters.Text = "修改参数后，点“应用策略，仅模拟”。模拟只显示判断，不控制风扇。"; parameters.Dock = DockStyle.Fill;
            backup.Text = "原设置备份：在首次实验写入前自动生成，不覆盖旧备份。"; backup.Dock = DockStyle.Fill; backup.AutoEllipsis = true;
            foreach(var label in new[]{state,parameters,backup}) { label.AutoSize=true;label.Margin=new Padding(0,0,0,5); }
            statusPanel.Controls.Add(state); statusPanel.Controls.Add(parameters); statusPanel.Controls.Add(backup); root.Controls.Add(statusPanel);
            log.MinimumSize=new Size(0,80); root.Controls.Add(log);
            contentViewport.Controls.Add(root); Controls.Add(contentViewport);
            connect.Click += delegate { Connect(); };
            simulate.Click += delegate { Apply(false); };
            control.Click += delegate { Apply(true); };
            manualStop.Click += delegate { ManualStop(); };
            stop.Click += delegate { Stop(false); };
            restore.Click += delegate { Restore(); };
            timer.Tick += delegate { Tick(); }; timer.Start();
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if(e.CloseReason==CloseReason.UserClosing && !exitRequested && !closeRequested && closeToTray.Checked) {
                    e.Cancel=true;HideToTray();return;
                }
                exitRequested=true;
                if (AgentActive()) { e.Cancel = true; monitoringRequested=false;closeRequested = true; Stop(true); }
                else if(session!=null && (activeStatus==null || !activeStatus.ExitCurveVerified)) {
                    e.Cancel=true;
                    if(MessageBox.Show(this,"恢复默认风扇曲线尚未确认。点“重试”再次恢复后关闭；点“取消”保持软件打开并继续监测。","恢复未确认",MessageBoxButtons.RetryCancel,MessageBoxIcon.Warning)==DialogResult.Retry) {
                        Connect(true);monitoringRequested=false;closeRequested=true;if(AgentActive())Stop(true);else {closeRequested=false;exitRequested=false;}
                    } else { closeRequested=false;exitRequested=false;monitoringRequested=true;nextReconnect=DateTime.MinValue; }
                } else monitoringRequested=false;
            };
            LoadSettings();
            LoadWindowPreferences();
            closeToTray.CheckedChanged+=delegate {
                try { Store.Atomic(Path.Combine(Store.Root,"ui-settings.json"),new WindowPreferences {CloseToTray=closeToTray.Checked}); }
                catch(Exception ex) { Error(new IOException("托盘选项未保存，下次启动仍使用原来的选择。"+ex.Message,ex)); }
            };
            tips.SetToolTip(closeToTray,"勾选后，点右上角关闭会隐藏到托盘，保持当前策略和传感器读取。双击托盘图标打开窗口；右键选“退出”才会恢复默认风扇曲线并结束程序。");
            foreach (var input in new[] { enter, leave, cpu, gpu, charge, stable, duration, cooldown }) input.ValueChanged += delegate {
                edits++; invalidParameters = null;
                parameters.Text = "参数已修改，还没应用；当前判断仍使用上次已应用的参数。"; parameters.ForeColor = Color.DarkOrange;
            };
            tips.SetToolTip(stop, "停止控制并恢复本程序的默认曲线，传感器继续实时读取。");
            tips.SetToolTip(simulate, "保存参数并用真实读数判断，不改变风扇。未连接时只保存参数。");
            tips.SetToolTip(manualStop, "跳过所有策略条件请求停转，不按温度、负载或停转时限恢复。请用旁边的恢复按钮结束。");
            contentViewport.Resize += delegate { SizeContent(); };
            Load += delegate { FitToWorkArea(Screen.FromControl(this).WorkingArea, true); };
            Resize += delegate { if(WindowState!=FormWindowState.Minimized)windowStateBeforeTray=WindowState; };
            DpiChanged += delegate { BeginInvoke(new Action(delegate { FitToWorkArea(Screen.FromControl(this).WorkingArea, false); })); };
            ResumeLayout(true);
        }
        void LoadWindowPreferences() {
            string path=Path.Combine(Store.Root,"ui-settings.json");
            if(!File.Exists(path))return;
            try { var saved=Store.Load<WindowPreferences>(path);closeToTray.Checked=saved!=null&&saved.CloseToTray; }
            catch(Exception ex) { AddLog("托盘选项读取失败，关闭窗口将直接退出："+ex.Message); }
        }
        void HideToTray() {
            if(Visible && WindowState!=FormWindowState.Minimized)windowStateBeforeTray=WindowState;
            trayIcon.Visible=true;Hide();
        }
        internal bool IsInTray { get { return trayIcon.Visible && !Visible; } }
        internal ContextMenuStrip TrayMenu { get { return trayMenu; } }
        internal void OpenFromTray() {
            if(!Visible || WindowState==FormWindowState.Minimized) { Show();WindowState=windowStateBeforeTray; }
            else Show();
            Activate();trayIcon.Visible=false;
        }
        internal void UseSingleInstance(SingleInstance instance) { singleInstance=instance;instance.Attach(Handle); }
        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);if(singleInstance!=null)singleInstance.Attach(Handle);
        }
        protected override void WndProc(ref Message message) {
            if(singleInstance!=null && message.Msg==singleInstance.ActivationMessage && message.WParam==IntPtr.Zero && message.LParam==IntPtr.Zero) {
                if(!exitRequested && !closeRequested)OpenFromTray();return;
            }
            base.WndProc(ref message);
        }
        internal void ExitApplication() {
            exitRequested=true;OpenFromTray();Close();
        }
        protected override void Dispose(bool disposing) {
            if(disposing && !resourcesDisposed) {
                resourcesDisposed=true;timer.Stop();timer.Dispose();trayIcon.Visible=false;trayIcon.Dispose();trayMenu.Dispose();tips.Dispose();
            }
            base.Dispose(disposing);
        }
        int Pixels(int logical) { return (int)Math.Round(logical * DeviceDpi / 96.0); }
        void SizeContent() {
            if (resizingContent || contentLayout == null) return;
            resizingContent = true;
            try {
                int availableWidth = Math.Max(contentViewport.ClientSize.Width, Pixels(880));
                int minHeight = contentLayout.GetPreferredSize(new Size(availableWidth,0)).Height;
                if (minHeight>contentViewport.ClientSize.Height) {
                    availableWidth=Math.Max(contentViewport.ClientSize.Width-SystemInformation.VerticalScrollBarWidth,Pixels(880));
                    minHeight=contentLayout.GetPreferredSize(new Size(availableWidth,0)).Height;
                }
                contentLayout.SetBounds(contentViewport.AutoScrollPosition.X, contentViewport.AutoScrollPosition.Y,
                    availableWidth, Math.Max(contentViewport.ClientSize.Height, minHeight));
            } finally { resizingContent = false; }
        }
        void FitToWorkArea(Rectangle area, bool initial) {
            FittedWorkArea = area;
            int margin = Math.Min(Pixels(12), Math.Min(area.Width, area.Height) / 20);
            int maxWidth = Math.Max(1, area.Width - 2 * margin), maxHeight = Math.Max(1, area.Height - 2 * margin);
            MinimumSize = new Size(Math.Min(Pixels(720), maxWidth), Math.Min(Pixels(480), maxHeight));
            int borderWidth = Width - ClientSize.Width, borderHeight = Height - ClientSize.Height;
            int width = Math.Min(initial ? Pixels(980) + borderWidth : Width, maxWidth);
            int height = Math.Min(initial ? Pixels(760) + borderHeight : Height, maxHeight);
            width = Math.Max(MinimumSize.Width, width); height = Math.Max(MinimumSize.Height, height);
            int x = initial ? area.Left + (area.Width - width) / 2 : Math.Max(area.Left + margin, Math.Min(Left, area.Right - margin - width));
            int y = initial ? area.Top + (area.Height - height) / 2 : Math.Max(area.Top + margin, Math.Min(Top, area.Bottom - margin - height));
            Bounds = new Rectangle(x, y, width, height); SizeContent();
        }
        internal void PreviewWorkingArea(int width, int height) {
            var current = Screen.FromControl(this).WorkingArea;
            FitToWorkArea(new Rectangle(current.Location, new Size(width, height)), true);
        }
        static NumericUpDown Number(decimal min, decimal max, decimal value, int decimals = 0) { return new NumericUpDown { Minimum = min, Maximum = max, Value = value, Width = max > 1000 ? 160 : 90, Margin = new Padding(5), DecimalPlaces = decimals, Anchor = AnchorStyles.Left }; }
        static Button Button(string text) { return new Button { Text = text, AutoSize = false, Width = 170, Height = 34, Padding = new Padding(5), Margin = new Padding(0, 6, 7, 4) }; }
        void Field(TableLayoutPanel grid, string title, Control input, int col, int row, string hint) {
            input.MinimumSize=new Size(input.Width,0);
            var cell = new TableLayoutPanel { AutoSize=true, Dock = DockStyle.Top, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 5, 0, 8) };
            cell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            cell.RowStyles.Add(new RowStyle(SizeType.AutoSize));cell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            cell.Controls.Add(new Label { Name="FieldTitle",Text = title, AutoSize=true, Dock = DockStyle.Fill, Margin=new Padding(0,0,0,3) });
            cell.Controls.Add(new Label { Name="FieldHint",Text = hint, AutoSize=true, Dock = DockStyle.Fill, ForeColor = Color.DimGray, Font = new Font("Microsoft YaHei UI", 8), Margin=Padding.Empty });
            grid.Controls.Add(cell, col, row); grid.Controls.Add(input, col + 1, row); tips.SetToolTip(input, hint);
        }
        public static bool Admin { get { using (var id = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); } }
        Settings CurrentSettings() {
            var s = new Settings { QuietBelow = (double)enter.Value, AutoAbove = (double)leave.Value, MaxCpuPercent = (double)cpu.Value, MaxGpuPercent = (double)gpu.Value, MaxChargeWatts = (double)charge.Value, StableSeconds = (int)stable.Value, MaxQuietSeconds = duration.Value, CooldownSeconds = cooldown.Value };
            s.Validate(); return s;
        }
        void LoadSettings() {
            string path = Path.Combine(Store.Root, "settings.json");
            if (!File.Exists(path)) return;
            try {
                var s = Store.Load<Settings>(path); s.Validate();
                enter.Value = (decimal)s.QuietBelow; leave.Value = (decimal)s.AutoAbove; cpu.Value = (decimal)s.MaxCpuPercent;
                gpu.Value = (decimal)s.MaxGpuPercent; charge.Value = (decimal)s.MaxChargeWatts;
                stable.Value = s.StableSeconds; duration.Value = s.MaxQuietSeconds; cooldown.Value = s.CooldownSeconds;
            } catch (Exception ex) { AddLog("配置无效，使用默认值：" + ex.Message); }
        }
        bool AgentActive() { try{return agent!=null&&!agent.HasExited;}catch(InvalidOperationException){return false;} }
        void AddLog(string text) { log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + text + Environment.NewLine); }
        void Error(Exception ex) { AddLog(ex.Message); MessageBox.Show(this, ex.Message, "HonorQuiet 提示", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        public void Connect(bool automatic = false) {
            try {
                if (AgentActive()) return;
                if (!ConnectionPermission()) {
                    AddLog("以管理员身份重新打开，只连接读取数据；不会自动启用控制。");
                    using(var self=Process.GetCurrentProcess()) {
                        string arguments="--read-after-exit "+self.Id+" "+self.StartTime.ToUniversalTime().Ticks;
                        Process.Start(new ProcessStartInfo(self.MainModule.FileName,arguments) { UseShellExecute = true, Verb = "runas" });
                    }
                    ExitApplication(); return;
                }
                invalidParameters = null; lastStatus = null; lastRecovery = null;
                monitoringRequested=true;nextReconnect=DateTime.UtcNow.AddSeconds(3);activeStatus=null;
                liveHeadline.Text = "正在读取传感器信息…"; liveMode.Text = "传感器读数到达后，状态会自动刷新。";
                session = Path.Combine(Store.Root, "Sessions", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(session);
                Store.Beat(session, "ui-heartbeat.json");
                if(agent!=null){agent.Dispose();agent=null;}
                using (var self = Process.GetCurrentProcess()) {
                    agent = AgentLauncher(session,self.Id,self.StartTime.ToUniversalTime().Ticks);
                }
                Send("observe", null); AddLog("开始实时只读连接。会话：" + session);
            } catch (Exception ex) { nextReconnect=DateTime.UtcNow.AddSeconds(3);if(automatic)AddLog("自动重连未成功，将继续重试："+ex.Message);else Error(ex); }
        }
        void Send(string mode, Settings settings, string backupPath = null, int? presetCurve = null) {
            string sequence = Guid.NewGuid().ToString("N");
            Store.Atomic(Path.Combine(session, "command.json"), new Command { Sequence = sequence, Mode = mode, Settings = settings, BackupPath=backupPath, PresetCurve=presetCurve, Consent = mode=="manual-preset" ? Runtime.PresetConsent : mode=="restore-backup" ? Runtime.RestoreConsent : mode == "manual-stop" ? Runtime.ManualConsent : mode == "control" ? Runtime.Consent : null });
            if (mode != "stop") { pendingSequence = sequence; sentEdits = edits; }
        }
        void SelectPreset(int curve) {
            if (!AgentActive()) { MessageBox.Show(this,"请先点“读取传感器信息”，再选择预设曲线。");return; }
            try {
                Send("manual-preset",null,null,curve);invalidParameters=null;
                parameters.Text="正在请求选择 A"+(curve-0xA0)+" 预设曲线，等待后台备份并回读确认。";
                parameters.ForeColor=Color.DarkOrange;AddLog(parameters.Text);
            } catch(Exception ex) { Error(ex); }
        }
        void ManualStop() {
            if (!AgentActive()) { MessageBox.Show(this, "请先点“读取传感器信息”。现在还没有发送停转请求。"); return; }
            using (var dialog = new ConsentForm(true)) if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try {
                Send("manual-stop", null); invalidParameters = null;
                parameters.Text = "手动停转请求已发送，等待后台备份和确认；不使用上方策略参数。"; parameters.ForeColor = Color.DarkOrange;
                AddLog(parameters.Text);
            } catch (Exception ex) { Error(ex); }
        }
        void Apply(bool experimental) {
            Settings s;
            try { s = CurrentSettings(); }
            catch (Exception ex) { invalidParameters = ex.Message; parameters.Text = "新参数没有生效：" + ex.Message; parameters.ForeColor = Color.DarkRed; Error(ex); return; }
            try {
                Store.Atomic(Path.Combine(Store.Root, "settings.json"), s); invalidParameters = null;
                if (!AgentActive()) {
                    if (experimental) { MessageBox.Show(this, "请先点“读取传感器信息”。现在还没有开始控制风扇。"); return; }
                    parameters.Text = "参数已保存。请先读取传感器信息，再用真实读数模拟策略。"; state.Text = "未连接实时数据，当前没有实时判断。";
                    parameters.ForeColor = Color.DarkGreen; AddLog(parameters.Text); return;
                }
                if (experimental) {
                    using (var dialog = new ConsentForm()) if (dialog.ShowDialog(this) != DialogResult.OK) return;
                }
                Send(experimental ? "control" : "simulate", s);
                parameters.Text = "参数已发送，等待后台确认；此时还不能当成已应用。"; parameters.ForeColor = Color.DarkOrange;
                AddLog(experimental ? "正在申请实验控制。后台会先检查并备份，再确认是否可开始。" : "已发送新参数，等待确认。接下来只显示判断结果，不请求停转。");
            } catch (Exception ex) { Error(ex); }
        }
        void Stop(bool closing) {
            if (AgentActive()) {
                try { Send(closing ? "stop" : "observe", null); AddLog(closing ? "正在恢复默认曲线并关闭传感器连接，请等待确认。" : "正在停止控制并恢复默认曲线；传感器会继续实时读取。"); }
                catch (Exception ex) { Error(ex); }
            } else { state.Text = session != null && File.Exists(Path.Combine(session,"armed.json")) ? "进程已停止，但原设置尚未确认恢复。请从备份恢复。" : "状态：已停止。"; if (closing) Close(); }
        }
        void Restore() {
            using (var dialog = new OpenFileDialog { InitialDirectory = Path.Combine(Store.Root, "Backups"), Filter = "原设置备份 (*.json)|*.json", Title = "选择原设置备份" }) {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                if (MessageBox.Show(this, "将恢复这份备份中的默认风扇曲线 A0，并读回确认。继续？", "恢复原设置", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
                try {
                    if (AgentActive()) { Send("restore-backup",null,dialog.FileName); parameters.Text="已发送备份恢复请求；传感器连接保持。"; }
                    else Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--restore \"" + dialog.FileName + "\"") { UseShellExecute = true, Verb = "runas" });
                }
                catch (Exception ex) { Error(ex); }
            }
        }
        void Tick() {
            try {
                if (AgentActive()) Store.Beat(session, "ui-heartbeat.json");
                if (session != null) {
                    string path = Path.Combine(session, "status.json");
                    if (File.Exists(path)) {
                        string raw = Store.ReadText(path);
                        var s = Store.Load<Status>(path);
                        activeStatus=s;
                        if (raw != lastStatus) {
                            lastStatus = raw;
                            if (s.Sample != null) telemetry.Text = string.Format("EC CPU：{0:F0}℃    CPU：{1:F1}%    GPU：{2}    风扇：{3} / {4} RPM\n插电：{5}    电池充电：{6}    更新时间：{7}", s.Sample.Temperature, s.Sample.CpuPercent, s.Sample.GpuKnown ? s.Sample.GpuPercent.ToString("F1") + "%" : "未知", s.Sample.Fan0, s.Sample.Fan1, s.Sample.PowerOnline ? "是" : "否", s.Sample.ChargeRateKnown ? s.Sample.ChargeWatts.ToString("F1") + " W" : "未知", ShortTime(s.SampleTimestamp ?? s.Timestamp));
                            else if(s.Reconnecting) telemetry.Text="读取失败："+s.ReadingError+"。正在持续重试，当前风扇状态未知。";
                            state.ForeColor = Color.Black;
                            state.Text = s.Mode + " · " + s.Message + ((s.Mode == "只读策略模拟" || s.Mode == "只读观察") ? "（只做判断，不控制风扇）" : "");
                            if (pendingSequence != null && s.AppliedSequence == pendingSequence) {
                                pendingSequence = null;
                                if(s.ReadingError!=null) { parameters.Text="读取失败，正在自动重连；本次操作未开始控制。";parameters.ForeColor=Color.DarkRed; }
                                else if(s.Error!=null) { parameters.Text="控制操作未完成："+s.Error+"；传感器继续读取。";parameters.ForeColor=Color.DarkRed; }
                                else if (s.Mode == "预设曲线") { parameters.Text="已确认选择 A"+(s.PresetCurve.Value-0xA0)+" 预设曲线；不使用上方停转策略参数。停止策略恢复 A0。";parameters.ForeColor=Color.DarkGreen; }
                                else if (s.Mode == "手动停转") { parameters.Text = "手动停转已启用：忽略上方策略参数。点“停止策略，恢复默认风扇曲线”结束。"; parameters.ForeColor = Color.DarkRed; }
                                else if (edits == sentEdits) { parameters.Text = s.Mode == "只读观察" ? "已连接实时数据；点“应用策略，仅模拟”才会使用你填写的参数。" : "后台已确认应用这组参数：" + (s.Mode == "只读策略模拟" ? "仅模拟，不控制风扇。" : "实验控制模式。"); parameters.ForeColor = Color.DarkGreen; }
                                else { parameters.Text = "你又修改了参数，这些新改动尚未应用。"; parameters.ForeColor = Color.DarkOrange; }
                                AddLog(parameters.Text + " 判断：" + s.Message);
                            }
                            if (s.BackupPath != null) backup.Text = "原设置备份：" + s.BackupPath;
                            if (s.Error != null) { state.ForeColor = Color.DarkRed; if (!log.Text.Contains(s.Error)) AddLog(s.Error); }
                        }
                        if (AgentActive() && !Store.Fresh(session, "status.json", 5)) { state.Text = "实时数据超过 5 秒没更新；上方是旧读数，现在不能据此判断。"; state.ForeColor = Color.DarkRed; }
                        if (!AgentActive()) { state.Text = monitoringRequested ? "采样进程已退出，正在自动恢复只读监测；上次读数已过期。" : "实时连接已停止；上方是最后一次读数，不是现在的数据。"; state.ForeColor = Color.DarkRed; pendingSequence = null; }
                        ShowLiveState(s, AgentActive(), Store.Fresh(session, "status.json", 5));
                    }
                    string recovery = Path.Combine(session, "guardian-result.json");
                    if (File.Exists(recovery)) {
                        string raw = Store.ReadText(recovery);
                        if (raw != lastRecovery) { lastRecovery = raw; var result = Store.Load<System.Collections.Generic.Dictionary<string, object>>(recovery); bool ok = result.ContainsKey("Restored") && Convert.ToBoolean(result["Restored"]); bool written = result.ContainsKey("DefaultCurveWritten") && Convert.ToBoolean(result["DefaultCurveWritten"]); AddLog(!ok ? "恢复检查没有成功，请使用“从备份恢复”。" : written ? "已请求恢复默认风扇曲线，并确认曲线编号。" : "恢复检查完成：没有遗留的停转请求，不需要执行恢复写入。"); }
                    }
                }
                if (invalidParameters != null) { parameters.Text = "新参数没有生效：" + invalidParameters; parameters.ForeColor = Color.DarkRed; }
                if (closeRequested && !AgentActive()) { closeRequested = false; Close(); }
                SizeContent();
            } catch (IOException) { /* An atomic file swap may be briefly in flight. */ }
            catch (Exception ex) { state.Text = "界面错误：" + ex.Message; }
            finally { MaintainMonitoring(); }
        }
        void MaintainMonitoring() {
            try {
                if(monitoringRequested && !closeRequested && !AgentActive() && DateTime.UtcNow>=nextReconnect) {
                    // Do not race an outstanding guardian recovery with a new connection.
                    bool recovering=session!=null && File.Exists(Path.Combine(session,"armed.json")) && !File.Exists(Path.Combine(session,"guardian-result.json"));
                    if(!recovering) { AddLog("自动重连传感器；仅恢复只读观察，不自动恢复控制。");Connect(true); }
                    else { state.Text="正在等待默认曲线恢复结果，完成后自动重连传感器；当前读数已过期。";nextReconnect=DateTime.UtcNow.AddSeconds(1); }
                }
            } catch(Exception ex) { state.Text="自动重连将继续重试："+ex.Message;nextReconnect=DateTime.UtcNow.AddSeconds(3); }
        }
        void ShowLiveState(Status status, bool connected, bool fresh) {
            bool recovery = session != null && File.Exists(Path.Combine(session, "armed.json"));
            if(monitoringRequested&&!closeRequested&&!connected) status=new Status {Reconnecting=true,ReadingError="采样进程已退出，正在自动重连"};
            var view = StatusDisplay.Build(status, connected, fresh, recovery);
            liveHeadline.Text = view.Headline; liveMode.Text = view.ModeLine;
            trayIcon.Text=connected&&fresh&&status!=null&&status.Sample!=null
                ? string.Format("HonorQuiet · {0:X2} · 风扇 {1} / {2} RPM",status.Sample.Curve,status.Sample.Fan0,status.Sample.Fan1)
                : "HonorQuiet · 暂无有效传感器读数";
            int selected = connected && fresh && status!=null && status.Sample!=null ? status.Sample.Curve : -1;
            foreach(var button in presetButtons) if(button!=null) {
                bool active=(int)button.Tag==selected;
                button.UseVisualStyleBackColor=!active;button.BackColor=active ? Color.FromArgb(201,224,255) : SystemColors.Control;
                button.ForeColor=active ? Color.FromArgb(0,60,145) : SystemColors.ControlText;
            }
            liveHeadline.ForeColor = status!=null && status.Mode=="预设曲线" && view.Fresh && !view.Attention ? Color.FromArgb(0,60,145) : recovery ? Color.DarkRed : !view.Fresh ? Color.DimGray : view.Attention ? Color.DarkOrange : Color.FromArgb(24, 87, 72);
        }
        static string ShortTime(string timestamp) { DateTimeOffset time; return DateTimeOffset.TryParse(timestamp, out time) ? time.ToString("HH:mm:ss") : timestamp; }
        internal void ShowPreviewState(string scenario) {
            var sample = new Sample { Temperature=48, CpuPercent=10, GpuKnown=true, GpuPercent=23, BatteryKnown=true, ChargeRateKnown=true, ChargeWatts=0, PowerOnline=true, Curve=0xA0, Fan0=2318, Fan1=1976 };
            var status = new Status { Mode="只读策略模拟", Sample=sample, WouldQuiet=false };
            if (scenario=="preset") { sample.Curve=0xA9;status.Mode="预设曲线";status.PresetCurve=0xA9; }
            if (scenario=="stopped") { sample.Fan0=0;sample.Fan1=0; }
            if (scenario=="requested") { status.Mode="实验控制";status.WouldQuiet=true;sample.Curve=0xAC; }
            if (scenario=="manual") { status.Mode="手动停转";status.WouldQuiet=true;sample.Curve=0xAC; }
            if (scenario=="recovered") { status.Mode="只读观察";status.Error="控制写入失败（模拟示例），已请求恢复默认曲线。"; }
            if (scenario=="reconnecting") { status.Reconnecting=true;status.ReadingError="读取暂时失败（模拟示例）";status.Sample=null; }
            ShowLiveState(status,true,scenario!="stale");
            telemetry.Text="界面预览（模拟数据，不是实机采样）\nEC CPU：48℃  CPU：10%  GPU：23%  电池充电：0W";
            state.Text = scenario=="manual" ? "手动停转 · 已请求停转，忽略所有策略条件；请手动恢复默认风扇曲线。" : scenario=="requested" ? "实验控制 · 已发出停转请求，目前还没有触发恢复默认风扇曲线的条件。" : "只读策略模拟 · 温度高于设置的“进入低温停转”阈值，暂不满足停转条件。（只做判断，不控制风扇）";
            if (scenario=="manual") parameters.Text="手动停转已启用：忽略上方策略参数。点“停止策略，恢复默认风扇曲线”结束。";
            if (scenario=="preset") {state.Text="预设曲线 · 已选择 A9；转速由该曲线决定，不使用上方停转策略参数。";parameters.Text="已确认选择 A9。停止策略恢复默认 A0。";}
            if (scenario=="recovered") { state.Text="只读观察 · 控制写入失败（模拟示例），已请求恢复默认曲线；继续读取传感器。";parameters.Text="控制已经停止，上方传感器读数继续实时刷新。"; }
            if (scenario=="reconnecting") { telemetry.Text="界面预览（模拟示例）：暂时没有有效读数，正在自动重连。";state.Text="传感器正在自动重试，控制不会自动重新启用。"; }
            SizeContent();
        }
    }
    sealed class ConsentForm : Form {
        public ConsentForm(bool manual = false) {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F); AutoScaleMode = AutoScaleMode.Dpi;
            Text = "确认开始实验控制"; ClientSize = new Size(650, 380); Font = new Font("Microsoft YaHei UI", 10); StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            var layout = new TableLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(12), ColumnCount=1, RowCount=2 };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,44));
            var message = new Label { Dock=DockStyle.Fill, Text = "这次会真的发送控制命令：条件满足时请求停转，超限时请求恢复默认风扇曲线。\n\n本机已有两次停转实测，分别约 9.5 秒和 14.3 秒后读到双风扇为 0。尚未验证所有负载和长期热稳定性，仍可能过热、死机或蓝屏。系统完全卡死时，恢复程序也可能无法工作。\n\n传感器会持续读取，关闭软件时先恢复默认曲线并回读确认。\n\n是否确认开始实行策略？" };
            if (manual) {
                Text = "确认手动停转风扇";
                message.Text = "将直接发送停转请求，跳过温度、CPU/GPU 使用率、充电功率、等待和停转时限。不会因温度升高而自动恢复。\n\n两次实测分别约 9.5 秒和 14.3 秒后读到停转，不保证所有工况相同。仍可能过热、死机或蓝屏。异常时会尝试恢复，但系统卡死时可能失效。\n\n请用“停止策略，恢复默认风扇曲线”结束；停止后传感器仍会实时读取。\n\n是否确认请求停转？";
            }
            var ok = new Button { Text = "确认", Size=new Size(130,34), Enabled = true, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", Size=new Size(100,34), DialogResult = DialogResult.Cancel };
            var buttons = new FlowLayoutPanel { Dock=DockStyle.Fill, FlowDirection=FlowDirection.RightToLeft, WrapContents=false };
            buttons.Controls.Add(cancel);buttons.Controls.Add(ok);
            layout.Controls.Add(message);layout.Controls.Add(buttons);Controls.Add(layout); CancelButton = cancel;
            ResumeLayout(true);
        }
    }
    static class Program {
        internal static int RunUi(string[] args,string instanceName=null,Action<MainForm> configure=null) {
            bool handoff=args.Length==3&&args[0]=="--read-after-exit";
            if(handoff && !SingleInstance.WaitForPreviousUiExit(int.Parse(args[1]),long.Parse(args[2])))
                throw new InvalidOperationException("旧窗口尚未退出，无法交接管理员窗口。请先退出旧窗口再重试。");
            using(var instance=new SingleInstance(instanceName ?? SingleInstance.Name)) {
                if(!instance.IsPrimary) {
                    if(!instance.ActivateExisting())return 2;
                    return 0;
                }
                using(var form=new MainForm()) {
                    form.UseSingleInstance(instance);
                    if(configure!=null)configure(form);
                    if(handoff || (args.Length==1&&args[0]=="--read"))form.Shown+=delegate {form.Connect();};
                    Application.Run(form);
                }
            }
            return 0;
        }
        [STAThread] static int Main(string[] args) {
            try {
                if (args.Length == 2 && args[0] == "--gpu-snapshot") {
                    var samples = new System.Collections.Generic.List<object>();
                    using (var sampler = new GpuSampler()) for (int i = 0; i < 4; i++) {
                        Thread.Sleep(1000); var clock = Stopwatch.StartNew(); var sample = sampler.Read();
                        samples.Add(new { Timestamp = DateTimeOffset.Now.ToString("o"), Sample = sample, ReadMilliseconds = clock.Elapsed.TotalMilliseconds });
                    }
                    Store.Atomic(args[1], new { HardwareWrites = 0, BiosCalls = 0, Samples = samples }); return 0;
                }
                if (args.Length == 2 && args[0] == "--inspect") {
                    var identity = Hardware.Inspect(); Hardware.AssertReviewed(identity);
                    Store.Atomic(args[1], identity); return 0;
                }
                if (args.Length == 2 && args[0] == "--snapshot") {
                    if (!MainForm.Admin) throw new InvalidOperationException("只读实机联调需要管理员权限。");
                    var samples = new System.Collections.Generic.List<Sample>();
                    string session = Path.Combine(Store.Root, "Sessions", "snapshot-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(session);
                    try {
                        using (var hardware = new Hardware()) {
                            for (int i = 0; i < 4; i++) { Thread.Sleep(1000); samples.Add(hardware.Read()); }
                            string backup = Runtime.BackupBeforeWrite(hardware, session);
                            Store.Atomic(args[1], new { Timestamp = DateTimeOffset.Now.ToString("o"), Mode = "read-only snapshot", HardwareWrites = 0, Identity = hardware.Id, Samples = samples, BackupPath = backup });
                        }
                        return 0;
                    } catch (Exception ex) { Store.Atomic(args[1], new { Error = ex.ToString(), Mode = "read-only snapshot", HardwareWrites = 0, Samples = samples }); return 1; }
                }
                if (args.Length == 4 && args[0] == "--agent") {
                    bool created;
                    using (var mutex = new Mutex(true, @"Global\HonorQuiet-M1050-Agent", out created)) {
                        if (!created) { Store.Atomic(Path.Combine(args[1], "status.json"), new Status { Error = "已有另一个 HonorQuiet 硬件连接。", Mode = "已停止" }); return 1; }
                        return Runtime.Agent(args[1], int.Parse(args[2]), long.Parse(args[3]));
                    }
                }
                if (args.Length == 6 && args[0] == "--guardian") return Runtime.Guardian(args[1], int.Parse(args[2]), long.Parse(args[3]), int.Parse(args[4]), long.Parse(args[5]));
                if (args.Length == 2 && args[0] == "--restore") {
                    if (!MainForm.Admin) throw new InvalidOperationException("恢复需要管理员权限。");
                    bool created;
                    using (var mutex = new Mutex(true, @"Global\HonorQuiet-M1050-Agent", out created)) {
                        if (!created) throw new InvalidOperationException("硬件连接仍在运行，请先停止它。");
                        Runtime.RestoreBackup(args[1], null);
                    }
                    MessageBox.Show("原曲线 0xA0 已写入并回读确认。此回读仅确认编号，不保证散热行为。", "HonorQuiet 恢复"); return 0;
                }
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                if ((args.Length == 2 || args.Length == 3 || args.Length == 5) && args[0] == "--ui-preview") {
                    using (var form = new MainForm()) {
                        form.Show(); Application.DoEvents();
                        if (args.Length==3 && (args[2]=="manual-confirm" || args[2]=="control-confirm")) {
                            using (var dialog = new ConsentForm(args[2]=="manual-confirm")) {
                                dialog.Show(form); Application.DoEvents();
                                using (var image = new Bitmap(dialog.Width, dialog.Height)) { dialog.DrawToBitmap(image,new Rectangle(Point.Empty,dialog.Size)); image.Save(args[1]); }
                            }
                            return 0;
                        }
                        if (args.Length==5) { form.PreviewWorkingArea(int.Parse(args[3]), int.Parse(args[4])); Application.DoEvents(); }
                        if (args.Length>=3) form.ShowPreviewState(args[2]);
                        Store.Atomic(args[1] + ".dpi.json", DisplayInfo.Read(form));
                        using (var image = new Bitmap(form.Width, form.Height)) { form.DrawToBitmap(image, new Rectangle(0, 0, form.Width, form.Height)); image.Save(args[1]); }
                        return 0;
                    }
                }
                return RunUi(args);
            } catch (Exception ex) { MessageBox.Show(ex.Message, "HonorQuiet", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
        }
    }
}
