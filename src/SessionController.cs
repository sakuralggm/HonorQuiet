using System;
using System.IO;

namespace HonorQuiet {
    // Control mode changes never own or terminate the telemetry connection.
    internal sealed class SessionController {
        readonly IHardware hardware;
        readonly string session;
        readonly Status status;
        Policy policy = new Policy(new Settings());
        bool control, manual;
        int? expectedCurve;
        int? presetCurve;
        string notice = "持续读取传感器；当前没有实行策略。";
        public SessionController(IHardware hardware, string session, Status status) {
            this.hardware=hardware; this.session=session; this.status=status;
            status.Mode="只读观察";
        }
        public bool StopControl(string problem = null) {
            control=false; manual=false; expectedCurve=null; presetCurve=null; status.PresetCurve=null;
            status.Mode="只读观察"; status.WouldQuiet=false;
            try { Runtime.RestoreSession(session); }
            catch (Exception ex) { problem=(problem == null ? "" : problem + "；") + "恢复默认风扇曲线失败：" + ex.Message; }
            status.Armed=File.Exists(Path.Combine(session,"armed.json"));
            status.Error=problem;
            notice=problem == null ? "策略已停止，传感器继续实时读取。" : "控制已停止：" + problem + "；继续读取传感器。";
            status.Message=notice;
            if (problem != null) Store.Log(session,notice);
            return !status.Armed;
        }
        public void Handle(Command command, bool guardianReady) {
            try {
                Runtime.ValidateCommand(command);
                if (!StopControl()) throw new InvalidOperationException("上次停转请求尚未确认恢复。");
                if (command.Mode=="restore-backup") Runtime.RestoreBackup(command.BackupPath,null);
                bool preset=command.Mode=="manual-preset";
                var settings=command.Mode=="manual-stop" || preset ? new Settings() : command.Settings ?? new Settings();
                settings.Validate(); policy=new Policy(settings);
                if (command.Mode=="control" || command.Mode=="manual-stop" || preset) {
                    if (!guardianReady) throw new InvalidOperationException("独立恢复进程未就绪，不能开始控制。");
                    status.BackupPath=Runtime.BackupBeforeWrite(hardware,session);
                    expectedCurve=0xA0; control=true; manual=command.Mode=="manual-stop";
                    if(preset) {
                        presetCurve=command.PresetCurve.Value;
                        Runtime.ApplyPresetCurve(hardware,session,presetCurve.Value);
                        expectedCurve=presetCurve;status.PresetCurve=presetCurve;
                    }
                }
                status.Mode=preset ? "预设曲线" : manual ? "手动停转" : control ? "实验控制" : command.Mode=="simulate" ? "只读策略模拟" : "只读观察";
                if(preset) status.Message="已选择 A"+(presetCurve.Value-0xA0)+" 预设曲线，转速由该曲线决定；不使用上方停转策略参数。";
                status.Error=null;
                if (command.Mode=="restore-backup") notice="已恢复备份中的默认风扇曲线编号，传感器继续实时读取。";
                Store.Log(session,"Mode: " + status.Mode + "; settings=" + Store.Json(settings));
            } catch (Exception ex) { StopControl(ex.Message); }
            status.AppliedSequence=command.Sequence;
        }
        public void Update(Sample sample, double now, bool guardianReady) {
            status.Sample=sample;
            if (control) {
                try {
                    if (!guardianReady) throw new InvalidOperationException("独立恢复进程或界面心跳中断。");
                    if (sample.Curve!=expectedCurve.Value) throw new InvalidOperationException("曲线被其他软件或固件改变，停止控制，避免互相覆盖。");
                    if(presetCurve.HasValue) {
                        status.WouldQuiet=false;
                        status.Message="已选择 A"+(presetCurve.Value-0xA0)+" 预设曲线，转速由该曲线决定；不使用上方停转策略参数。";
                    } else {
                        var decision=Runtime.Decide(policy,sample,now,manual);
                        Runtime.ApplyCurve(hardware,session,sample,decision.Quiet,ref expectedCurve);
                        status.WouldQuiet=decision.Quiet; status.Message=decision.LiveReason;
                    }
                } catch (Exception ex) {
                    StopControl(ex.Message);
                    // Recovery can change the curve after this sample was collected.
                    // Only display a fresh readback; do not retain the old AC identifier.
                    try { sample.Curve=hardware.Curve(); } catch { status.Sample=null; }
                }
            } else if (status.Mode=="只读策略模拟") {
                var decision=policy.Step(sample,now);
                if (sample.Curve!=0xA0) decision=new Decision(false,"当前不是已备份的默认风扇曲线，本程序只显示数据");
                status.WouldQuiet=decision.Quiet; status.Message=decision.Reason;
            } else { status.WouldQuiet=false; status.Message=notice; }
            status.Armed=File.Exists(Path.Combine(session,"armed.json"));
        }
    }
}
