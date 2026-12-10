using System;
using System.IO;

namespace HonorQuiet {
    // Each poll is an attempt, not a lifetime. A failed read never ends monitoring.
    internal sealed class PersistentMonitor : IDisposable {
        readonly string session;
        readonly Status status;
        IHardware hardware;
        SessionController controller;
        public PersistentMonitor(string session, Status status) { this.session=session;this.status=status; }
        public void Poll(Command command, double now, bool guardianReady) {
            try {
                if(hardware==null) {
                    hardware=Runtime.OpenHardware();
                    controller=new SessionController(hardware,session,status);
                    if(!File.Exists(Path.Combine(session,"armed.json"))) status.Error=null;
                }
                if(command!=null) controller.Handle(command,guardianReady);
                Sample sample=hardware.Read();
                controller.Update(sample,now,guardianReady);
                status.SampleTimestamp=DateTimeOffset.Now.ToString("o");
                status.ReadingError=null;status.Reconnecting=false;
            } catch(Exception ex) {
                if(controller!=null) controller.StopControl("传感器读取失败："+ex.Message);
                status.Mode="只读观察";status.WouldQuiet=false;status.Sample=null;
                status.ReadingError=ex.Message;status.Reconnecting=true;
                status.Message="传感器读取失败，正在自动重连；控制不会自动重新开启。";
                if(command!=null) status.AppliedSequence=command.Sequence;
                DisposeHardware();
            }
            status.Armed=File.Exists(Path.Combine(session,"armed.json"));
        }
        void DisposeHardware() {
            if(hardware!=null) try { hardware.Dispose(); } catch { }
            hardware=null;controller=null;
        }
        public void Dispose() { DisposeHardware(); }
    }
    internal sealed class FaultConfirmation {
        int faults;
        public bool Confirm(bool fault) { faults=fault ? faults+1 : 0;return faults>=3; }
    }
}
