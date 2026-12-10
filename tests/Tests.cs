using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;
using HonorQuiet;

static class Tests {
    static int count;
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); count++; }
    static void Throws(Action action, string why) { bool threw = false; try { action(); } catch { threw = true; } Check(threw, why); }
    static Sample Low() { return new Sample { Temperature = 42, CpuPercent = 3, GpuKnown = true, GpuPercent = 3, ChargeRateKnown = true, ChargeWatts = 0, BatteryKnown = true, Curve = 0xA0 }; }
    static Policy Quiet(out double time) {
        var policy = new Policy(new Settings());
        for (int i = 0; i <= 10; i++) policy.Step(Low(), i);
        time = 10; return policy;
    }
    static Identity Id() { return new Identity { Model = "ZQC-P", Board = "M1050", Bios = "1.12", DsdtHash = "cde752fbd0919356dbba6a766fb0b4295dc79c3681a9d9f231896cd4ce5fb08f", WmiHash = "6ee35cc8950713d91b6637699bdecb402134dafbd250b09169ba8a6efa447c9f" }; }
    sealed class Fake : IHardware {
        public Identity Id { get; set; }
        public int Current = 0xA0;
        public readonly List<int> Writes = new List<int>();
        public Action<int> BeforeWrite;
        public Func<Sample> ReadSample;
        public int ReadCount;
        public bool IgnoreWrites;
        public Fake() { Id = Tests.Id(); }
        public int Curve() { return Current; }
        public void SetCurve(int c) { if (BeforeWrite != null) BeforeWrite(c); Writes.Add(c); if(!IgnoreWrites) Current = c; }
        public Sample Read() { ReadCount++; var s=ReadSample==null ? Low() : ReadSample();s.Curve=Current;return s; }
        public void Dispose() { }
    }
    sealed class Counts { public Counts(){} public int Attempts;public int Successful;public int Writes; }
    sealed class SharedFake : IHardware {
        readonly string root;
        public SharedFake(string root) { this.root=root;if(File.Exists(Path.Combine(root,"open-failure.flag")))throw new IOException("simulated open failure"); }
        public Identity Id { get {return Tests.Id();} }
        public int Curve() { string file=Path.Combine(root,"fake-curve.txt");return File.Exists(file) ? int.Parse(File.ReadAllText(file)) : 0xA0; }
        public void SetCurve(int value) { var counts=ReadCounts(root);counts.Writes++;Store.Atomic(Path.Combine(root,"fake-counts.json"),counts);File.WriteAllText(Path.Combine(root,"fake-curve.txt"),value.ToString()); }
        public Sample Read() {
            var counts=ReadCounts(root);counts.Attempts++;
            bool failure=File.Exists(Path.Combine(root,"read-failure.flag"));if(!failure)counts.Successful++;
            Store.Atomic(Path.Combine(root,"fake-counts.json"),counts);
            if(failure)throw new IOException("simulated read failure");var s=Low();s.Curve=Curve();return s;
        }
        public void Dispose() { }
    }
    static Counts ReadCounts(string root) {string file=Path.Combine(root,"fake-counts.json");return File.Exists(file) ? Store.Load<Counts>(file) : new Counts();}
    static Button FindButton(Control parent,string text) {foreach(Control c in parent.Controls){var b=c as Button;if(b!=null&&b.Text==text)return b;var found=FindButton(c,text);if(found!=null)return found;}return null;}
    static int TextInputs(Control parent) {int result=parent is TextBox ? 1 : 0;foreach(Control c in parent.Controls)result+=TextInputs(c);return result;}
    static void PumpUntil(Func<bool> condition,string message,int milliseconds=8000) {
        var clock=Stopwatch.StartNew();while(!condition()&&clock.ElapsedMilliseconds<milliseconds){Application.DoEvents();Thread.Sleep(20);}Check(condition(),message);
    }
    static Status TryStatus(string session) {try{return session==null?null:Store.Load<Status>(Path.Combine(session,"status.json"));}catch{return null;}}
    static void UiMonitoringIntegration(string root) {
        string originalRoot=Store.Root;Store.Root=Path.Combine(root,"ui");Directory.CreateDirectory(Store.Root);
        Store.Atomic(Path.Combine(Store.Root,"settings.json"),new Settings {MaxQuietSeconds=0});
        string currentSession=null;Process reader=null;int launches=0;
        using(var form=new MainForm()) {
            form.ConnectionPermission=delegate{return true;};
            form.AgentLauncher=delegate(string path,int parent,long start){
                currentSession=path;launches++;
                reader=Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,"--fake-agent \""+Store.Root+"\" \""+path+"\" "+parent+" "+start){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden});return reader;
            };
            try {
                form.Show();form.Connect();
                var trayOption=(CheckBox)form.Controls.Find("CloseToTray",true)[0];
                Check(!trayOption.Checked,"Legacy settings leave close-to-tray disabled by default");
                var header=form.Controls.Find("WindowHeader",true)[0];
                Check(trayOption.Parent==header&&trayOption.Right>header.ClientSize.Width-20&&trayOption.Left>header.ClientSize.Width/2,"Tray option sits at the upper right of the header");
                PumpUntil(delegate{var s=TryStatus(currentSession);return s!=null&&s.Sample!=null;},"Real agent and guardian processes begin reading fake hardware");
                int readings=ReadCounts(Store.Root).Successful;
                FindButton(form,"应用策略，仅模拟").PerformClick();
                PumpUntil(delegate{var s=TryStatus(currentSession);return s!=null&&s.Mode=="只读策略模拟"&&ReadCounts(Store.Root).Successful>=readings+2;},"Click simulate keeps real UI and worker sampling");
                using(var confirm=new System.Windows.Forms.Timer {Interval=30}) {
                    confirm.Tick+=delegate {foreach(Form dialog in Application.OpenForms)if(dialog is ConsentForm){var button=FindButton(dialog,"确认");if(button!=null){button.PerformClick();break;}}};
                    confirm.Start();FindButton(form,"开始实行策略").PerformClick();confirm.Stop();
                }
                readings=ReadCounts(Store.Root).Successful;
                PumpUntil(delegate{var s=TryStatus(currentSession);return s!=null&&s.Mode=="实验控制"&&ReadCounts(Store.Root).Successful>=readings+2;},"Click strategy and click-only confirmation keep sampling");
                string fault=Path.Combine(Store.Root,"read-failure.flag");File.WriteAllText(fault,"fail");
                PumpUntil(delegate{var s=TryStatus(currentSession);return s!=null&&s.Reconnecting&&s.ReadingError!=null&&s.Sample==null;},"Worker remains alive and labels failed sensor reads as reconnecting");
                int failedPid=reader.Id;File.Delete(fault);
                PumpUntil(delegate{var s=TryStatus(currentSession);return s!=null&&!s.Reconnecting&&s.Sample!=null&&s.Mode=="只读观察";},"Failed read reconnects to observation without resuming control");
                Check(reader.Id==failedPid&&!reader.HasExited,"Transient read fault does not end the sampling process");
                int previousPid=reader.Id;reader.Kill();reader.WaitForExit(3000);
                PumpUntil(delegate{var s=TryStatus(currentSession);return launches>=2&&reader.Id!=previousPid&&s!=null&&s.Sample!=null&&s.Mode=="只读观察";},"UI automatically restarts exited reader in observation mode",12000);
                readings=ReadCounts(Store.Root).Successful;
                FindButton(form,"停止策略，恢复默认风扇曲线").PerformClick();
                PumpUntil(delegate{return ReadCounts(Store.Root).Successful>=readings+2;},"Restore button leaves the new sensor connection running");
                Check(ReadCounts(Store.Root).Writes==0,"Integration uses fake hardware and zero-duration strategy makes no control writes");
                Check(form.Controls.Find("OfflineDemo",true).Length==0,"Offline fake-data row removed");
                var layout=new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Dictionary<string,object>>(Store.Json(DisplayInfo.Read(form)));
                Check(Convert.ToInt32(layout["PresetButtons"])==9&&Convert.ToBoolean(layout["PresetButtonsOneRow"]),"Nine preset buttons share one row");
                Check(Convert.ToBoolean(layout["PresetButtonsFit"])&&Convert.ToBoolean(layout["PresetButtonsAligned"])&&Convert.ToBoolean(layout["PresetButtonHeightMatches"]),"Preset row fits, aligns with actions and has matching button height");
                int presetReaderPid=reader.Id;
                for(int n=1;n<=9;n++) {
                    int curve=0xA0+n;FindButton(form,"A"+n).PerformClick();
                    PumpUntil(delegate{var st=TryStatus(currentSession);return st!=null&&st.Mode=="预设曲线"&&st.PresetCurve==curve&&st.Sample!=null&&st.Sample.Curve==curve;},"Preset button chooses its own confirmed curve without typed consent");
                    Check(reader.Id==presetReaderPid&&!reader.HasExited,"Switching presets preserves sensor process");
                }
                PumpUntil(delegate{return !FindButton(form,"A9").UseVisualStyleBackColor;},"Read-back A9 is highlighted");
                string policyDigest=Store.Digest(Path.Combine(Store.Root,"settings.json"));
                trayOption.Checked=true;
                Check(Store.Load<WindowPreferences>(Path.Combine(Store.Root,"ui-settings.json")).CloseToTray,"Tray choice is saved immediately");
                Check(Store.Digest(Path.Combine(Store.Root,"settings.json"))==policyDigest,"Tray choice does not overwrite saved policy parameters");
                form.WindowState=FormWindowState.Maximized;
                int beforeTrayWrites=ReadCounts(Store.Root).Writes;
                readings=ReadCounts(Store.Root).Successful;
                form.Close();
                Check(!form.IsDisposed&&form.IsInTray,"Close hides the window and preserves its form");
                var hiddenFor=Stopwatch.StartNew();
                PumpUntil(delegate{return hiddenFor.ElapsedMilliseconds>=5000&&ReadCounts(Store.Root).Successful>=readings+2;},"Hidden UI continues sensor sampling and heartbeat",10000);
                Check(reader.Id==presetReaderPid&&!reader.HasExited&&Store.Fresh(currentSession,"ui-heartbeat.json",2),"Closing to tray preserves the same live worker and fresh UI heartbeat");
                var hiddenStatus=TryStatus(currentSession);
                Check(hiddenStatus!=null&&hiddenStatus.Armed&&hiddenStatus.Sample.Curve==0xA9&&ReadCounts(Store.Root).Writes==beforeTrayWrites,"Hiding to tray keeps A9 active without restore writes");
                form.TrayMenu.Items["OpenWindow"].PerformClick();
                Check(form.Visible&&!form.IsInTray&&form.WindowState==FormWindowState.Maximized,"Tray open restores the window and its maximized state");
                FindButton(form,"停止策略，恢复默认风扇曲线").PerformClick();
                PumpUntil(delegate{var st=TryStatus(currentSession);return st!=null&&st.Mode=="只读观察"&&st.Sample!=null&&st.Sample.Curve==0xA0&&!st.Armed;},"UI stop restores preset to A0 and clears recovery marker");
                int presetWrites=ReadCounts(Store.Root).Writes;
                using(var confirm=new System.Windows.Forms.Timer {Interval=30}) {
                    confirm.Tick+=delegate {foreach(Form dialog in Application.OpenForms)if(dialog is ConsentForm){var button=FindButton(dialog,"确认");if(button!=null){button.PerformClick();break;}}};
                    confirm.Start();FindButton(form,"停转风扇").PerformClick();confirm.Stop();
                }
                PumpUntil(delegate{var s=TryStatus(currentSession);return s!=null&&s.Mode=="手动停转"&&s.Sample!=null&&s.Sample.Curve==0xAC;},"Manual click confirmation selects fake stop curve before shutdown");
                form.Close();Check(form.IsInTray&&!form.IsDisposed,"Manual stop mode can also remain active in tray");
                form.TrayMenu.Items["ExitApplication"].PerformClick();PumpUntil(delegate{return form.IsDisposed;},"Tray exit bypasses close-to-tray and waits for default curve verification");
                var final=TryStatus(currentSession);Check(final!=null&&final.ExitCurveVerified&&final.Mode=="已停止","Exit status confirms default curve readback before shutdown");
                Check(File.ReadAllText(Path.Combine(Store.Root,"fake-curve.txt"))=="160"&&ReadCounts(Store.Root).Writes==presetWrites+2,"Closing actual UI restored fake AC to A0 before exit");
            } finally {
                if(reader!=null&&!reader.HasExited){Store.Atomic(Path.Combine(currentSession,"command.json"),new Command {Mode="stop",Sequence=Guid.NewGuid().ToString("N")});reader.WaitForExit(5000);if(!reader.HasExited){reader.Kill();reader.WaitForExit(2000);}}
                Store.Root=originalRoot;
            }
        }
    }
    static void UiTrayPreferences(string root) {
        string originalRoot=Store.Root;Store.Root=Path.Combine(root,"tray-preferences");Directory.CreateDirectory(Store.Root);
        try {
            using(var form=new MainForm()) {
                form.Show();Check(!((CheckBox)form.Controls.Find("CloseToTray",true)[0]).Checked,"New installation defaults to normal close");
                form.Close();Check(form.IsDisposed,"Unselected tray option closes a disconnected window normally");
            }
            Store.Atomic(Path.Combine(Store.Root,"ui-settings.json"),new WindowPreferences {CloseToTray=true});
            using(var form=new MainForm()) {
                form.Show();var option=(CheckBox)form.Controls.Find("CloseToTray",true)[0];Check(option.Checked,"Next launch restores saved tray preference");
                form.Close();Check(form.IsInTray,"Saved preference sends closing window to tray");
                form.OpenFromTray();option.Checked=false;form.Close();Check(form.IsDisposed,"Disabling preference restores normal close behavior");
            }
            Check(!Store.Load<WindowPreferences>(Path.Combine(Store.Root,"ui-settings.json")).CloseToTray,"Disabling tray is persisted");
            File.WriteAllText(Path.Combine(Store.Root,"ui-settings.json"),"broken json");
            using(var form=new MainForm()) {
                form.Show();Check(!((CheckBox)form.Controls.Find("CloseToTray",true)[0]).Checked,"Invalid tray preference falls back to normal close");form.Close();Check(form.IsDisposed,"Invalid preference cannot strand app in tray");
            }
        } finally {Store.Root=originalRoot;}
    }
    sealed class UiProbe { public int ProcessId;public bool Visible,Tray;public string WindowState; }
    static UiProbe ReadUiProbe(string root) {try{return Store.Load<UiProbe>(Path.Combine(root,"ui-probe.json"));}catch{return null;}}
    static Process StartSingleUi(string root,string instanceName) {
        return Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,"--single-ui \""+root+"\" \""+instanceName+"\"") {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden});
    }
    static int SingleUiWorker(string root,string instanceName) {
        Store.Root=root;Directory.CreateDirectory(root);
        using(var pulse=new System.Windows.Forms.Timer {Interval=50}) {
            var life=Stopwatch.StartNew();
            return Program.RunUi(new string[0],instanceName,delegate(MainForm form) {
                File.AppendAllText(Path.Combine(root,"created.txt"),Process.GetCurrentProcess().Id+Environment.NewLine);
                form.Shown+=delegate {pulse.Start();};
                pulse.Tick+=delegate {
                    string action=Path.Combine(root,"action.txt");
                    if(File.Exists(action)) {
                        string command=File.ReadAllText(action);File.Delete(action);
                        if(command=="tray") {((CheckBox)form.Controls.Find("CloseToTray",true)[0]).Checked=true;form.Close();}
                        if(command=="maximize")form.WindowState=FormWindowState.Maximized;
                        if(command=="minimize")form.WindowState=FormWindowState.Minimized;
                        if(command=="exit") {form.ExitApplication();return;}
                    }
                    if(life.ElapsedMilliseconds>30000) {form.ExitApplication();return;}
                    Store.Atomic(Path.Combine(root,"ui-probe.json"),new UiProbe {ProcessId=Process.GetCurrentProcess().Id,Visible=form.Visible,Tray=form.IsInTray,WindowState=form.WindowState.ToString()});
                };
            });
        }
    }
    static void UiSingleInstance(string root) {
        string home=Path.Combine(root,"single-instance"),other=Path.Combine(root,"another-install");Directory.CreateDirectory(home);Directory.CreateDirectory(other);
        string name=@"Local\HonorQuiet-Tests-"+Guid.NewGuid().ToString("N");
        var children=new List<Process>();
        try {
            var primary=StartSingleUi(home,name);children.Add(primary);
            PumpUntil(delegate{var p=ReadUiProbe(home);return p!=null&&p.Visible;},"First single-instance launch opens its main window");
            int primaryId=primary.Id;
            File.WriteAllText(Path.Combine(home,"action.txt"),"maximize");
            PumpUntil(delegate{var p=ReadUiProbe(home);return p!=null&&p.WindowState=="Maximized";},"Primary test window can be maximized");
            var duplicate=StartSingleUi(other,name);children.Add(duplicate);
            Check(duplicate.WaitForExit(6000)&&duplicate.ExitCode==0,"Second launch activates existing instance and exits");
            Check(!File.Exists(Path.Combine(other,"created.txt"))&&ReadUiProbe(home).ProcessId==primaryId,"Another install directory cannot create a second main form");
            Check(ReadUiProbe(home).WindowState=="Maximized","Activating a visible window preserves maximized state");
            File.WriteAllText(Path.Combine(home,"action.txt"),"tray");
            PumpUntil(delegate{var p=ReadUiProbe(home);return p!=null&&p.Tray&&!p.Visible;},"Primary window hides to tray before duplicate launch");
            duplicate=StartSingleUi(other,name);children.Add(duplicate);
            Check(duplicate.WaitForExit(6000)&&duplicate.ExitCode==0,"Duplicate launch exits when primary is in tray");
            PumpUntil(delegate{var p=ReadUiProbe(home);return p!=null&&p.Visible&&!p.Tray&&p.WindowState=="Maximized";},"Duplicate restores the same hidden window from tray");
            File.WriteAllText(Path.Combine(home,"action.txt"),"minimize");
            PumpUntil(delegate{var p=ReadUiProbe(home);return p!=null&&p.WindowState=="Minimized";},"Primary window minimizes before duplicate launch");
            duplicate=StartSingleUi(other,name);children.Add(duplicate);
            Check(duplicate.WaitForExit(6000)&&duplicate.ExitCode==0,"Duplicate launch exits when primary is minimized");
            PumpUntil(delegate{var p=ReadUiProbe(home);return p!=null&&p.WindowState=="Maximized";},"Duplicate restores minimized primary to its previous state");
            long started=primary.StartTime.ToUniversalTime().Ticks;
            Check(!SingleInstance.WaitForPreviousUiExit(primary.Id,started,30),"Elevation handoff cannot proceed while old UI is still alive");
            Check(SingleInstance.WaitForPreviousUiExit(primary.Id,started+1,30),"Handoff does not wait on a reused process identifier");
            File.WriteAllText(Path.Combine(home,"action.txt"),"exit");
            Check(primary.WaitForExit(6000)&&primary.ExitCode==0,"Primary exits through normal restore-aware shutdown path");
            Check(SingleInstance.WaitForPreviousUiExit(primaryId,started,30),"Elevation handoff proceeds after old UI exits");
            File.Delete(Path.Combine(home,"ui-probe.json"));
            var restarted=StartSingleUi(home,name);children.Add(restarted);
            PumpUntil(delegate{var p=ReadUiProbe(home);return p!=null&&p.ProcessId==restarted.Id&&p.Visible;},"UI mutex is released and app can restart after normal exit");
            using(var hold=Mutex.OpenExisting(name)) {
                restarted.Kill();restarted.WaitForExit(3000);File.Delete(Path.Combine(home,"ui-probe.json"));
                restarted=StartSingleUi(home,name);children.Add(restarted);
                PumpUntil(delegate{var p=ReadUiProbe(home);return p!=null&&p.ProcessId==restarted.Id&&p.Visible;},"Abandoned UI mutex allows restart after a crashed primary");
                File.WriteAllText(Path.Combine(home,"action.txt"),"exit");
                Check(restarted.WaitForExit(6000)&&restarted.ExitCode==0,"Recovered primary exits cleanly");
            }
        } finally {
            foreach(var child in children) {try {if(!child.HasExited){child.Kill();child.WaitForExit(3000);}}finally{child.Dispose();}}
        }
    }
    [STAThread] public static int Main(string[] args) {
        if(args.Length==3&&args[0]=="--single-ui")return SingleUiWorker(args[1],args[2]);
        if(args.Length==1 && args[0]=="--idle") { for(int i=0;i<200;i++)System.Threading.Thread.Sleep(100);return 0; }
        if(args.Length==5&&args[0]=="--fake-agent") {Store.Root=args[1];Runtime.OpenHardware=delegate{return new SharedFake(Store.Root);};return Runtime.Agent(args[2],int.Parse(args[3]),long.Parse(args[4]));}
        if(args.Length==6&&args[0]=="--guardian") {Store.Root=Directory.GetParent(Directory.GetParent(args[1]).FullName).FullName;Runtime.OpenHardware=delegate{return new SharedFake(Store.Root);};return Runtime.Guardian(args[1],int.Parse(args[2]),long.Parse(args[3]),int.Parse(args[4]),long.Parse(args[5]));}
        string root = args[0]; Directory.CreateDirectory(root); Store.Root = root;
        var checks = new List<Action> {
            delegate {
                for(int curve=0xA1;curve<=0xA9;curve++) {
                    string session=Path.Combine(root,"preset-"+curve);Directory.CreateDirectory(session);
                    var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};var st=new Status();var controller=new SessionController(fake,session,st);
                    fake.BeforeWrite=delegate(int c){if(c!=0xA0)Check(File.Exists(Path.Combine(session,"recovery.json"))&&File.Exists(Path.Combine(session,"armed.json")),"Preset is backed up and armed before hardware write");};
                    controller.Handle(new Command {Mode="manual-preset",PresetCurve=curve,Consent=Runtime.PresetConsent,Settings=new Settings {QuietBelow=100,AutoAbove=0}},true);
                    Check(st.Mode=="预设曲线"&&fake.Current==curve&&st.PresetCurve==curve,"Preset bypasses unrelated invalid policy parameters");
                    string backup=st.BackupPath;Check(Store.Load<Backup>(backup).OriginalCurve==0xA0,"Preset backup preserves actual A0");
                    int writes=fake.Writes.Count;var hot=Low();hot.Curve=curve;hot.Temperature=100;hot.CpuPercent=100;hot.GpuKnown=false;hot.GpuPercent=-1;hot.ChargeRateKnown=false;hot.ChargeWatts=-1;
                    controller.Update(hot,1000000,true);
                    Check(fake.Current==curve&&fake.Writes.Count==writes&&st.Error==null,"Preset holds without load, GPU, charging or strategy-time gates and avoids repeated writes");
                    var view=StatusDisplay.Build(st,true,true);Check(view.Headline.Contains("A"+(curve-0xA0))&&view.ModeLine.Contains("预设曲线"),"Status distinguishes selected preset from RPM");
                    Runtime.EnsureDefaultOnExit(session);Check(fake.Current==0xA0&&!File.Exists(Path.Combine(session,"armed.json")),"Exit restores each preset to A0");
                }
            },
            delegate {
                string session=Path.Combine(root,"preset-switch");Directory.CreateDirectory(session);var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};var st=new Status();var ctl=new SessionController(fake,session,st);
                ctl.Handle(new Command {Mode="manual-preset",PresetCurve=0xA1,Consent=Runtime.PresetConsent},true);string first=st.BackupPath;
                ctl.Handle(new Command {Mode="manual-preset",PresetCurve=0xA9,Consent=Runtime.PresetConsent},true);
                Check(fake.Current==0xA9&&File.Exists(first)&&st.BackupPath!=first,"Preset switch preserves old backup and confirms new preset");
                ctl.Handle(new Command {Mode="observe"},true);Check(fake.Current==0xA0&&st.Mode=="只读观察","Stop command returns A9 to original A0");
            },
            delegate {
                string session=Path.Combine(root,"preset-write-failure");Directory.CreateDirectory(session);var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};fake.BeforeWrite=delegate(int c){if(c==0xA9)throw new IOException("preset write failure");};var st=new Status();var ctl=new SessionController(fake,session,st);
                ctl.Handle(new Command {Mode="manual-preset",PresetCurve=0xA9,Consent=Runtime.PresetConsent},true);
                Check(st.Error!=null&&st.Mode=="只读观察"&&fake.Current==0xA0&&!File.Exists(Path.Combine(session,"armed.json")),"Failed preset write restores A0 and returns to observation");
                int reads=fake.ReadCount;ctl.Update(fake.Read(),0,true);Check(fake.ReadCount>reads,"Readings continue after preset write failure");
            },
            delegate {
                string session=Path.Combine(root,"preset-readback-failure");Directory.CreateDirectory(session);var fake=new Fake {IgnoreWrites=true};Runtime.OpenHardware=delegate{return fake;};var st=new Status();var ctl=new SessionController(fake,session,st);
                ctl.Handle(new Command {Mode="manual-preset",PresetCurve=0xA9,Consent=Runtime.PresetConsent},true);
                Check(st.Error!=null&&st.Mode=="只读观察"&&fake.Current==0xA0,"Preset not selected unless readback confirms it");
            },
            delegate {
                string session=Path.Combine(root,"preset-external-change");Directory.CreateDirectory(session);var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};var st=new Status();var ctl=new SessionController(fake,session,st);
                ctl.Handle(new Command {Mode="manual-preset",PresetCurve=0xA9,Consent=Runtime.PresetConsent},true);fake.Current=0xA2;ctl.Update(fake.Read(),0,true);
                Check(st.Error!=null&&fake.Current==0xA0&&st.PresetCurve==null,"External curve change ends preset mode and restores original");
            },
            delegate {
                foreach(int bad in new[]{-1,0,0xA0,0xAA,0xAB,0xAC,0xFF}) {int c=bad;Throws(delegate{Runtime.ValidateCommand(new Command {Mode="manual-preset",PresetCurve=c,Consent=Runtime.PresetConsent});},"Reject unsupported preset command");}
                Throws(delegate{Runtime.ValidateCommand(new Command {Mode="manual-preset",PresetCurve=0xA9});},"Preset requires explicit click command");
                Throws(delegate{Runtime.ValidateCommand(new Command {Mode="observe",PresetCurve=0xA9});},"Observation cannot carry a preset selection");
                for(int c=0xA1;c<=0xA9;c++) {var bytes=Hardware.Request("SetCurve",c);Check(bytes[0]==7&&bytes[1]==8&&bytes[2]==c&&bytes[3]==0,"Preset packet uses reviewed IFCI selector only");}
            },
            delegate {
                string session=Path.Combine(root,"heartbeat-cache");Directory.CreateDirectory(session);string path=Path.Combine(session,"ui-heartbeat.json");
                Store.Beat(session,"ui-heartbeat.json");Check(Store.Fresh(session,"ui-heartbeat.json",4),"Heartbeat content initially fresh");File.Delete(path);
                Check(Store.Fresh(session,"ui-heartbeat.json",4),"Transient heartbeat lookup failure uses original timestamp without false interruption");
                Store.Atomic(path,new Heartbeat {utc=DateTime.UtcNow.AddSeconds(-10).Ticks});Check(!Store.Fresh(session,"ui-heartbeat.json",4),"Old heartbeat remains expired with caching");File.Delete(path);
                Check(!Store.Fresh(session,"ui-heartbeat.json",4),"Cache never renews an expired heartbeat");
            },
            delegate {
                string session=Path.Combine(root,"strategy-no-rpm-deadline");Directory.CreateDirectory(session);var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};
                fake.ReadSample=delegate{var s=Low();s.Fan0=2800;s.Fan1=2500;s.GpuAgeSeconds=60;s.TelemetryAgeSeconds=60;return s;};
                var status=new Status();var controller=new SessionController(fake,session,status);
                controller.Handle(new Command {Mode="control",Consent=Runtime.Consent,Settings=new Settings {StableSeconds=3,MaxQuietSeconds=300}},true);
                controller.Update(fake.Read(),0,true);controller.Update(fake.Read(),3,true);controller.Update(fake.Read(),20,true);
                Check(status.Mode=="实验控制"&&status.WouldQuiet&&fake.Current==0xAC&&status.Error==null,"Strategy holds stop request past eight seconds and long sample gaps with aged metadata");controller.StopControl();
            },
            delegate {
                var fault=new FaultConfirmation();Check(!fault.Confirm(true)&&!fault.Confirm(false),"One transient failed check cannot trip guardian");
                Check(!fault.Confirm(true)&&!fault.Confirm(true)&&fault.Confirm(true),"Three consecutive fault checks trigger recovery");
                Check(!fault.Confirm(false)&&!fault.Confirm(true),"Healthy checks reset guardian fault confirmation");
            },
            delegate {
                using(var strategy=new ConsentForm())using(var manual=new ConsentForm(true)) {
                    Check(TextInputs(strategy)==0&&TextInputs(manual)==0,"Neither control confirmation contains a text input");
                    Check(FindButton(strategy,"确认").Enabled&&FindButton(manual,"确认").Enabled,"Both confirmations accept a click immediately");
                }
            },
            delegate {
                string session=Path.Combine(root,"read-retry");Directory.CreateDirectory(session);var status=new Status();var fake=new Fake();int attempts=0;
                Runtime.OpenHardware=delegate{attempts++;if(attempts<3)throw new IOException("simulated hardware unavailable");return fake;};
                using(var monitor=new PersistentMonitor(session,status)) {
                    monitor.Poll(null,0,true);monitor.Poll(null,1,true);
                    Check(status.Reconnecting&&status.Sample==null&&attempts==2,"Opening failure is retried without claiming current readings");
                    monitor.Poll(null,2,true);Check(!status.Reconnecting&&status.Sample!=null&&status.SampleTimestamp!=null,"Opening eventually recovers on the same monitoring loop");
                    fake.ReadSample=delegate{throw new IOException("temporary read failure");};
                    monitor.Poll(new Command {Mode="control",Consent=Runtime.Consent,Settings=new Settings {MaxQuietSeconds=0}},3,true);
                    Check(status.Reconnecting&&status.Mode=="只读观察","Read failure suspends control and keeps monitoring scheduled");
                    var view=StatusDisplay.Build(status,true,true);Check(!view.Fresh&&view.Headline.Contains("重连"),"Fresh retry status never masquerades as fresh sensor data");
                    fake.ReadSample=null;monitor.Poll(null,4,true);Check(status.Sample!=null&&!status.Reconnecting&&status.Mode=="只读观察","Read recovery does not silently resume the previous control command");
                }
            },
            delegate {
                string session=Path.Combine(root,"exit-verify");Directory.CreateDirectory(session);var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};
                Runtime.EnsureDefaultOnExit(session);Check(fake.Writes.Count==0,"Exit verifies an already-default curve without unnecessary writes");
                fake.Current=0xAC;Runtime.EnsureDefaultOnExit(session);Check(fake.Current==0xA0&&fake.Writes.Count==1,"Exit restores and verifies default curve even without an armed marker");
                fake.Current=0xAC;fake.BeforeWrite=delegate(int value){throw new IOException("restore failed");};Throws(delegate{Runtime.EnsureDefaultOnExit(session);},"Failed exit recovery is not reported as verified");
            },
            delegate {
                string session=Path.Combine(root,"strategy-stop-monitoring");Directory.CreateDirectory(session);var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};
                var status=new Status();var controller=new SessionController(fake,session,status);
                controller.Handle(new Command {Mode="control",Consent=Runtime.Consent,Settings=new Settings {StableSeconds=3}},true);
                for(int i=0;i<=3;i++)controller.Update(fake.Read(),i,true);
                Check(status.Mode=="实验控制"&&fake.Current==0xAC,"Strategy mode still reaches stop after stable low load");
                controller.Handle(new Command {Mode="observe"},true);controller.Update(fake.Read(),4,true);
                Check(status.Mode=="只读观察"&&fake.Current==0xA0&&fake.ReadCount==5,"Stopping strategy keeps same live sampling connection");
                string backup=status.BackupPath;int reads=fake.ReadCount;
                controller.Handle(new Command {Mode="restore-backup",Consent=Runtime.RestoreConsent,BackupPath=backup},true);controller.Update(fake.Read(),5,true);
                Check(status.Mode=="只读观察"&&status.Error==null&&fake.ReadCount==reads+1,"Explicit backup recovery works while telemetry remains connected");
                Throws(delegate {Runtime.ValidateCommand(new Command {Mode="restore-backup",BackupPath=backup});},"Backup recovery retains confirmation requirement");
            },
            delegate {
                string session=Path.Combine(root,"continuous-monitoring");Directory.CreateDirectory(session);
                var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};var status=new Status();var controller=new SessionController(fake,session,status);
                controller.Handle(new Command {Mode="manual-stop",Consent=Runtime.ManualConsent,Sequence="manual"},true);
                controller.Update(fake.Read(),0,true);Check(fake.Current==0xAC&&status.Mode=="手动停转","Manual request stays within the live monitoring session");
                controller.Update(fake.Read(),1,true);int reads=fake.ReadCount;
                controller.Handle(new Command {Mode="observe",Sequence="restore"},true);
                for(int i=2;i<7;i++) controller.Update(fake.Read(),i,true);
                Check(fake.Current==0xA0&&status.Mode=="只读观察"&&!status.Armed,"Stop control restores default curve and returns to observation");
                Check(fake.ReadCount==reads+5&&status.Sample.Curve==0xA0,"Telemetry keeps sampling after restoration without reconnecting");
                Check(status.AppliedSequence=="restore"&&status.Error==null,"Stop control acknowledged without terminating session");
                int writes=fake.Writes.Count;controller.Handle(new Command {Mode="observe",Sequence="again"},true);controller.Update(fake.Read(),7,true);
                Check(fake.Writes.Count==writes&&fake.ReadCount==reads+6,"Repeated stop keeps monitoring and does not rewrite default curve unnecessarily");
                controller.Handle(new Command {Mode="manual-stop",Consent=Runtime.ManualConsent,Sequence="retry"},true);controller.Update(fake.Read(),8,true);
                Check(fake.Current==0xAC&&status.Mode=="手动停转","Manual control can restart in same connection");controller.StopControl();
            },
            delegate {
                string session=Path.Combine(root,"ineffective-stop-monitoring");Directory.CreateDirectory(session);
                var fake=new Fake();fake.ReadSample=delegate{var s=Low();s.Fan0=2500;s.Fan1=2400;return s;};Runtime.OpenHardware=delegate{return fake;};
                var status=new Status();var controller=new SessionController(fake,session,status);
                controller.Handle(new Command {Mode="manual-stop",Consent=Runtime.ManualConsent},true);controller.Update(fake.Read(),0,true);controller.Update(fake.Read(),9,true);
                Check(status.Mode=="手动停转"&&fake.Current==0xAC&&status.Armed,"Nonzero RPM after eight seconds no longer cancels manual control");
                Check(status.Error==null&&status.Sample.Fan0==2500,"Nonzero fan speed remains visible without being treated as a command failure");
                int writes=fake.Writes.Count,reads=fake.ReadCount;for(int i=10;i<15;i++)controller.Update(fake.Read(),i,true);
                Check(fake.ReadCount==reads+5&&fake.Writes.Count==writes&&status.Mode=="手动停转","Slow stop keeps monitoring and avoids repeated writes");controller.StopControl();
            },
            delegate {
                string session=Path.Combine(root,"write-failure-monitoring");Directory.CreateDirectory(session);var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};
                fake.BeforeWrite=delegate(int curve){if(curve==0xAC)throw new IOException("simulated stop failure");};var status=new Status();var controller=new SessionController(fake,session,status);
                controller.Handle(new Command {Mode="manual-stop",Consent=Runtime.ManualConsent},true);controller.Update(fake.Read(),0,true);
                Check(status.Mode=="只读观察"&&status.Error!=null&&!status.Armed,"Stop write exception recovers and drops control only");controller.Update(fake.Read(),1,true);
                Check(fake.ReadCount==2&&status.Sample!=null,"Sampling continues after failed control write");
            },
            delegate {
                string session=Path.Combine(root,"recovery-failure-monitoring");Directory.CreateDirectory(session);var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};
                fake.ReadSample=delegate{var s=Low();s.Fan0=2500;return s;};var status=new Status();var controller=new SessionController(fake,session,status);
                controller.Handle(new Command {Mode="manual-stop",Consent=Runtime.ManualConsent},true);controller.Update(fake.Read(),0,true);
                fake.BeforeWrite=delegate(int curve){if(curve==0xA0)throw new IOException("simulated recovery failure");};controller.Handle(new Command {Mode="observe"},true);controller.Update(fake.Read(),9,true);
                Check(status.Mode=="只读观察"&&status.Armed&&status.Error.Contains("恢复默认风扇曲线失败"),"Failed recovery keeps pending marker and explicit error while monitoring");
                controller.Update(fake.Read(),10,true);Check(status.Sample.Curve==0xAC,"Failed recovery does not claim default curve");
                fake.BeforeWrite=null;controller.Handle(new Command {Mode="observe"},true);controller.Update(fake.Read(),11,true);
                Check(fake.Current==0xA0&&!status.Armed&&status.Error==null,"Explicit stop retries recovery and monitoring still continues");
            },
            delegate {
                string session=Path.Combine(root,"backup-rejected-monitoring");Directory.CreateDirectory(session);var fake=new Fake();fake.Current=0xAB;Runtime.OpenHardware=delegate{return fake;};
                var status=new Status();var controller=new SessionController(fake,session,status);controller.Handle(new Command {Mode="manual-stop",Consent=Runtime.ManualConsent},true);controller.Update(fake.Read(),0,true);
                Check(status.Mode=="只读观察"&&status.Error!=null&&fake.Writes.Count==0&&fake.ReadCount==1,"Refused control leaves monitoring alive and makes no hardware write");
                controller.Handle(new Command {Mode="control",Consent=Runtime.Consent},false);controller.Update(fake.Read(),1,false);
                Check(status.Mode=="只读观察"&&fake.ReadCount==2&&fake.Writes.Count==0,"Unavailable guardian blocks control but does not block telemetry");
            },
            delegate {
                Throws(delegate { Runtime.ValidateCommand(new Command {Mode="manual-stop"}); }, "Manual stop requires explicit separate consent");
                Throws(delegate { Runtime.ValidateCommand(new Command {Mode="manual-stop",Consent=Runtime.Consent}); }, "Policy consent cannot authorize manual bypass");
                Throws(delegate { Runtime.ValidateCommand(new Command {Mode="control",Consent=Runtime.ManualConsent}); }, "Manual consent cannot silently authorize strategy mode");
                Runtime.ValidateCommand(new Command {Mode="manual-stop",Consent=Runtime.ManualConsent});
                Check(true,"Explicit manual consent accepted");
                var policy = new Policy(new Settings {MaxQuietSeconds=0});
                var hot = Low(); hot.Temperature=99;hot.CpuPercent=100;hot.GpuPercent=100;hot.ChargeWatts=100;hot.PowerOnline=true;
                Check(!Runtime.Decide(policy, hot, 0, false).Quiet,"Strategy rejects hot busy sample");
                Check(Runtime.Decide(policy, hot, 0, true).Quiet,"Manual bypass ignores all load and temperature thresholds and zero stop time");
                Check(Runtime.Decide(policy, null, 1000000, true).Quiet,"Manual decision has no policy time or sensor gate; read exceptions remain handled by agent");
                var view=StatusDisplay.Build(new Status {Mode="手动停转",Sample=hot,WouldQuiet=true},true,true);
                Check(view.ModeLine.Contains("忽略策略条件")&&view.Headline.Contains("默认风扇曲线"),"Manual goal does not override actual read-back curve");
            },
            delegate {
                string session=Path.Combine(root,"manual-stop");Directory.CreateDirectory(session);
                var fake=new Fake();string path=Runtime.BackupBeforeWrite(fake,session);int? expected=0xA0;var sample=Low();
                fake.BeforeWrite=delegate(int curve) { Check(File.Exists(path)&&File.Exists(Path.Combine(session,"armed.json")),"Verified backup and armed marker precede stop write"); };
                Runtime.ApplyCurve(fake,session,sample,true,ref expected);
                Check(fake.Writes.Count==1&&fake.Current==0xAC&&expected==0xAC&&sample.Curve==0xAC,"Manual request selects only reviewed stop curve and reports confirmed identifier");
                Runtime.ApplyCurve(fake,session,sample,true,ref expected);Check(fake.Writes.Count==1,"Manual mode avoids repeated writes while stop curve remains selected");
                fake.BeforeWrite=null;Runtime.OpenHardware=delegate{return fake;};
                Runtime.RestoreBackup(path,Store.Digest(path));Check(fake.Current==0xA0&&fake.Writes.Count==2,"Normal restore uses original curve after manual stop");
                // This test folder is outside Sessions; mimic successful session marker cleanup.
                File.Delete(Path.Combine(session,"armed.json"));
            },
            delegate {
                string session=Path.Combine(root,"manual-write-failure");Directory.CreateDirectory(session);
                var fake=new Fake();string path=Runtime.BackupBeforeWrite(fake,session);int? expected=0xA0;var sample=Low();
                fake.BeforeWrite=delegate(int curve){throw new IOException("simulated firmware failure");};
                Throws(delegate {Runtime.ApplyCurve(fake,session,sample,true,ref expected);},"Failed manual write propagates to recovery handler");
                Check(File.Exists(Path.Combine(session,"armed.json"))&&expected==0xA0,"Failed write keeps restoration marker and does not claim confirmed stop");
                fake.BeforeWrite=null;Runtime.OpenHardware=delegate{return fake;};
                Check(Runtime.Guardian(session,0,0,0,0)==0&&fake.Current==0xA0,"Guardian restores original curve after failed manual write");
                Check(!File.Exists(Path.Combine(session,"armed.json")),"Successful manual recovery clears pending marker");
            },
            delegate { var s = new Settings(); s.AutoAbove = s.QuietBelow; Throws(s.Validate, "No inverted or zero hysteresis"); },
            delegate { var s = new Settings(); s.AutoAbove = 101; Throws(s.Validate, "Reject cutoff outside requested 0..100 range"); },
            delegate { var s = new Settings(); s.QuietBelow = double.NaN; Throws(s.Validate, "Reject NaN"); },
            delegate { var s = new Settings(); s.MaxQuietSeconds = -1; Throws(s.Validate, "Negative quiet interval rejected"); },
            delegate { var s = new Settings(); s.CooldownSeconds = 0; s.Validate(); Check(true, "Zero extra cooldown accepted"); s.CooldownSeconds = -1; Throws(s.Validate, "Negative cooldown rejected"); },
            delegate {
                var s = new Settings { QuietBelow = 0, AutoAbove = 3, MaxCpuPercent = 0, MaxGpuPercent = 0, MaxChargeWatts = 0, MaxQuietSeconds = 0, CooldownSeconds = 0 };
                s.Validate(); Check(true, "Requested zero endpoints accepted");
                s.QuietBelow = 97; s.AutoAbove = 100; s.MaxCpuPercent = 100; s.MaxGpuPercent = 100; s.MaxChargeWatts = 100;
                s.Validate(); Check(true, "Requested upper endpoints accepted with 3-degree gap");
                s.QuietBelow = 98; Throws(s.Validate, "Temperature gap still applies at the upper endpoint");
                s.QuietBelow = 97; s.MaxCpuPercent = 101; Throws(s.Validate, "CPU above 100 rejected");
                s.MaxCpuPercent = 100; s.QuietBelow = -1; Throws(s.Validate, "Negative temperature rejected");
            },
            delegate {
                var s = new Settings { MaxQuietSeconds = decimal.MaxValue, CooldownSeconds = decimal.MaxValue }; s.Validate();
                string file = Path.Combine(root, "large-settings.json"); Store.Atomic(file, s); var loaded = Store.Load<Settings>(file);
                Check(loaded.MaxQuietSeconds == decimal.MaxValue && loaded.CooldownSeconds == decimal.MaxValue, "Huge nonnegative times survive save/load without Int32 overflow");
                var p = new Policy(s); for(int i=0;i<=10;i++)p.Step(Low(),i); Check(p.Step(Low(),11).Quiet,"Huge quiet limit does not end the quiet interval early");
                var high=Low();high.GpuPercent=100;p.Step(high,12);Check(!p.Step(Low(),13).Quiet,"Huge cooldown is handled without adding overflowing deadlines");
            },
            delegate { var p=new Policy(new Settings { MaxQuietSeconds=0 }); for(int i=0;i<20;i++)Check(!p.Step(Low(),i).Quiet,"Zero maximum quiet time never requests fan stop"); },
            delegate { var p=new Policy(new Settings { StableSeconds=3, MaxQuietSeconds=0.5m, CooldownSeconds=0 });for(int i=0;i<=3;i++)p.Step(Low(),i);Check(p.Step(Low(),3.25).Quiet,"Sub-second positive quiet duration accepted");Check(!p.Step(Low(),3.5).Quiet,"Fractional quiet duration expires at its boundary"); },
            delegate { var p = new Policy(new Settings()); Check(!p.Step(Low(), 0).Quiet, "No immediate quiet"); for(int i=1;i<10;i++) Check(!p.Step(Low(),i).Quiet,"Wait for stable low temperature"); Check(p.Step(Low(),10).Quiet,"Enter after stable wait"); },
            delegate { double t; var p=Quiet(out t); var s=Low(); s.Temperature=52; Check(p.Step(s,11).Quiet,"Hysteresis holds quiet below restore threshold"); s.Temperature=55; Check(!p.Step(s,12).Quiet,"Inclusive auto threshold"); },
            delegate { double t; var p=Quiet(out t); var s=Low(); s.Charging=true;s.PowerOnline=true;s.ChargeWatts=6; Check(!p.Step(s,11).Quiet,"High charging power forces auto"); },
            delegate { double t; var p=Quiet(out t);var s=Low();s.Charging=true;s.PowerOnline=true;s.ChargeWatts=0;Check(p.Step(s,11).Quiet,"Plugged in with zero reported charge power may stay quiet"); },
            delegate { double t;var p=Quiet(out t);var s=Low();s.PowerOnline=true;s.ChargeRateKnown=false;Check(!p.Step(s,11).Quiet,"Unknown charge rate forces auto"); },
            delegate { double t;var p=Quiet(out t);var s=Low();s.GpuPercent=16;Check(!p.Step(s,11).Quiet,"GPU load rise restores auto independently of CPU temperature"); },
            delegate { double t;var p=Quiet(out t);var s=Low();s.GpuKnown=false;Check(!p.Step(s,11).Quiet,"Missing GPU data restores auto"); },
            delegate { double t;var p=Quiet(out t);var s=Low();s.GpuAgeSeconds=60;s.TelemetryAgeSeconds=60;Check(s.Valid&&p.Step(s,11).Quiet,"GPU age and collection duration no longer impose three-second control gates"); },
            delegate { var s=new Settings();s.MaxGpuPercent=double.NaN;Throws(s.Validate,"NaN GPU threshold rejected");s.MaxGpuPercent=101;Throws(s.Validate,"GPU threshold bounds checked");s.MaxGpuPercent=15;s.MaxChargeWatts=101;Throws(s.Validate,"Charging threshold bounds checked"); },
            delegate {
                var a="pid_1_luid_0x00000000_0x00000001_phys_0_eng_0_engtype_3D";
                var b="pid_2_luid_0x00000000_0x00000001_phys_0_eng_0_engtype_3D";
                var c="pid_3_luid_0x00000000_0x00000001_phys_0_eng_1_engtype_VideoDecode";
                var r=GpuAggregation.Aggregate(new[]{new GpuCounter{Name=a,Percent=20},new GpuCounter{Name=b,Percent=30},new GpuCounter{Name=c,Percent=40}},0);
                Check(r.Known&&r.Percent==50,"Sum same physical engine across processes; then use busiest engine, not sum of independent engines");
                r=GpuAggregation.Aggregate(new[]{new GpuCounter{Name=a,Percent=0}},0);Check(r.Known&&r.Percent==0,"Measured zero GPU load remains known");
                r=GpuAggregation.Aggregate(new GpuCounter[0],0);Check(!r.Known,"Missing counters must not become zero load");
                r=GpuAggregation.Aggregate(new[]{new GpuCounter{Name=a,Percent=10}},60);Check(r.Known&&r.Percent==10,"GPU aggregation retains valid values without a three-second age cutoff");
                r=GpuAggregation.Aggregate(new[]{new GpuCounter{Name=a,Percent=double.NaN}},0);Check(!r.Known,"Invalid GPU data rejected");
                r=GpuAggregation.Aggregate(new[]{new GpuCounter{Name=a,Percent=10,Status=0xC0000BC6}},0);Check(!r.Known,"PDH failure status is not low load");
                r=GpuAggregation.Aggregate(new[]{new GpuCounter{Name=a,Percent=80},new GpuCounter{Name=b,Percent=30}},0);Check(r.Percent==100,"Minor counter sum overflow conservatively saturates at 100 percent");
                r=GpuAggregation.Aggregate(new[]{new GpuCounter{Name=a,Percent=10},new GpuCounter{Name=b,Status=0x800007D1}},0);Check(r.Known&&r.Percent==10,"Exited process counter does not poison live engine data");
            },
            delegate { var clock=new GpuTimestampTracker();Check(clock.Age(100,0)==0,"First provider timestamp");Check(clock.Age(100,4)==4,"Unchanged GPU timestamp age remains diagnostic");Check(clock.Age(101,5)==0,"Advancing provider timestamp refreshes data");Check(clock.Age(99,6)==0,"Provider time rollback rebases age without rejecting valid counter values"); },
            delegate {
                var s=Low();s.Curve=0xA0;s.Fan0=2300;s.Fan1=1900;
                var status=new Status {Mode="只读策略模拟",Sample=s,WouldQuiet=true};
                var view=StatusDisplay.Build(status,true,true);
                Check(view.Headline.Contains("默认风扇曲线")&&view.Headline.Contains("正在转动"),"Actual curve and actual RPM have distinct meanings");
                Check(view.ModeLine.Contains("可以请求停转")&&view.ModeLine.Contains("不控制真实风扇"),"Simulated stop decision does not claim a command or physical stop");
                s.Fan0=0;s.Fan1=0;view=StatusDisplay.Build(status,true,true);
                Check(view.Headline.Contains("默认风扇曲线")&&view.Headline.Contains("两个转速均为 0"),"Default curve can independently stop the fans");
                status.Mode="实验控制";s.Curve=0xAC;s.Fan0=2300;view=StatusDisplay.Build(status,true,true);
                Check(view.Headline.Contains("停转请求曲线")&&view.Headline.Contains("正在转动")&&view.Attention,"Requested stop must not be displayed as physically stopped while RPM is nonzero");
                view=StatusDisplay.Build(status,true,false);Check(!view.Fresh&&!view.Headline.Contains("正在转动"),"Stale values do not masquerade as current fan state");
                view=StatusDisplay.Build(status,false,true);Check(!view.Fresh&&view.Headline.Contains("未知"),"Disconnected backend displays unknown current fan state");
                view=StatusDisplay.Build(status,false,false,true);Check(view.Attention&&view.Headline.Contains("尚未确认"),"Outstanding recovery remains visible when disconnected");
                status.Mode="已停止";view=StatusDisplay.Build(status,true,true);Check(!view.Fresh,"Stopped status is not presented as live during process exit");
            },
            delegate { double t; var p=Quiet(out t); var s=Low(); s.BatteryKnown=false; Check(!p.Step(s,11).Quiet,"Unknown battery forces auto"); },
            delegate { double t; var p=Quiet(out t); var s=Low(); s.CpuPercent=16; Check(!p.Step(s,11).Quiet,"Load rise forces auto"); },
            delegate { double t; var p=Quiet(out t); Check(!p.Step(null,11).Quiet,"Sensor failure forces auto"); },
            delegate { double t; var p=Quiet(out t); Check(p.Step(Low(),16).Quiet,"Sample gap alone no longer forces auto"); },
            delegate { double t; var p=Quiet(out t); Check(p.Step(Low(),9).Quiet,"Clock rollback alone no longer forces auto");Check(p.Step(Low(),38).Quiet,"Rollback preserves elapsed quiet time");Check(!p.Step(Low(),39).Quiet,"Configured quiet duration still expires correctly after clock rebasing"); },
            delegate {
                var p = new Policy(new Settings()); var s = Low(); s.Temperature = 48;
                Check(p.Step(s, 0).Reason == "温度高于设置的“进入低温停转”阈值，暂不满足停转条件。", "Requested entry-temperature message");
                p = new Policy(new Settings()); Check(p.Step(Low(), 0).Reason == "各项条件暂时满足，但还没连续保持满“稳定等待”的秒数。", "Requested stable-wait message");
                for (int i=1;i<10;i++) p.Step(Low(),i);
                Check(p.Step(Low(),10).Reason == "温度、CPU、GPU 与充电功率条件均满足，开始请求停转", "Requested entry message after actual stable interval");
                var hold = p.Step(Low(),11);
                Check(hold.Reason == "已经进入模拟停转阶段，目前还没有触发恢复默认风扇曲线的条件。", "Requested simulation-only hold message");
                Check(hold.LiveReason == "已发出停转请求，目前还没有触发恢复默认风扇曲线的条件。", "Live hold message describes a request rather than confirmed fan stop");
                s=Low();s.Temperature=55;Check(p.Step(s,12).Reason == "温度达到或超过“恢复默认风扇曲线”阈值，使用默认风扇曲线散热。", "Requested restore-temperature message");
                p=new Policy(new Settings());s=Low();s.CpuPercent=16;Check(p.Step(s,0).Reason == "CPU 使用率超过设置的最高停转上限，使用默认风扇曲线", "CPU reason uses agreed wording");
                p=new Policy(new Settings());s=Low();s.GpuPercent=16;Check(p.Step(s,0).Reason == "GPU 使用率超过设置的最高停转上限，使用默认风扇曲线", "GPU reason uses agreed wording");
                p=new Policy(new Settings());s=Low();s.PowerOnline=true;s.ChargeWatts=6;Check(p.Step(s,0).Reason == "电池充电功率超过设置的最高停转上限，使用默认风扇曲线", "Charging reason uses agreed wording");
                p=new Policy(new Settings());s.ChargeRateKnown=false;Check(p.Step(s,0).Reason == "无法读到有效的电池充电功率，使用默认风扇曲线", "Unknown charge reason uses agreed wording");
                p=new Policy(new Settings());s=Low();s.GpuKnown=false;Check(p.Step(s,0).Reason == "GPU 使用率读取失败，使用默认风扇曲线", "GPU failure message no longer claims a three-second cutoff");
                p=new Policy(new Settings());Check(p.Step(null,0).Reason == "温度、CPU 使用率、风扇转速等数据缺失或不合理，无法可靠判断，使用默认风扇曲线", "Invalid-sensor reason uses agreed wording");
                p=new Policy(new Settings());p.Step(Low(),0);Check(p.Step(Low(),10).Quiet, "Long sampling interval does not create a separate interruption gate");
                double t;p=Quiet(out t);for(int i=11;i<40;i++)p.Step(Low(),i);
                Check(p.Step(Low(),40).Reason == "停转已达到设置的最长时间，恢复默认风扇曲线", "Quiet expiry reason uses requested wording");
                Check(p.Step(Low(),41).Reason == "自动散热休息中，暂时不允许再次进入停转", "Cooldown reason uses requested wording");
            },
            delegate { double t; var p=Quiet(out t); for(int i=11;i<40;i++) Check(p.Step(Low(),i).Quiet,"Quiet before time cap"); Check(!p.Step(Low(),40).Quiet,"Time cap restores auto"); for(int i=41;i<=70;i++) Check(!p.Step(Low(),i).Quiet,"Cooldown cannot reenter immediately"); for(int i=71;i<80;i++) Check(!p.Step(Low(),i).Quiet,"Stable wait after cooldown"); Check(p.Step(Low(),80).Quiet,"Reenter after cooldown and stable wait"); },
            delegate { var s=Low(); s.Temperature=0; Check(!s.Valid,"Zero temperature invalid"); s.Temperature=111; Check(!s.Valid,"Implausible temperature invalid"); s.Temperature=42;s.CpuPercent=-1;Check(!s.Valid,"Missing CPU sample invalid"); },
            delegate { var s=Low();s.Fan0=25000;Check(!s.Valid,"Implausible RPM invalid"); },
            delegate { var r=Hardware.Request("Temperature",0); Check(r.Length==64 && r[0]==2 && r[1]==2 && r[2]==0,"GTMP selector"); },
            delegate { var r=Hardware.Request("Fan",1); Check(r[0]==2 && r[1]==8 && r[2]==1,"GFNS selector"); Throws(delegate { Hardware.Request("Fan",2); },"Invalid fan rejected"); },
            delegate { var r=Hardware.Request("Curve",0); Check(r[0]==7 && r[1]==11,"GFCI read selector"); },
            delegate { var r=Hardware.Request("SetCurve",0xAC); Check(r[0]==7 && r[1]==8 && r[2]==0xAC && r[3]==0,"IFCI correct little-endian word"); for(int i=4;i<64;i++)Check(r[i]==0,"Trailing write data zero"); Check(Hardware.Request("SetCurve",0xA0)[2]==0xA0,"Original curve restore selector"); },
            delegate { for(int i=0;i<256;i++) if(i!=0xA0&&i!=0xAC&&!Hardware.IsPresetCurve(i)) { int n=i; Throws(delegate{Hardware.Request("SetCurve",n);},"Reject arbitrary curve"); } },
            delegate { Throws(delegate{Hardware.Request("SFNS",24);},"No arbitrary duty writer"); },
            delegate { var id=Id(); Hardware.AssertReviewed(id); Check(true,"Reviewed identity passes"); id.Bios="1.13"; Throws(delegate{Hardware.AssertReviewed(id);},"Changed BIOS rejected"); id=Id(); id.DsdtHash="changed"; Throws(delegate{Hardware.AssertReviewed(id);},"Changed firmware rejected"); },
            delegate {
                var id=Id();id.DsdtHash="new boot address";id.WmiHash="new boot address";
                id.StableDsdtHash="1894266e27b6e488cbe8a40d117d8b9da86327a9170efdffb417a4238adcbd08";
                id.StableWmiHash="e35335b19a83818a3e73a0217e0b459be1b4a26142eb3376c9ad9f324db7c95c";
                Hardware.AssertReviewed(id);Check(true,"Reviewed code survives boot address change");
                id.StableWmiHash="changed code";Throws(delegate{Hardware.AssertReviewed(id);},"Changed normalized code rejected");
            },
            delegate {
                byte[] raw=new byte[5081];raw[1040]=0x5B;raw[1041]=0x80;Array.Copy(System.Text.Encoding.ASCII.GetBytes("HNVS"),0,raw,1042,4);raw[1046]=0;raw[1047]=0x0C;
                string a=Hardware.StableHash(raw,true);raw[1048]=123;raw[9]=77;Check(Hardware.StableHash(raw,true)==a,"Mask only boot address and checksum");
                raw[1200]=1;Check(Hardware.StableHash(raw,true)!=a,"Other firmware bytes are included");
                raw[1047]=0x0B;Throws(delegate{Hardware.StableHash(raw,true);},"Changed address opcode rejected");
                Throws(delegate{Hardware.StableHash(new byte[20],true);},"Changed table length rejected");
            },
            delegate {
                string session=Path.Combine(root,"session"); Directory.CreateDirectory(session);
                var fake=new Fake();
                string path=Runtime.BackupBeforeWrite(fake,session);
                Check(File.Exists(path),"Backup exists"); Check(fake.Writes.Count==0,"Backup itself cannot write hardware");
                Check((File.GetAttributes(path)&FileAttributes.ReadOnly)!=0,"Backup is read only");
                var saved=Store.Load<Backup>(path); Check(saved.OriginalCurve==0xA0,"Actual selected curve saved");
                string another=Runtime.BackupBeforeWrite(fake,session); Check(another!=path && File.Exists(path),"Old backup never overwritten");
                Runtime.OpenHardware=delegate{return fake;};
                Runtime.RestoreBackup(path,Store.Digest(path)); Check(fake.Writes.Count==1&&fake.Writes[0]==0xA0,"Recovery restores only original curve");
                int before=fake.Writes.Count; Throws(delegate{Runtime.RestoreBackup(path,"bad-digest");},"Backup corruption rejected"); Check(fake.Writes.Count==before,"No write on bad backup");
                fake.Current=0xAB; Throws(delegate{Runtime.BackupBeforeWrite(fake,session);},"Unrecognized original curve blocks control");
            },
            delegate { string path=Path.Combine(root,"atomic.json"); Store.Atomic(path,new { Value=1 });Store.Atomic(path,new { Value=2 });Check(File.ReadAllText(path).Contains("2"),"Atomic file replacement"); },
            delegate { using(var self=System.Diagnostics.Process.GetCurrentProcess()){Check(Runtime.Alive(self.Id,self.StartTime.ToUniversalTime().Ticks),"Watchdog checks process identity");Check(!Runtime.Alive(self.Id,0),"PID reuse rejected");} }
            ,delegate {
                string session=Path.Combine(root,"watchdog");Directory.CreateDirectory(session);
                var fake=new Fake();Runtime.OpenHardware=delegate{return fake;};Runtime.BackupBeforeWrite(fake,session);Store.Atomic(Path.Combine(session,"armed.json"),new {OriginalCurve=0xA0});
                using(var child=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName,"--idle") {UseShellExecute=false,CreateNoWindow=true})) {
                    long start=child.StartTime.ToUniversalTime().Ticks;
                    int result=Runtime.Guardian(session,child.Id,start,System.Diagnostics.Process.GetCurrentProcess().Id,0);
                    Check(result==0,"Watchdog completed recovery on lost UI identity");Check(child.HasExited,"Watchdog stops its worker before recovery");
                }
                Check(fake.Writes.Count==1&&fake.Writes[0]==0xA0,"Watchdog wrote only original curve to fake backend");Check(!File.Exists(Path.Combine(session,"armed.json")),"Verified recovery clears outstanding marker");
            }
            ,delegate {
                string session=Path.Combine(root,"watchdog-failure");Directory.CreateDirectory(session);
                var fake=new Fake();Runtime.BackupBeforeWrite(fake,session);Store.Atomic(Path.Combine(session,"armed.json"),new {OriginalCurve=0xA0});
                Runtime.OpenHardware=delegate{throw new IOException("simulated driver failure");};
                Check(Runtime.Guardian(session,0,0,0,0)==1,"Watchdog reports failed hardware recovery");Check(File.Exists(Path.Combine(session,"armed.json")),"Failed recovery retains outstanding marker and backup");
            }
        };
        checks.Add(delegate {UiMonitoringIntegration(root);});
        checks.Add(delegate {UiTrayPreferences(root);});
        checks.Add(delegate {UiSingleInstance(root);});
        try { foreach(var action in checks) action(); Console.WriteLine(count+" checks passed. All hardware writes used a fake backend; no OEM methods invoked."); return 0; }
        catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
