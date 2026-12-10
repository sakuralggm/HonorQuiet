using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Collections.Generic;

namespace HonorQuiet {
    public static class Store {
        public static string Root = AppDomain.CurrentDomain.BaseDirectory;
        static readonly Dictionary<string,long> heartbeatTimes=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        public static string Json(object value) { return new JavaScriptSerializer().Serialize(value); }
        public static string ReadText(string path) {
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var reader=new StreamReader(file,Encoding.UTF8)) return reader.ReadToEnd();
        }
        public static T Load<T>(string path) { return new JavaScriptSerializer().Deserialize<T>(ReadText(path)); }
        public static void Atomic(string path, object value) {
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                byte[] raw = Encoding.UTF8.GetBytes(Json(value));
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(raw, 0, raw.Length); file.Flush(true); }
                for(int attempt=0;;attempt++) {
                    try { if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);break; }
                    catch(IOException) {if(attempt>=4)throw;Thread.Sleep(15);}
                }
            } finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        public static string Digest(string path) { using (var s = SHA256.Create()) using (var f = File.OpenRead(path)) return BitConverter.ToString(s.ComputeHash(f)).Replace("-", "").ToLowerInvariant(); }
        public static void Log(string session, string message) {
            File.AppendAllText(Path.Combine(session, "events.log"), DateTimeOffset.Now.ToString("o") + " " + message + Environment.NewLine, Encoding.UTF8);
        }
        public static void Beat(string session, string name) { Atomic(Path.Combine(session, name), new { utc = DateTime.UtcNow.Ticks }); }
        public static bool Fresh(string session, string name, double seconds) {
            string path = Path.Combine(session, name);
            try {
                if(name.EndsWith("-heartbeat.json",StringComparison.Ordinal)) {
                    long stamp;
                    try {
                        stamp=Load<Heartbeat>(path).utc;
                        lock(heartbeatTimes)heartbeatTimes[path]=stamp;
                    } catch(IOException) {
                        // An atomic replacement can briefly make a lookup fail.
                        // Keep the last observed timestamp, never refresh its age.
                        lock(heartbeatTimes)if(!heartbeatTimes.TryGetValue(path,out stamp))return false;
                    }
                    double age=(DateTime.UtcNow.Ticks-stamp)/(double)TimeSpan.TicksPerSecond;
                    return age>=-1 && age<=seconds;
                }
                return File.Exists(path) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds <= seconds;
            } catch(Exception) {return false;}
        }
    }
    public sealed class Heartbeat {public long utc;}
    public sealed class Command {
        public string Sequence;
        public string Mode;
        public Settings Settings;
        public string Consent;
        public string BackupPath;
        public int? PresetCurve;
    }
    public sealed class Status {
        public string AppliedSequence;
        public string Timestamp;
        public string SampleTimestamp;
        public string ReadingError;
        public bool Reconnecting;
        public bool ExitCurveVerified;
        public string Mode;
        public string Message;
        public Sample Sample;
        public bool WouldQuiet;
        public bool Armed;
        public string BackupPath;
        public string Error;
        public int? PresetCurve;
    }
    public sealed class Backup {
        public string Created;
        public string Note;
        public Identity Identity;
        public int OriginalCurve;
    }
    public sealed class Recovery {
        public string BackupPath;
        public string BackupDigest;
    }
    public static class Runtime {
        public const string Consent = "我确认进行实验停转控制";
        public const string ManualConsent = "我确认跳过策略手动停转";
        public const string RestoreConsent = "恢复所选原始曲线备份";
        public const string PresetConsent = "选择预设风扇曲线";
        internal static void ValidateCommand(Command command) {
            if (command.Mode != "observe" && command.Mode != "simulate" && command.Mode != "control" && command.Mode != "manual-stop" && command.Mode != "manual-preset" && command.Mode != "restore-backup") throw new ArgumentException("未知运行模式。");
            if (command.Mode == "manual-preset" && (command.Consent != PresetConsent || !command.PresetCurve.HasValue || !Hardware.IsPresetCurve(command.PresetCurve.Value))) throw new ArgumentException("请选择 A1～A9 预设风扇曲线。");
            if (command.Mode != "manual-preset" && command.PresetCurve.HasValue) throw new ArgumentException("当前操作不能携带预设曲线编号。");
            if (command.Mode == "control" && command.Consent != Consent) throw new InvalidOperationException("缺少实验控制确认。");
            if (command.Mode == "manual-stop" && command.Consent != ManualConsent) throw new InvalidOperationException("缺少手动停转确认。");
            if (command.Mode == "restore-backup" && (command.Consent != RestoreConsent || String.IsNullOrEmpty(command.BackupPath))) throw new InvalidOperationException("缺少备份恢复确认或文件。");
        }
        internal static Decision Decide(Policy policy, Sample sample, double seconds, bool manual) {
            return manual ? new Decision(true, "手动停转：已请求停转，忽略所有策略条件；请手动恢复默认风扇曲线。") : policy.Step(sample, seconds);
        }
        internal static void ApplyCurve(IHardware hardware, string session, Sample sample, bool quiet, ref int? expectedCurve) {
            int target = quiet ? 0xAC : 0xA0;
            if (sample.Curve == target) return;
            // Persist recovery before any potentially fan-disabling write.
            if (target == 0xAC) Store.Atomic(FileAt(session, "armed.json"), new { OriginalCurve = 0xA0 });
            hardware.SetCurve(target);
            sample.Curve = target;
            expectedCurve = target;
            if (target == 0xA0) File.Delete(FileAt(session, "armed.json"));
            Store.Log(session, "Experimental curve selected and read back: 0x" + target.ToString("X2"));
        }
        internal static Func<IHardware> OpenHardware = delegate { return new Hardware(); };
        internal static void ApplyPresetCurve(IHardware hardware, string session, int curve) {
            if (!Hardware.IsPresetCurve(curve)) throw new ArgumentException("仅支持 A1～A9 预设曲线。");
            Store.Atomic(FileAt(session,"armed.json"),new {OriginalCurve=0xA0,SelectedCurve=curve});
            hardware.SetCurve(curve);
            if(hardware.Curve()!=curve) throw new InvalidOperationException("预设曲线写入后的回读不一致。");
            Store.Log(session,"Preset curve selected and read back: 0x"+curve.ToString("X2"));
        }
        static string FileAt(string s, string n) { return Path.Combine(s, n); }
        public static bool Alive(int pid, long started) {
            try { using (var p = Process.GetProcessById(pid)) return !p.HasExited && p.StartTime.ToUniversalTime().Ticks == started; } catch { return false; }
        }
        static Process Child(string arguments) {
            return Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, arguments) {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        public static string BackupBeforeWrite(IHardware hardware, string session) {
            string sessions = Path.Combine(Store.Root, "Sessions");
            if (Directory.Exists(sessions)) foreach (string previous in Directory.GetDirectories(sessions)) {
                if (!String.Equals(Path.GetFullPath(previous), Path.GetFullPath(session), StringComparison.OrdinalIgnoreCase) && File.Exists(FileAt(previous, "armed.json")))
                    throw new InvalidOperationException("发现尚未确认恢复的旧会话，先从其备份恢复：" + previous);
            }
            int original = hardware.Curve();
            if (original != 0xA0) throw new InvalidOperationException("当前曲线不是已观察的 0xA0，拒绝接管，以免覆盖其他软件的状态。");
            string dir = Path.Combine(Store.Root, "Backups"); Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "original-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".json");
            Store.Atomic(path, new Backup {
                Created = DateTimeOffset.Now.ToString("o"), Identity = hardware.Id, OriginalCurve = original,
                Note = "只备份已选曲线编号和身份信息；未导出、未修改固件内部曲线表。"
            });
            var verified = Store.Load<Backup>(path);
            Hardware.AssertReviewed(verified.Identity);
            if (verified.OriginalCurve != original) throw new IOException("备份回读不一致。");
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            string digest = Store.Digest(path);
            using (var checksum = new FileStream(path + ".sha256", FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                byte[] text = Encoding.ASCII.GetBytes(digest); checksum.Write(text, 0, text.Length); checksum.Flush(true);
            }
            File.SetAttributes(path + ".sha256", File.GetAttributes(path + ".sha256") | FileAttributes.ReadOnly);
            Store.Atomic(FileAt(session, "recovery.json"), new Recovery { BackupPath = path, BackupDigest = digest });
            Store.Log(session, "Backup verified: " + path);
            return path;
        }
        public static void RestoreBackup(string path, string expectedDigest) {
            if (expectedDigest == null) expectedDigest = File.ReadAllText(path + ".sha256", Encoding.ASCII).Trim();
            if (expectedDigest != null && Store.Digest(path) != expectedDigest) throw new IOException("备份完整性校验失败。");
            var backup = Store.Load<Backup>(path);
            if (backup == null || backup.Identity == null || backup.OriginalCurve != 0xA0) throw new IOException("不是可恢复的原始 0xA0 备份。");
            Hardware.AssertReviewed(backup.Identity);
            using (var hardware = OpenHardware()) {
                // Both identities must match the same reviewed firmware code.
                // Boot-time address stamps may legitimately differ after reboot.
                Hardware.AssertReviewed(hardware.Id);
                hardware.SetCurve(backup.OriginalCurve);
            }
            string sessions = Path.Combine(Store.Root, "Sessions");
            if (Directory.Exists(sessions)) foreach (string session in Directory.GetDirectories(sessions)) {
                string record = FileAt(session, "recovery.json");
                if (!File.Exists(record) || !File.Exists(FileAt(session, "armed.json"))) continue;
                var recovery = Store.Load<Recovery>(record);
                if (String.Equals(Path.GetFullPath(recovery.BackupPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) && recovery.BackupDigest == expectedDigest)
                    File.Delete(FileAt(session, "armed.json"));
            }
        }
        internal static bool RestoreSession(string session) {
            if (!File.Exists(FileAt(session, "armed.json"))) return false;
            var recovery = Store.Load<Recovery>(FileAt(session, "recovery.json"));
            RestoreBackup(recovery.BackupPath, recovery.BackupDigest);
            File.Delete(FileAt(session, "armed.json"));
            Store.Log(session, "Original curve restored and read back.");
            return true;
        }
        internal static void EnsureDefaultOnExit(string session) {
            RestoreSession(session);
            using(var hardware=OpenHardware()) {
                if(hardware.Curve()!=0xA0) hardware.SetCurve(0xA0);
                if(hardware.Curve()!=0xA0) throw new InvalidOperationException("退出前无法确认默认曲线编号 0xA0。");
            }
            Store.Log(session,"Exit: default curve 0xA0 read back and confirmed.");
        }
        static void FinishWithDefault(string session,Status status) {
            Exception last=null;
            for(int attempt=0;attempt<3;attempt++) {
                try { EnsureDefaultOnExit(session);status.ExitCurveVerified=true;return; }
                catch(Exception ex) { last=ex;Thread.Sleep(500); }
            }
            throw new InvalidOperationException("退出前恢复默认曲线未确认："+last.Message,last);
        }
        public static int Agent(string session, int parent, long parentStart) {
            Process guardian = null;
            bool completed = false;
            var status = new Status { Mode = "只读观察", Message = "连接硬件中" };
            try {
                using (var monitor = new PersistentMonitor(session,status)) {
                    Store.Beat(session, "agent-heartbeat.json");
                    using (var self = Process.GetCurrentProcess()) guardian = Child("--guardian \"" + session + "\" " + self.Id + " " + self.StartTime.ToUniversalTime().Ticks + " " + parent + " " + parentStart);
                    var timer = Stopwatch.StartNew();
                    while (!Store.Fresh(session, "guardian-heartbeat.json", 3)) {
                        if (guardian.HasExited || timer.Elapsed.TotalSeconds > 8) break;
                        Thread.Sleep(100);
                    }
                    string sequence = null;
                    var clock = Stopwatch.StartNew();
                    while (Alive(parent, parentStart) && Store.Fresh(session, "ui-heartbeat.json", 8)) {
                        Store.Beat(session, "agent-heartbeat.json");
                        bool guardianReady=!File.Exists(FileAt(session,"guardian-failed.json")) && !guardian.HasExited && Store.Fresh(session,"guardian-heartbeat.json",3);
                        string commandFile = FileAt(session, "command.json");
                        Command nextCommand=null;
                        if (File.Exists(commandFile)) {
                            try {
                                var command = Store.Load<Command>(commandFile);
                                if (command.Sequence != sequence) {
                                    sequence = command.Sequence;
                                    if (command.Mode == "stop") break;
                                    nextCommand=command;
                                }
                            } catch(Exception ex) { status.Error="命令读取失败："+ex.Message; }
                        }
                        bool uiReady=Store.Fresh(session,"ui-heartbeat.json",4);
                        if(!guardianReady||!uiReady)Store.Log(session,"Control heartbeat check: guardian="+guardianReady+", UI="+uiReady);
                        monitor.Poll(nextCommand,clock.Elapsed.TotalSeconds,guardianReady && uiReady);
                        status.Timestamp = DateTimeOffset.Now.ToString("o");
                        Store.Atomic(FileAt(session, "status.json"), status);
                        Thread.Sleep(750);
                    }
                }
                FinishWithDefault(session,status); completed = true;
            } catch (Exception ex) {
                status.Error = ex.Message; status.Message = "已停止：" + ex.Message;
                try { FinishWithDefault(session,status); completed = true; }
                catch (Exception recovery) { status.Error += "；恢复失败：" + recovery.Message; }
            } finally {
                status.Armed = File.Exists(FileAt(session, "armed.json"));
                status.Timestamp = DateTimeOffset.Now.ToString("o");
                if (completed) {
                    Store.Atomic(FileAt(session, "agent-done.json"), new { Restored = !status.Armed });
                    status.Mode = "已停止";
                } else status.Mode="恢复未确认";
                Store.Atomic(FileAt(session, "status.json"), status);
                Store.Log(session, status.Error ?? "Agent exited; no outstanding experimental state.");
                if (guardian != null) guardian.Dispose();
            }
            return completed && status.Error == null ? 0 : 1;
        }
        public static int Guardian(string session, int agent, long agentStart, int parent, long parentStart) {
            try {
                var confirmation=new FaultConfirmation();
                while (true) {
                    Store.Beat(session, "guardian-heartbeat.json");
                    if (File.Exists(FileAt(session, "agent-done.json")) && !File.Exists(FileAt(session, "armed.json"))) return 0;
                    bool agentAlive=Alive(agent,agentStart),parentAlive=Alive(parent,parentStart);
                    bool agentFresh=Store.Fresh(session,"agent-heartbeat.json",8),uiFresh=Store.Fresh(session,"ui-heartbeat.json",8);
                    if (confirmation.Confirm(!agentAlive || !parentAlive || !agentFresh || !uiFresh)) {
                        Store.Atomic(FileAt(session, "guardian-failed.json"), new { Cause = "Process or heartbeat lost (three consecutive checks)", AgentAlive=agentAlive,ParentAlive=parentAlive,AgentHeartbeatFresh=agentFresh,UiHeartbeatFresh=uiFresh, Time = DateTimeOffset.Now.ToString("o") });
                        if (Alive(agent, agentStart)) using (var p = Process.GetProcessById(agent)) { p.Kill(); p.WaitForExit(2000); }
                        bool restored = RestoreSession(session);
                        Store.Atomic(FileAt(session, "guardian-result.json"), new { Restored = true, DefaultCurveWritten = restored, Note = "No outstanding experimental state" });
                        return 0;
                    }
                    Thread.Sleep(500);
                }
            } catch (Exception ex) {
                Store.Atomic(FileAt(session, "guardian-result.json"), new { Restored = false, Error = ex.Message }); return 1;
            }
        }
    }
}
